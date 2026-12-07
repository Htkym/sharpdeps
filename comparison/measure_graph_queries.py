"""Measure end-to-end graph query latency after verifying the CLI and MCP responses match."""

import argparse
import hashlib
import json
import statistics
import subprocess
import time
from pathlib import Path


def command(path):
    executable = str(path.resolve())
    return ["dotnet", executable] if path.suffix.lower() == ".dll" else [executable]


def elapsed_ms(start):
    return (time.perf_counter_ns() - start) / 1_000_000


def rpc(process, method, params, identifier=None):
    message = {"jsonrpc": "2.0", "method": method, "params": params}
    if identifier is not None:
        message["id"] = identifier
    process.stdin.write(json.dumps(message) + "\n")
    process.stdin.flush()
    if identifier is None:
        return None
    for line in process.stdout:
        response = json.loads(line)
        if response.get("id") == identifier:
            if "error" in response:
                raise RuntimeError(response["error"])
            return response["result"]
    raise RuntimeError("MCP closed before replying")


def check(operation, data):
    if "errors" in data:
        raise RuntimeError(data["errors"])
    if operation == "find_symbols" and not data["results"][0]["matches"]:
        raise RuntimeError("The requested positive-control term returned no matches")
    if operation == "check_docs" and "counts" not in data:
        raise RuntimeError("Missing documentation check results")
    return hashlib.sha256(json.dumps(data, sort_keys=True, ensure_ascii=False).encode()).hexdigest()


def measure(args, operation):
    find = operation == "find_symbols"
    request = {"query": args.term} if find else {}
    cli_args = ["--term", args.term] if find else []
    options = ["--root", str(args.root.resolve()), "--index", args.index]
    times = {"cli_process_ms": [], "mcp_process_first_reply_ms": [], "mcp_first_call_ms": [], "mcp_repeat_call_ms": []}
    expected = None
    for _ in range(args.runs):
        start = time.perf_counter_ns()
        result = subprocess.run([*command(args.cli), operation.replace("_", "-"), *options, *cli_args],
                                capture_output=True, timeout=60)
        times["cli_process_ms"].append(elapsed_ms(start))
        payload = json.loads(result.stdout)
        expected_exit = int(not find and any(payload["counts"].values())) if "counts" in payload else 0
        if result.returncode != expected_exit:
            raise RuntimeError((result.returncode, payload))
        digest = check(operation, payload)
        if expected is not None and digest != expected:
            raise RuntimeError("Generation or response changed while measuring")
        expected = digest
        launch = time.perf_counter_ns()
        with subprocess.Popen([*command(args.mcp), *options], stdin=subprocess.PIPE, stdout=subprocess.PIPE,
                              encoding="utf-8") as process:
            try:
                rpc(process, "initialize", {"protocolVersion": "2025-03-26", "capabilities": {},
                    "clientInfo": {"name": "sharpdeps-comparison", "version": "1"}}, 1)
                rpc(process, "notifications/initialized", {})
                for index, label in enumerate(("mcp_first_call_ms", "mcp_repeat_call_ms"), start=2):
                    start = time.perf_counter_ns()
                    reply = rpc(process, "tools/call", {"name": operation, "arguments": request}, index)
                    times[label].append(elapsed_ms(start))
                    if index == 2:
                        times["mcp_process_first_reply_ms"].append(elapsed_ms(launch))
                    if check(operation, json.loads(reply["content"][0]["text"])) != expected:
                        raise RuntimeError("MCP and CLI returned different evidence")
            finally:
                process.stdin.close()
                try:
                    process.wait(timeout=10)
                except subprocess.TimeoutExpired:
                    process.kill()
                    process.wait()
    return {"samples": times, "median_ms": {k: statistics.median(v) for k, v in times.items()},
            "generation": payload["generation"], "result_sha256": expected}


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    for name in ("root", "cli", "mcp"):
        parser.add_argument("--" + name, type=Path, required=True)
    parser.add_argument("--term", required=True)
    parser.add_argument("--index", default=".sharpdeps/index.sqlite")
    parser.add_argument("--runs", type=int, default=5)
    args = parser.parse_args()
    if args.runs < 1:
        parser.error("runs must be positive")
    print(json.dumps({op: measure(args, op) for op in ("find_symbols", "check_docs")}, indent=2))
