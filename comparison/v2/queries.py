import itertools
import json
import math
import statistics
import subprocess
import sys
import time
from collections import Counter, defaultdict
from contextlib import contextmanager
from pathlib import Path

from verify import corpus, inputs, launch, reference, sync

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))
from measure_graph_queries import elapsed_ms, rpc


def summarize(samples):
    ordered = sorted(samples)
    return {"min": min(ordered), "median": statistics.median(ordered),
            "p95": ordered[math.ceil(.95 * len(ordered)) - 1], "max": max(ordered)}


@contextmanager
def client(root, cli, *flags, startup=None, opened=None):
    sequence = itertools.count(1)
    spawn = time.perf_counter_ns()
    with subprocess.Popen([*launch(cli), "mcp", "--root", root, "--trusted", *flags], stdin=subprocess.PIPE,
                          stdout=subprocess.PIPE, encoding="utf-8") as process:
        def call(tool, arguments):
            start = time.perf_counter_ns()
            result = rpc(process, "tools/call", {"name": tool, "arguments": arguments}, next(sequence))
            elapsed = elapsed_ms(start)
            if startup is not None and "total_ms" not in startup:
                startup["total_ms"] = elapsed_ms(spawn)
                startup["rss_bytes"] = resident_bytes(process)
            assert not result["isError"], result
            return result["content"][0]["text"], elapsed

        try:
            init = rpc(process, "initialize", {"protocolVersion": "2025-11-25", "capabilities": {},
                       "clientInfo": {"name": "sharpdeps-query-verification", "version": "2"}}, next(sequence))
            if startup is not None:
                startup["initialize_ms"] = elapsed_ms(spawn)
            rpc(process, "notifications/initialized", {})
            listed = rpc(process, "tools/list", {}, next(sequence))
            if startup is not None:
                startup["discovery_ms"] = elapsed_ms(spawn)
            listing = len(json.dumps(listed, ensure_ascii=False, separators=(",", ":")).encode())
            instructions = len(init["instructions"].encode())
            size = listing + instructions
            assert size <= 5000
            if opened:
                opened(process)
            yield call, size
            if startup is not None:
                startup.update(listing_bytes=listing, instructions_bytes=instructions, tool_count=len(listed["tools"]),
                               tools_bytes=len(json.dumps(listed["tools"], ensure_ascii=False, separators=(",", ":")).encode()))
        finally:
            process.stdin.close()
            try:
                process.wait(timeout=15)
            except subprocess.TimeoutExpired:
                process.kill()
                raise
        assert process.returncode == 0


def resident_bytes(process):
    if sys.platform == "linux":
        with open(f"/proc/{process.pid}/status") as status:
            return next(int(row.split()[1]) * 1024 for row in status if row.startswith("VmRSS:"))
    if sys.platform == "win32":
        import ctypes as c

        class Counters(c.Structure):
            _fields_ = [("cb", c.c_uint32), ("faults", c.c_uint32), ("peak", c.c_size_t),
                        ("working_set", c.c_size_t), ("other", c.c_size_t * 6)]

        counts = Counters()
        counts.cb = c.sizeof(counts)
        if not c.windll.psapi.GetProcessMemoryInfo(c.c_void_p(int(process._handle)), c.byref(counts), counts.cb):
            raise c.WinError()
        return counts.working_set


def check_hops(reply):
    hops = reply["hops"]
    assert reply["seeds"] and reply["changeScope"] in {"local", "cascade", "docs-only"}
    names = set()
    for group in ("affectedTests", "affectedEndpoints", "affectedDocs"):
        labels = reply[group]
        assert len(set(labels)) == len(labels)
        distances = [hops[label] for label in labels]
        assert distances == sorted(distances) and all(0 <= d <= 8 for d in distances)
        names.update(labels)
    assert names == set(hops)


def compare_impact(expected, label, sid, limit, text):
    assert text == expected.setdefault((label, sid, limit), text), (label, sid, limit)
    reply = json.loads(text)
    if label == "candidate":
        check_hops(reply)
    other = expected.get(("candidate" if label == "baseline" else "baseline", sid, limit))
    if other:
        prior = json.loads(other)
        for field in ("affectedTests", "affectedEndpoints", "affectedDocs"):
            if not reply["truncated"] and not prior["truncated"]:
                assert set(reply[field]) == set(prior[field])
            assert bool(reply[field]) == bool(prior[field])
    if label == "candidate" and (label, sid, 0) in expected and (label, sid, 256) in expected:
        compact = json.loads(expected[label, sid, 0])
        extended = json.loads(expected[label, sid, 256])
        for field in ("affectedTests", "affectedEndpoints", "affectedDocs"):
            assert compact[field] == extended[field][:len(compact[field])]


def direct_impact(db, replies):
    fields = {10: "affectedDocs", 11: "affectedDocs", 12: "affectedEndpoints", 14: "affectedTests"}
    targets = {}
    for sid, kind, name, path in db.execute("""
        SELECT s.sid,s.kind,s.full_name,f.path FROM symbols s JOIN files f USING(file_id)
        WHERE s.kind IN (10,11,12,14)
    """):
        label = path if kind in (10, 11) else name.rsplit(".", 1)[0] if kind == 14 else name
        targets[sid] = fields[kind], label
    members, neighbors, degree = defaultdict(list), defaultdict(list), Counter()
    for source, target, kind, certainty in db.execute("SELECT src_sid,dst_sid,kind_id,certainty FROM edges"):
        degree[target] += 1
        if kind == 20:
            members[source].append((target, certainty))
        if kind not in (18, 21, 22):
            neighbors[target].append((source, certainty, kind in (1, 2, 14, 15) or kind >= 23))
        if kind in (1, 3, 11) and source != target:
            neighbors[source].append((target, certainty, False))

    counts = Counter()
    for (build, seed, limit), text in replies.items():
        if build != "candidate" or limit != 256:
            continue
        reply = json.loads(text)
        roots = [(seed, 1), *members[seed]]
        direct = [(0, certainty, sid) for sid, certainty in roots]
        for sid, certainty in roots:
            for other, confidence, expand in neighbors[sid]:
                direct.append((1, max(certainty, confidence), other))
                if expand:
                    direct.extend((1, max(certainty, confidence, c), child) for child, c in members[other])
        groups = defaultdict(dict)
        ranked = sorted((depth, c, -degree[sid], targets[sid]) for depth, c, sid in direct if sid in targets)
        for depth, _, _, (field, label) in ranked:
            groups[field].setdefault(label, depth)
        compact = json.loads(replies[build, seed, 0])
        for field in set(fields.values()):
            first = list(groups[field])
            assert reply[field][:len(first)] == first[:limit], (seed, field, first, reply[field])
            for label in first[:limit]:
                assert reply["hops"][label] == groups[field][label], (seed, label)
            counts["direct"] += len(first)
            counts["compact"] += sum(compact["hops"][label] <= 1 for label in compact[field])
        counts["queries"] += 1
        counts["truncated"] += int(compact["truncated"])
    assert counts["queries"] == 100
    return dict(counts)


def check_impact(first, epoch):
    expected = json.loads(first)
    assert expected["epoch"] == epoch and not expected["truncated"]
    assert expected["affectedTests"] == ["Area25.DashboardTests"]
    assert expected["affectedEndpoints"] == ["GET /dashboard"]
    assert sorted(expected["affectedDocs"]) == sorted(f"Guide{i}.md" for i in range(26))
    assert len(first.encode()) <= 2048
    return expected


def measure(root, cli, epoch):
    path = "Area25/Device25.cs"
    symbol = "Area25.Device25.Normalize"
    source = root / path
    original = source.read_bytes()
    newline = b"\r\n" if b"\r\n" in original else b"\n"
    declaration = b"    private static int Normalize(int value) => value + 100;"
    assert original.count(declaration) == 1
    initial_line = original[:original.index(declaration)].count(b"\n") + 1
    cases = [
        ("read", "read", {"targets": [symbol]}),
        ("inspect", "inspect", {"queries": [symbol]}),
        ("impact_symbol", "relations", {"mode": "impact", "symbol": symbol}),
        ("impact_file", "relations", {"mode": "impact", "symbols": [path]}),
    ]
    warmup, edits = 4, 20
    samples = {label: [] for label, _, _ in cases}
    with client(root, cli) as (call, size):
        try:
            first, first_ms = call("relations", cases[2][2])
            expected = check_impact(first, epoch)

            def impact(seed, test_hops, endpoint_hops, doc_hops):
                hops = dict.fromkeys(expected["affectedDocs"], doc_hops)
                hops["Area25.DashboardTests"] = test_hops
                hops["GET /dashboard"] = endpoint_hops
                return {**expected, "changeScope": "local", "seeds": [seed], "hops": hops}

            by_query = {"impact_symbol": impact(symbol, 3, 5, 2), "impact_file": impact(path, 1, 3, 1)}
            assert expected == by_query["impact_symbol"], first
            for i in range(warmup + edits):
                shift = 1 + i % 3
                current = declaration.replace(b"100", str(101 + i).encode())
                source.write_bytes(original.replace(declaration, newline * shift + current))
                line = initial_line + shift
                for label, tool, arguments in (cases if i % 2 == 0 else reversed(cases)):
                    text, ms = call(tool, arguments)
                    if tool == "relations":
                        assert json.loads(text) == by_query[label], text
                    else:
                        assert "[dirty-remapped: run sync to refresh callers]" in text, text
                        assert f"{path}:{line}-{line}" in text and current.decode() in text, text
                        if tool == "inspect":
                            assert "[stale-lines]" in text and "calls_in=13" in text, text
                    if i >= warmup:
                        samples[label].append(ms)
        finally:
            source.write_bytes(original)
    return {"tools_and_instructions_bytes": size, "impact_bytes": len(first.encode()), "impact": expected,
            "first_impact_ms": first_ms, "warmup_edits": warmup, "measured_edits": edits,
            "warm_ms": {key: summarize(values) for key, values in samples.items()}, "samples_ms": samples}


def verify(root, cli):
    corpus(root, reference(cli))
    result = sync(root, cli)
    assert result["syncMode"] == "tier2-full" and result["files"] == 2029
    assert result["nodes"] >= 30997 and result["edges"] >= 91647
    paths = inputs(root)
    report = measure(root, cli, result["epoch"])
    assert inputs(root) == paths
    print(json.dumps(report), flush=True)


if __name__ == "__main__":
    verify(Path(sys.argv[1]).resolve(), Path(sys.argv[2]).resolve())
