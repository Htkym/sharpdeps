from contextlib import closing
from hashlib import sha256
import json
import os
from pathlib import Path
import sqlite3
import subprocess
import sys
import time

from queries import check_impact, client
from verify import check_call, corpus, inputs, launch, reference, sync


def setup(base, cli):
    if any((parent / ".git").exists() for parent in (base, *base.parents)):
        raise ValueError("Place the benchmark outside a repository")
    for name in ("git", "plain"):
        root = base / name
        corpus(root, reference(cli))
        if name == "git":
            for args in (["init", "-q", "-b", "fixtures"], ["-c", "core.autocrlf=false", "add", "."],
                         ["-c", "user.name=Test", "-c", "user.email=fixture@example.invalid", "-c",
                          "commit.gpgsign=false", "commit", "--quiet", "-m", "Record fixed 2029 inputs"]):
                subprocess.run(["git", *args], check=True, cwd=root)
        result = sync(root, cli)
        assert len(inputs(root)) == result["files"] == 2029 and result["syncMode"] == "tier2-full"
        (base / f"{name}_build.json").write_text(json.dumps(result), encoding="utf8")


def stored(root, content, device, index=None):
    path = index or root / ".sharpdeps/index.sqlite"
    with closing(sqlite3.connect(path.as_uri() + "?mode=ro", uri=True)) as db:
        state = dict(db.execute("SELECT key,value FROM meta WHERE key IN ('state_epoch','snapshot_id')"))
        digest, = db.execute("SELECT sha256 FROM files WHERE path='Guide0.md'").fetchone()
        assert digest == sha256(content).digest()
        assert db.execute("SELECT count(*) FROM files").fetchone() == (2029,)
        hits = db.execute("""
            SELECT s.sid,t.name,e.first_line FROM edges e JOIN symbols s ON s.sid=e.src_sid
            JOIN symbols t ON t.sid=e.dst_sid JOIN files f ON f.file_id=s.file_id
            WHERE e.kind_id=17 AND f.path='Guide0.md' AND s.full_name='取り込み設定 22'
            """).fetchall()
        assert len(hits) == 1 and hits[0][1:] == (device, 93), hits
        return int(state["state_epoch"]), state["snapshot_id"], hits[0][0], digest.hex()


def timed_sync(cli, location, env=None):
    command = [*launch(cli), "sync", *location, "--trusted", "--quiet", "--json"]
    start = time.perf_counter_ns()
    raw = subprocess.check_output(command, env=env, timeout=90)
    end = time.perf_counter_ns()
    return json.loads(raw), start, end


def edit(root, cli, before, content, device, epoch, snapshot, env=None, index=None):
    md = root / "Guide0.md"
    assert md.read_bytes() == before
    md.write_bytes(content)
    location = ["--root", root] + (["--index", index] if index else [])
    result, start, end = timed_sync(cli, location, env)
    assert result["syncMode"] == "markdown-delta" and result["files"] == 2029, result
    actual, current, sid, digest = stored(root, content, device, index)
    assert actual == result["epoch"] == epoch + 1 and current == result["snapshotId"] != snapshot, result
    reply = subprocess.check_output([*launch(cli), "relations", f"#{sid}", "--direction", "outgoing",
                                     "--edge-kind", "mentions_symbol", *location, "--json"], timeout=60)
    query = json.loads(reply)
    assert query["epoch"] == actual and query["results"][0]["path"] == "Guide0.md", query
    assert f".{device} [#" in query["text"], query
    return dict(ms=(end - start) / 1e6, start=start, end=end, epoch=actual, snapshot=current,
                sha256=digest, sid=sid, device=device, files=result["files"], nodes=result["nodes"], edges=result["edges"])


def rounds(base, binaries, output, pairs=5):
    if pairs < 5:
        raise ValueError("At least five alternating pairs are required")
    with output.open("x", encoding="utf8") as stream:
        for i in range(pairs):
            for name in (("git", "plain") if i % 2 == 0 else ("plain", "git")):
                root = base / name
                md = root / "Guide0.md"
                original = md.read_bytes()
                assert original.count(b"`Device22`") == 1 and b"`Device44`" not in original
                epoch, snapshot, _, _ = stored(root, original, "Device22")
                previous = original
                for side, (label, cli, options) in enumerate(binaries if i % 2 == 0 else reversed(binaries)):
                    text = original if side else original.replace(b"`Device22`", b"`Device44`")
                    device = "Device22" if side else "Device44"
                    sample = edit(root, cli, previous, text, device, epoch, snapshot,
                                  None if options is None else dict(os.environ, **options))
                    epoch, snapshot = sample["epoch"], sample["snapshot"]
                    previous = text
                    print(json.dumps(dict(pair=i, source=name, build=label, **sample)), file=stream, flush=True)
                assert md.read_bytes() == original
                print(name, i + 1, epoch, flush=True)


def signature(index):
    with closing(sqlite3.connect(index.as_uri() + "?mode=ro", uri=True)) as db:
        rows = db.execute("""
            SELECT s.kind,s.full_name,s.start_line,s.end_line,e.kind_id,t.full_name,e.first_line
            FROM files f JOIN symbols s ON s.file_id=f.file_id
            LEFT JOIN edges e ON e.src_sid=s.sid LEFT JOIN symbols t ON t.sid=e.dst_sid
            WHERE f.path='Guide0.md' ORDER BY 1,2,3,4,5,6,7
        """).fetchall()
        manifest = db.execute("SELECT path,hex(sha256) FROM files ORDER BY path").fetchall()
        assert len(manifest) == 2029 and len(rows) >= 30
        return sha256(json.dumps([manifest, rows]).encode()).hexdigest()


def first_impact(root, builds, output):
    with output.open("x", encoding="utf8") as stream:
        for i in range(5):
            for key, cli, index in (reversed(builds) if i % 2 else builds):
                epoch, *_ = stored(root, (root / "Guide0.md").read_bytes(), "Device22", index)
                sample = dict(pair=i, source=root.name, build=key, epoch=epoch)
                with client(root, cli, "--index", index, startup=sample) as (call, size):
                    text, ms = call("relations", {"mode": "impact", "symbol": "Area25.Device25.Normalize"})
                    check_impact(text, epoch)
                    sample.update(ms=ms, tools_and_instructions_bytes=size, impact_bytes=len(text.encode()))
                print(json.dumps(sample), file=stream, flush=True)


def builds_for(root, baseline, candidate):
    directory = root / ".sharpdeps"
    return [("baseline", baseline, directory / "prior.sqlite"),
            ("candidate", candidate, directory / "index.sqlite")]


def compare(base, baseline, candidate, output, *, before_pair=None):
    if output.exists():
        raise FileExistsError(output)
    setup(base, candidate)
    with output.open("x", encoding="utf8") as stream:
        for name in ("git", "plain"):
            root = base / name
            md = root / "Guide0.md"
            before = md.read_bytes()
            assert before.count(b"`Device22`") == 1 and b"`Device44`" not in before
            after = before.replace(b"`Device22`", b"`Device44`")
            builds = builds_for(root, baseline, candidate)
            result = sync(root, baseline, "--index", builds[0][2])
            assert result["syncMode"] == "tier2-full" and result["files"] == 2029
            (base / f"{name}_prior.json").write_text(json.dumps(result), encoding="utf8")
            states = {key: stored(root, before, "Device22", db)[:2] for key, _, db in builds}
            initial = {key: signature(db) for key, _, db in builds}
            assert len(set(initial.values())) == 1
            for i in range(8):
                if before_pair:
                    before_pair()
                text, device = (before, "Device22") if i % 2 else (after, "Device44")
                for key, cli, db in (reversed(builds) if i % 2 else builds):
                    sample = edit(root, cli, md.read_bytes(), text, device, *states[key], index=db)
                    states[key] = sample["epoch"], sample["snapshot"]
                    print(json.dumps(dict(pair=i, source=name, build=key, **sample)), file=stream, flush=True)
                assert md.read_bytes() == text
                print(name, i + 1, states["candidate"][0], flush=True)
            for key, _, db in builds:
                assert signature(db) == initial[key]
            first_impact(root, builds, base / f"{name}_impact.jsonl")


def compare_code(base, baseline, candidate, output):
    with output.open("x", encoding="utf8") as stream:
        for name in ("git", "plain"):
            root = base / name
            source = root / "Area25/Device25.cs"
            before = source.read_bytes()
            assert before.count(b"value + 100") == 1
            builds = builds_for(root, baseline, candidate)
            guide = (root / "Guide0.md").read_bytes()

            def checked_state(index, content, target):
                with closing(sqlite3.connect(index.as_uri() + "?mode=ro", uri=True)) as db:
                    check_call(db, target)
                    row = db.execute("SELECT sha256 FROM files WHERE path='Area25/Device25.cs'").fetchone()
                    assert row == (sha256(content).digest(),)
                return stored(root, guide, "Device22", index)[:2]

            states = {key: checked_state(index, before, None) for key, _, index in builds}
            edits = (b"value + 101", b"value + 102", b"Limit(value) - 31", b"Scale(value) - 32",
                     b"Limit(value) - 33", b"value + 100")
            try:
                for i, body in enumerate(edits):
                    content = before.replace(b"value + 100", body)
                    target = body.partition(b"(")[0].decode() if b"(" in body else None
                    for key, cli, index in (reversed(builds) if i % 2 else builds):
                        epoch, snapshot = states[key]
                        source.write_bytes(content)
                        result, start, end = timed_sync(cli, ["--root", root, "--index", index])
                        assert result["files"] == 2029 and result["syncMode"] == "tier1a-local", result
                        states[key] = checked_state(index, content, target)
                        assert states[key] == (epoch + 1, result["snapshotId"]) and result["snapshotId"] != snapshot
                        assert result["epoch"] == epoch + 1
                        sample = dict(pair=i, source=name, build=key, ms=(end - start) / 1e6, body=body.decode(),
                                      sha256=sha256(content).hexdigest(), **result)
                        print(json.dumps(sample), file=stream, flush=True)
                    print(name, i + 1, states["candidate"][0], flush=True)
            finally:
                if source.read_bytes() != before:
                    source.write_bytes(before)


if __name__ == "__main__":
    if sys.argv[1] == "setup":
        setup(Path(sys.argv[2]).resolve(), Path(sys.argv[3]).resolve())
    elif sys.argv[1] == "code":
        compare_code(*(Path(path).resolve() for path in sys.argv[2:]))
    elif sys.argv[1] == "compare":
        compare(*(Path(path).resolve() for path in sys.argv[2:]))
    else:
        directory, baseline, candidate, target = (Path(path).resolve() for path in sys.argv[1:])
        rounds(directory, [("baseline", baseline, None), ("candidate", candidate, None)], target)
