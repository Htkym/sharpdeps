from contextlib import closing
from hashlib import sha256
import json
import os
from pathlib import Path
import sqlite3
import subprocess
import sys

from queries import client, compare_impact, direct_impact


def compare(index, baseline, candidate, output, *, before_pair=None):
    root = index.parent.parent
    source = "Emby.Server.Implementations/Sorting/ProductionYearComparer.cs"
    path = root / source

    def git(*args):
        return subprocess.check_output(["git", *args], cwd=root).strip()

    if index.parent != root / ".sharpdeps" or not index.is_file():
        raise ValueError("Pass a saved Jellyfin index inside .sharpdeps.")
    if (git("rev-parse", "HEAD") != b"83d0d0e7f76e23e2e085c8ff67d28b772d35967d" or
            git("status", "--porcelain", "-uno") or path.resolve() != path or
            git("ls-files", "--", source) != source.encode() or
            Path(git("rev-parse", "--show-toplevel").decode()).resolve() != root):
        raise ValueError("Use a clean, disposable checkout of the pinned Jellyfin revision.")
    original = path.read_bytes()
    marker = b"return 0;"
    offset = original.rindex(marker)
    assert original[:offset].count(b"\n") == 51
    os.chdir(root)
    tools = [("baseline", baseline), ("candidate", candidate)]
    copies = {key: index.with_name(output.stem + "-" + key + ".sqlite") for key, _ in tools}
    with closing(sqlite3.connect(index.as_uri() + "?mode=ro", uri=True)) as db:
        initial = int(db.execute("SELECT value FROM meta WHERE key='state_epoch'").fetchone()[0])
        targets = db.execute("""
            SELECT sid FROM symbols WHERE is_test=0 AND in_degree>0 ORDER BY in_degree DESC,sid LIMIT 100
        """).fetchall()
        assert len(targets) == 100
        files = db.execute("SELECT path FROM files ORDER BY path").fetchall()
        assert len(files) == 2404
        for copy in copies.values():
            copy.touch(exist_ok=False)
            with closing(sqlite3.connect(copy)) as working:
                db.backup(working)
    with output.open("x", encoding="utf8") as stream:
        for pair in range(8):
            if before_pair:
                before_pair()
            expected = {}
            content = original[:offset] + f"return {pair+1};".encode() + original[offset+len(marker):]
            for label, cli in (reversed(tools) if pair % 2 else tools):
                working = copies[label]
                row = dict(pair=pair, build=label, order=[256, 0] if pair % 2 else [0, 256])
                epoch = initial + 2*pair
                with closing(sqlite3.connect(working.as_uri() + "?mode=ro", uri=True)) as db, \
                        client(root, cli, "--index", working, "--allow-mutations", startup=row) as (call, _):
                    noop, row["noop_ms"] = call("sync", {})
                    assert noop.startswith(f"noop (epoch: {epoch}) 2404 files,"), noop

                    def publish(before, data, key):
                        nonlocal epoch
                        if path.read_bytes() != before:
                            raise RuntimeError("Concurrent edit. Leaving the file untouched.")
                        path.write_bytes(data)
                        reply, row[key + "_ms"] = call("sync", {})
                        epoch += 1
                        mode, _, details = reply.partition(" ")
                        assert mode in ("tier1a-local", "noop") and details.startswith(f"(epoch: {epoch}) 2404 files,"), reply
                        row[key + "_mode"] = mode

                    def verify(data):
                        assert int(db.execute("SELECT value FROM meta WHERE key='state_epoch'").fetchone()[0]) == epoch
                        assert files == db.execute("SELECT path FROM files ORDER BY path").fetchall()
                        assert db.execute("SELECT sha256 FROM files WHERE path=?", (source,)).fetchone() == (sha256(data).digest(),)

                    try:
                        publish(original, content, "edit")
                        row["epoch"] = epoch
                        for limit in row["order"]:
                            timings = []
                            for (sid,) in targets:
                                args = {"mode": "impact", "symbol": f"#{sid}"}
                                if limit:
                                    args["limit"] = limit
                                text, ms = call("relations", args)
                                timings.append(ms)
                                assert json.loads(text)["epoch"] == epoch
                                assert limit or len(text.encode()) <= 2048
                                compare_impact(expected, label, sid, limit, text)
                            row[str(limit)] = timings
                        row["responses_sha256"] = sha256(b"\n".join(t.encode() for (key, _, _), t in expected.items() if key == label)).hexdigest()
                        row["file_sha256"] = sha256(content).hexdigest()
                        verify(content)
                        if label == "candidate":
                            row["selection"] = direct_impact(db, expected)
                        publish(content, original, "restore")
                        verify(original)
                    finally:
                        if path.read_bytes() == content:
                            path.write_bytes(original)
                print(json.dumps(row), file=stream, flush=True)
            assert len(expected) == 400 and not git("status", "--porcelain", "-uno")
            print("pair", pair + 1, flush=True)


if __name__ == "__main__":
    compare(*(Path(arg).resolve() for arg in sys.argv[1:]))
