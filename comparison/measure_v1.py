"""Compare the installed tools on fresh copies of the bundled v1 fixture, without running paid agents."""
import argparse
from contextlib import closing
import hashlib
import json
import os
from pathlib import Path
import shutil
import sqlite3
import statistics
import subprocess
import time

from measure_connected_queries import Session, compact, milliseconds


BASE = Path(__file__).resolve().parent
CASES = [
    ("IDraftService", "locate", {"queries": ["IDraftService"]}),
    ("IDraftService", "inspect", {"queries": ["IDraftService"]}),
    ("LayoutEditor", "inspect", {"queries": ["LayoutEditor"]}),
    ("BrowserDraftService", "inspect", {"queries": ["BrowserDraftService"]}),
    ("BrowserDraftService DisplayHub", "relations", {"symbol": "BrowserDraftService", "to": "DisplayHub"}),
]
LIMITS = {"db_bytes": 30_000_000, "cold_ms": 25_000, "noop_ms": 150, "edit_ms": 1200, "markdown_ms": 150,
          "initialize_ms": 180, "schema_bytes": 5000, "output_bytes": 14000, "tokens": 5000}
RECALL = ("bridge", "di", "razor", "path", "caller")
COMPARED = ("db_bytes", "cold_ms", "noop_ms", "edit_ms", "initialize_ms", "output_bytes", "tokens")


def evaluate(rows):
    metrics = {}
    failures = []
    for arm in ("sharpdeps", "codegraph"):
        samples = [row for row in rows if row["arm"] == arm]
        if len(samples) < 5 or sorted(row["round"] for row in samples) != list(range(len(samples))):
            raise ValueError("At least five complete rounds required")
        metrics[arm] = {"recall": {key: sum(row[key] for row in samples) / len(samples) for key in RECALL}}
        for key in LIMITS:
            if key == "markdown_ms" and arm == "codegraph":
                continue
            values = [row[key] for row in samples]
            metrics[arm][key] = {"median": statistics.median(values), "min": min(values), "max": max(values)}
    if len(rows) != 2 * sum(row["arm"] == "sharpdeps" for row in rows):
        raise ValueError("Each trial requires a paired reference")
    for key, limit in LIMITS.items():
        sharp = metrics["sharpdeps"][key]["median"]
        if sharp > limit:
            failures.append(f"{key} exceeds {limit}")
        if key in COMPARED and sharp >= metrics["codegraph"][key]["median"]:
            failures.append(f"{key} did not beat CodeGraph")
    if sum(metrics["sharpdeps"]["recall"].values()) <= sum(metrics["codegraph"]["recall"].values()):
        failures.append("Combined recall did not beat CodeGraph")
    for row in rows:
        if not row["declaration"]:
            failures.append(f"{row['arm']} round {row['round']}: declaration not found")
        if row["arm"] == "sharpdeps":
            for key in RECALL:
                if not row[key]:
                    failures.append(f"round {row['round']}: missing {key}")
            if row["truncations"]:
                failures.append(f"round {row['round']}: truncated responses")
    return {"metrics": metrics, "failures": failures}


def run(command, cwd, env):
    start = time.perf_counter_ns()
    result = subprocess.run(command, cwd=cwd, env={**os.environ, **env}, capture_output=True, timeout=180)
    elapsed = milliseconds(start)
    if result.returncode:
        raise RuntimeError(f"{command}: exit {result.returncode}: {result.stdout[-800:]} {result.stderr[-800:]}")
    return elapsed, result.stdout.decode("utf-8-sig")


def measure(arm, number, executable, output, encoder):
    sharp = arm == "sharpdeps"
    root = output / f"{arm}-{number}"
    shutil.copytree(BASE / "fixture-v1", root, ignore=shutil.ignore_patterns("bin", "obj", ".sharpdeps", ".codegraph"))
    run(["dotnet", "restore", "Demo.slnx"], root, {})
    env = {} if sharp else {"CODEGRAPH_NO_DAEMON": "1", "CODEGRAPH_NO_DOWNLOAD": "1",
                             "CODEGRAPH_NO_UPDATE_CHECK": "1", "CODEGRAPH_TELEMETRY": "0"}
    db = root / (".sharpdeps/index.sqlite" if sharp else ".codegraph/codegraph.db")
    row = {"arm": arm, "round": number}
    command = executable + ["sync", "--trusted", "--root", str(root), "--target", "Demo.slnx", "--json"] if sharp else executable + ["sync"]
    inputs = [("cold", "tier2-full"), ("noop", "noop"), ("edit", "tier1a-local")]
    if sharp:
        inputs.append(("markdown", "markdown-delta"))
    for stage, expected in inputs:
        if stage == "edit":
            source = root / "Drafts.cs"
            before = source.read_bytes()
            after = before.replace(b', text);', b', text.Trim());')
            if before == after:
                raise ValueError("Fixture no longer contains the body edit")
            source.write_bytes(after)
        if stage == "markdown":
            with (root / "drafts.md").open("ab") as stream:
                stream.write(b"\nSave changes.\n")
        args = executable + ["init", "--yes", "--local-only"] if not sharp and stage == "cold" else command
        row[stage + "_ms"], result = run(args, root, env)
        (output / f"{root.name}-{stage}.txt").write_text(result, encoding="utf-8")
        if sharp and json.loads(result)["syncMode"] != expected:
            raise ValueError(f"Expected {expected}, got {result}")
        with closing(sqlite3.connect(db.as_uri() + "?mode=ro", uri=True)) as con:
            hashes = dict(con.execute("SELECT path, lower(hex(sha256)) FROM files" if sharp else "SELECT path, content_hash FROM files"))
        for path in ["Drafts.cs", "Endpoints.cs", "LayoutEditor.razor", "LayoutEditor.razor.cs"] + (["drafts.md"] if sharp else []):
            if hashes.get(path) != hashlib.sha256((root / path).read_bytes()).hexdigest():
                raise ValueError(f"{arm}/{stage} did not index {path}")
        if stage == "edit":
            row["db_bytes"] = sum(file.stat().st_size for file in [db, Path(str(db) + "-wal")] if file.exists())
    server = executable + (["mcp", "--root", str(root), "--trusted"] if sharp else
                           ["serve", "--mcp", "--path", str(root), "--no-watch", "--no-telemetry"])
    config = {"command": server, "cwd": str(root), "env": env}
    with (output / f"{root.name}.stderr").open("wb") as errors:
        session = Session(config, errors, encoder)
        try:
            row.update(initialize_ms=session.initialize_ms, schema_bytes=session.schema_bytes, ready_ms=session.ready_ms)
            calls = []
            for name, tool, args in CASES:
                request = (tool, args) if sharp else ("codegraph_explore", {"query": name})
                batch, _ = session.call_many([request])
                calls.extend(batch)
        finally:
            session.close()
    (output / f"{root.name}-calls.json").write_text(compact(calls), encoding="utf-8")
    texts = [call["text"] for call in calls]
    row.update(output_bytes=sum(len(text.encode()) for text in texts),
               tokens=sum(c["input_tokens"] + c["output_tokens"] for c in calls),
               truncations=sum(len(s.encode()) > 20_000 or "truncated" in s.lower() or "… use read" in s for s in texts),
               declaration="Drafts.cs:5" in texts[0] and "IDraftService" in texts[0],
               bridge="BrowserDraftService" in texts[1] and ("impl_bridge" in texts[1] or not sharp),
               di=("registers_scoped" if sharp else "AddScoped") in texts[1] and "Endpoints.cs" in texts[1],
               razor="LayoutEditor.razor:" in texts[2] and "IDraftService" in texts[2]
                     and (not sharp or any("injects_service " in line and "at LayoutEditor.razor:2" in line for line in texts[2].splitlines())),
               caller="SaveDraft" in texts[3] and ("calls_via_interface" in texts[3] or not sharp),
               path=all(term in texts[4] for term in ("DisplayHub", "/api/drafts", "calls_endpoint", "maps_route"))
                    if sharp else "DisplayHub" in texts[4] and "PostAsJsonAsync" in texts[4] and "MapPost" in texts[4])
    return row, config


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("sharpdeps", type=Path)
    parser.add_argument("codegraph", type=Path)
    parser.add_argument("output", type=Path)
    args = parser.parse_args()
    output = args.output.resolve()
    output.mkdir(parents=True, exist_ok=False)
    sharp = (["dotnet"] if args.sharpdeps.suffix == ".dll" else []) + [str(args.sharpdeps.resolve(strict=True))]
    cg = [str(args.codegraph.resolve(strict=True))]
    if args.codegraph.suffix == ".js":
        cg.insert(0, "node")
    _, version = run(cg + ["--version"], output, {"CODEGRAPH_TELEMETRY": "0", "CODEGRAPH_NO_UPDATE_CHECK": "1"})
    pin = json.loads((BASE / "pins.json").read_text())["codegraph"]["version"]
    if version.strip() != pin:
        raise ValueError(f"Expected CodeGraph {pin}, got {version}")
    import tiktoken
    encoder = tiktoken.get_encoding("o200k_base")
    rows = []
    arms = {}
    with (output / "trials.jsonl").open("w", encoding="utf-8") as stream:
        for number in range(5):
            order = [("codegraph", cg), ("sharpdeps", sharp)]
            for arm, command in (reversed(order) if number % 2 else order):
                row, config = measure(arm, number, command, output, encoder)
                rows.append(row)
                stream.write(compact(row) + "\n")
                stream.flush()
                arms[arm] = {**config, "recipe": arm, "suite": "v1"}
    (output / "agents.json").write_text(compact({"arms": arms}), encoding="utf-8")
    report = {"fixture": "fixture-v1", "codegraph": pin, "tiktoken": tiktoken.__version__,
              "agent_evaluation": "not run", "encoding": "o200k_base", **evaluate(rows)}
    (output / "summary.json").write_text(json.dumps(report, indent=2), encoding="utf-8")
    print(compact(report))
    if report["failures"]:
        raise SystemExit(1)


if __name__ == "__main__":
    main()
