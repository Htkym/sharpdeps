"""Compare connected MCP stdio sessions against source-pinned answers.

The config supplies commands, working directories, environment overrides, and
the expected symbol names/paths/lines. This runner never indexes a workspace.
"""
import argparse
import hashlib
import json
import os
import re
import queue
import random
import statistics
import subprocess
import threading
import time
from pathlib import Path



def compact(value):
    return json.dumps(value, ensure_ascii=False, separators=(",", ":"))


def milliseconds(start):
    return (time.perf_counter_ns() - start) / 1e6


class Session:
    def __init__(self, config, stderr, encoder):
        self.encoder = encoder
        self.number = 0
        self.lines = queue.Queue()
        self.start = time.perf_counter_ns()
        self.process = subprocess.Popen(config["command"], cwd=config["cwd"], env={**os.environ, **config.get("env", {})},
                                        stdin=subprocess.PIPE, stdout=subprocess.PIPE, stderr=stderr)
        threading.Thread(target=self.receive, daemon=True).start()
        try:
            init = self.request("initialize", {"protocolVersion": "2025-11-25", "capabilities": {},
                                               "clientInfo": {"name": "source-evidence-benchmark", "version": "1"}})
            self.initialize_ms = milliseconds(self.start)
            self.send({"jsonrpc": "2.0", "method": "notifications/initialized"})
            listed = self.request("tools/list", {})
            if listed.get("nextCursor"):
                raise ValueError("Incomplete tool listing")
            self.ready_ms = milliseconds(self.start)
            self.instructions = init.get("instructions", "")
            self.schemas = listed["tools"]
            self.schema_bytes = len(compact(listed).encode()) + len(self.instructions.encode())
            model_definitions = [{"name": tool["name"], "description": tool.get("description", ""),
                                  "parameters": tool["inputSchema"]} for tool in self.schemas]
            self.schema_tokens = self.tokens(compact(model_definitions)) + self.tokens(self.instructions)

        except BaseException:
            self.close()
            raise

    def receive(self):
        try:
            for line in self.process.stdout:
                self.lines.put(line)
        finally:
            self.lines.put(None)

    def tokens(self, text):
        return len(self.encoder.encode_ordinary(text))

    def send(self, message):
        self.process.stdin.write(compact(message).encode() + b"\n")
        self.process.stdin.flush()

    def request(self, method, params):
        self.number += 1
        self.send({"jsonrpc": "2.0", "id": self.number, "method": method, "params": params})
        while True:
            line = self.lines.get(timeout=60)
            if line is None:
                raise RuntimeError("Server closed stdout")
            message = json.loads(line)
            if message.get("id") == self.number:
                if "error" in message:
                    raise RuntimeError(message["error"])
                return message["result"]

    def call_many(self, requests):
        pending = {}
        records = {}
        started = time.perf_counter_ns()
        for name, arguments in requests:
            if not any(tool["name"] == name for tool in self.schemas):
                raise ValueError(f"Tool was not advertised: {name}")
            params = {"name": name, "arguments": arguments}
            self.number += 1
            pending[self.number] = (params, time.perf_counter_ns())
            self.send({"jsonrpc": "2.0", "id": self.number, "method": "tools/call", "params": params})
        while len(records) < len(pending):
            raw = self.lines.get(timeout=60)
            if raw is None:
                raise RuntimeError("Server closed stdout")
            message = json.loads(raw)
            key = message.get("id")
            if key not in pending:
                continue
            if "error" in message:
                raise RuntimeError(message["error"])
            params, call_start = pending[key]
            records[key] = (message["result"], milliseconds(call_start))
        elapsed = milliseconds(started)
        calls = []
        for key, (params, _) in pending.items():
            response, call_ms = records[key]
            if response.get("isError") or any(block["type"] != "text" for block in response["content"]):
                raise ValueError(response)
            text = "\n".join(block["text"] for block in response["content"])
            calls.append({"request": params, "text": text, "ms": call_ms, "input_tokens": self.tokens(compact(params)),
                          "output_tokens": self.tokens(text)})
        return calls, elapsed

    def close(self):
        self.process.stdin.close()
        try:
            status = self.process.wait(timeout=15)
        except subprocess.TimeoutExpired:
            self.process.kill()
            self.process.wait()
            raise
        if status != 0:
            raise ValueError(f"Server exit {status}")


def task(session, recipe, item):
    name = item["name"]
    calls = []

    rpc_ms = 0

    def many(requests):
        nonlocal rpc_ms
        records, elapsed = session.call_many(requests)
        calls.extend(records)
        rpc_ms += elapsed
        return [r["text"] for r in records]

    def call(tool, arguments):
        return many([(tool, arguments)])[0]

    def exact(at, truth):
        lines = truth.get("start_lines", [truth["line"]])
        if isinstance(at, str):
            return any(at == f"{truth['path']}:{n}" for n in lines)
        return bool(at and any(hit["name"].split(".")[-1] == truth["name"] and hit["path"] == truth["path"]
                               and hit["line"] in lines for hit in at["matches"]))

    if "symbols" in item:
        symbols = item["symbols"]
        names = [t["name"] for t in symbols]
        if recipe == "lookup":
            payload = json.loads(call("lookup", {"queries": names, "kind": "Type"}))["at"]
            valid = len(payload) == len(symbols) and all(exact(a, t) for a, t in zip(payload, symbols))
        elif recipe == "find":
            groups = json.loads(call("find_symbols", {"queries": names, "kinds": ["Type"], "maxResultsPerQuery": 1}))["results"]
            valid = len(groups) == len(symbols) and all(group["query"] == t["name"] and
                    any(hit["name"] == t["name"] and any(l["path"] == t["path"] and l["startLine"] == t["line"]
                        for l in hit["locations"]) for hit in group["matches"]) for group, t in zip(groups, symbols))
        elif recipe in ("codegraph", "codegraph-parallel"):
            requests = [("codegraph_search", {"query": t["name"], "kind": "interface", "limit": 1}) for t in symbols]
            answers = many(requests) if recipe == "codegraph-parallel" else [call(*req) for req in requests]
            valid = all(f"**{t['name']}**" in a and f"{t['path']}:{t['line']}\n" in a + "\n" for a, t in zip(answers, symbols))
        else:
            raise ValueError(recipe)
    else:
        path, line = item["path"], item["line"]
        lines = item.get("start_lines", [line])
        if recipe in ("codegraph", "codegraph-typed", "codegraph-typed-top"):
            args = {"query": name, "kind": item["kind"]} if recipe.startswith("codegraph-typed") else {"query": name, "limit": 1}
            if recipe == "codegraph-typed-top":
                args["limit"] = 1
            text = call("codegraph_search", args).replace("\\", "/")
            valid = f"**{name}**" in text and any(f"{path}:{n}\n" in text + "\n" for n in lines)
        elif recipe in ("find", "find-typed"):
            args = {"query": name, "kinds": ["Type"]} if recipe == "find-typed" else {"query": name, "maxResultsPerQuery": 1}
            result = json.loads(call("find_symbols", args))["results"][0]["matches"]
            valid = any(x["name"] == name and any(l["path"] == path and l["startLine"] in lines for l in x["locations"]) for x in result)
        elif recipe == "docs-find":
            doc = item["doc"]
            groups = json.loads(call("find_symbols", {"queries": [Path(doc).name, name], "maxResultsPerQuery": 1}))["results"]
            source, target = (g["matches"][0] for g in groups)
            edges = json.loads(call("relations", {"ids": [source["id"]], "edgeKinds": ["documents_symbol"], "includeCandidates": True}))["results"][0]["relations"]
            valid = source["fullName"] == doc and target["name"] == name and any(
                l["path"] == path and l["startLine"] in lines for l in target["locations"]) and any(
                e["targetId"] == target["id"] and e["path"] == doc and e["kind"] == "documents_symbol" for e in edges)
        elif recipe == "graphify-one":
            doc = item["doc"]
            text = call("query_graph", {"question": name, "seeds": [doc], "depth": 2, "token_budget": 350})
            valid = (f"NODE {name} [src={path} loc=L{line} " in text
                     and re.search(re.escape(Path(doc).name) + r" --references \[EXTRACTED[^\]]*\]--> " + re.escape(Path(path).name), text)
                     and f"{Path(path).name} --contains [EXTRACTED]--> {name} at={path}:L{line}" in text)
            valid = bool(valid)
        elif recipe in ("graphify", "graphify-parallel"):
            doc = item["doc"]
            requests = [("shortest_path", {"source": Path(doc).name, "target": name}), ("get_node", {"label": name})]
            route, target = many(requests) if recipe == "graphify-parallel" else [call(*req) for req in requests]
            valid = (f"{Path(doc).name} --references [EXTRACTED]--> {Path(path).name} --contains [EXTRACTED]--> {name}" in route
                     and f"Source: {path} L{line}\n" in target + "\n")
        elif recipe == "relations":
            source, target = item["ids"]
            edges = json.loads(call("relations", {"ids": [source], "direction": "outgoing", "edgeKinds": ["calls"]}))["results"][0]
            valid = (edges["id"] == source and any(e["targetId"] == target and e["kind"] == "calls" and e["path"] == path
                     and e["startLine"] == line and e["certainty"] == "Resolved" for e in edges["relations"]))
        elif recipe in ("lookup", "lookup-typed"):
            arguments = {"query": name, "kind": "Type"} if recipe == "lookup-typed" else {"query": item.get("doc", name), "maxResults": 1}
            if "doc" in item:
                arguments["symbol"] = item["full_name"]
            payload = json.loads(call("lookup", arguments))
            if "doc" in item:
                valid = any(hit["name"] == item["full_name"] and hit["path"] == path and hit["line"] in lines
                            and any(binding == ["documents_symbol", "Candidate", "ExplicitMetadata", item["explicit_line"]]
                                    for binding in hit.get("bindings", [])) for hit in payload["matches"])
            else:
                valid = exact(payload["at"], item)
        else:
            raise ValueError(recipe)
    return {"correct": valid, "ms": rpc_ms, "calls": calls,
            "tokens": sum(c["input_tokens"] + c["output_tokens"] for c in calls)}


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("config", type=Path)
    parser.add_argument("output", type=Path)
    parser.add_argument("--rounds", type=int, default=7)
    parser.add_argument("--repeats", type=int, default=5)
    args = parser.parse_args()
    if args.rounds <= 0 or args.repeats <= 0:
        parser.error("--rounds and --repeats must be positive")
    config = json.loads(args.config.read_text(encoding="utf-8-sig"))
    import tiktoken
    encoder = tiktoken.get_encoding("o200k_base")
    args.output.mkdir(parents=True, exist_ok=False)
    (args.output / "config.json").write_text(compact(config), encoding="utf-8")
    (args.output / "measurement.json").write_text(compact({
        "encoding": "o200k_base", "tokenizer_version": tiktoken.__version__,
        "tokens": "BPE of compact name+arguments JSON and literal response content text, without transport wrapping.",
        "schema": "Estimated tokens if name, description and parameter schema of every advertised tool plus server instructions are loaded once per session. No annotations or duplicate structured_content.",
        "latency": "Wall time from request send to parsed response; independent parallel calls time the full group once. Excludes setup, token counting and client validation.",
        "quality": "Accept either the declaration keyword line or first attribute line at the exact path. Each trial is kept, including failed quality checks."
    }), encoding="utf-8")
    trials = []
    with (args.output / "trials.jsonl").open("w", encoding="utf-8") as out:
        for r in range(args.rounds):
            arms = list(config["arms"])
            random.Random(8401 + r).shuffle(arms)
            for arm in arms:
                settings = config["arms"][arm]
                items = list(config["tasks"][settings["suite"]])
                fixed = items[0]
                if len(items) > 1:
                    items = items[1:]
                random.Random(174 + r).shuffle(items)
                schedule = [("first", fixed), *(("rotating", i) for i in items), *(("repeat", fixed) for _ in range(args.repeats))]
                with (args.output / f"{arm}-{r}.stderr").open("wb") as errors:
                    session = Session(settings, errors, encoder)
                    try:
                        protocol = {"tools": session.schemas, "instructions": session.instructions, "tokens": session.schema_tokens}
                        (args.output / f"{arm}-schema.json").write_text(compact(protocol), encoding="utf-8")
                        for group, item in schedule:
                            row = {"arm": arm, "round": r, "group": group, "task": item, "schema_tokens": session.schema_tokens,
                                   "ready_ms": session.ready_ms, **task(session, settings["recipe"], item)}
                            out.write(compact(row) + "\n")
                            out.flush()
                            trials.append(row)
                            if not row["correct"]:
                                print(f"Wrong evidence: {arm}/{item['name']}", flush=True)
                    finally:
                        session.close()
    summary = {}
    for arm in config["arms"]:
        summary[arm] = {}
        for group in ("first", "rotating", "repeat"):
            sample = [x for x in trials if x["arm"] == arm and x["group"] == group]
            latency = [x["ms"] for x in sample]
            summary[arm][group] = {"n": len(sample), "correct": sum(x["correct"] for x in sample),
                                   "median_ms": statistics.median(latency), "min_ms": min(latency), "max_ms": max(latency),
                                   "median_tokens": statistics.median(x["tokens"] for x in sample),
                                   "median_input_tokens": statistics.median(sum(c["input_tokens"] for c in x["calls"]) for x in sample),
                                   "median_output_tokens": statistics.median(sum(c["output_tokens"] for c in x["calls"]) for x in sample),
                                   "correct_only_median_ms": statistics.median(x["ms"] for x in sample if x["correct"])
                                   if any(x["correct"] for x in sample) else None}
        all_rows = [x for x in trials if x["arm"] == arm]
        sessions = [[x for x in all_rows if x["round"] == r] for r in range(args.rounds)]
        answer_counts = {n for n in [1, 3, 10, len(sessions[0])] if n <= len(sessions[0])}
        cumulative = {}
        for n in sorted(answer_counts):
            samples = [session[0]["ready_ms"] + sum(x["ms"] for x in session[:n]) for session in sessions]
            cumulative[str(n)] = {"median_ms": statistics.median(samples), "min_ms": min(samples), "max_ms": max(samples),
                                  "correct_answers": sum(x["correct"] for v in sessions for x in v[:n]),
                                  "total_answers": n * len(sessions)}
        summary[arm]["ready_plus_questions"] = cumulative
        summary[arm]["session_schema_tokens"] = all_rows[0]["schema_tokens"]
        summary[arm]["amortized_tokens_per_task"] = (sum(x["tokens"] for x in all_rows)
                                                      + args.rounds * all_rows[0]["schema_tokens"]) / len(all_rows)
    for prior, candidate in config.get("parity", []):
        expected = {}
        for row in trials:
            if row["arm"] not in (prior, candidate):
                continue
            key = (row["task"]["name"], row["task"].get("doc"))
            bodies = [json.loads(c["text"]) for c in row["calls"]]
            digest = hashlib.sha256(json.dumps(bodies, sort_keys=True, ensure_ascii=False).encode()).hexdigest()
            if expected.setdefault(key, digest) != digest:
                raise ValueError(f"Different JSON for {prior}, {candidate}, task {key}.")
    (args.output / "summary.json").write_text(json.dumps(summary, indent=2), encoding="utf-8")
    print(json.dumps(summary))


if __name__ == "__main__":
    main()
