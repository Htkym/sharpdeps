from contextlib import closing
from hashlib import sha256
from pathlib import Path
import json
import os
import sqlite3
import subprocess
import sys

from queries import client, summarize
from verify import launch, sync


def impact(db, call, epoch):
    targets = db.execute("""
        SELECT sid, full_name FROM symbols WHERE is_test=0 AND in_degree>0
        ORDER BY in_degree DESC, sid LIMIT 104
    """).fetchall()
    assert len(targets) == 104
    results, replies = [], []

    def query(sid, **options):
        text, elapsed = call("relations", {"mode": "impact", "symbol": f"#{sid}", **options})
        result = json.loads(text)
        assert result["epoch"] == epoch
        return result, elapsed, len(text.encode())

    warmup = [query(sid)[1] for sid, _ in targets[100:]]
    for sid, name in targets[:100]:
        compact, elapsed, size = query(sid)
        assert size <= 2048
        replies.append(compact)
        results.append({"symbol": name, "ms": elapsed, "bytes": size, "truncated": compact["truncated"]})
    for (sid, _), row, compact in zip(targets[:100], results, replies, strict=True):
        extended, elapsed, _ = query(sid, limit=256)
        row.update(limit_256_ms=elapsed, limit_256_truncated=extended["truncated"])
        for key in ("affectedTests", "affectedEndpoints", "affectedDocs"):
            items = extended[key]
            assert len(items) == len(set(items)) <= 256
            if not compact["truncated"]:
                assert compact[key] == items
            elif not extended["truncated"]:
                selected = set(compact[key])
                assert compact[key] == [item for item in items if item in selected]
            assert bool(compact[key]) == bool(items)
            row[key] = len(items)
            row["shown_" + key] = len(compact[key])
    assert results[0]["affectedTests"] > 0 and results[0]["affectedEndpoints"] > 0
    return {"warmup_ms": warmup, "queries": results}


def verify(root, cli, index):
    def git(*args):
        return subprocess.check_output(["git", *args], cwd=root).strip()

    if Path(git("rev-parse", "--show-toplevel").decode()).resolve() != root:
        raise ValueError("Pass the root of the disposable Jellyfin checkout.")
    if git("rev-parse", "HEAD") != b"83d0d0e7f76e23e2e085c8ff67d28b772d35967d" or git("status", "--porcelain", "-uno"):
        raise ValueError("Use a clean, disposable checkout of the pinned Jellyfin revision.")
    if index.parent != root / ".sharpdeps" or index.exists():
        raise ValueError("Choose a new index file in the checkout's .sharpdeps directory.")
    if not (root / "src/Jellyfin.CodeAnalysis/bin/Debug/netstandard2.0/Jellyfin.CodeAnalysis.dll").is_file():
        raise ValueError("Build Jellyfin.CodeAnalysis in Debug before measuring edits.")
    relative = "Emby.Server.Implementations/Sorting/ProductionYearComparer.cs"
    source = root / relative
    if source.resolve() != source or git("ls-files", "--", relative) != relative.encode():
        raise ValueError("The probe requires a tracked source file without links.")
    original = source.read_bytes()
    marker = b"return 0;"
    offset = original.rindex(marker)
    if original[:offset].count(b"\n") != 51:
        raise ValueError("Unexpected method location.")
    os.chdir(root)
    full = sync(root, cli, "--index", index)
    assert full["syncMode"] == "tier2-full" and full["files"] == 2404
    assert full["nodes"] >= 30997 and full["edges"] >= 91647
    epoch = full["epoch"]
    with closing(sqlite3.connect(index.as_uri() + "?mode=ro", uri=True)) as db:
        def files():
            return set(db.execute("SELECT path FROM files"))

        initial = files()
        assert len(initial) == 2404 and db.execute("SELECT count(*) FROM projects").fetchone() == (41,)

        def series(count, publish):
            nonlocal epoch
            current = original

            def write(content):
                nonlocal current, epoch
                if source.read_bytes() != current:
                    raise RuntimeError("Concurrent edit detected. Leaving the changed file untouched.")
                source.write_bytes(content)
                current = content
                epoch += 1
                publish()
                assert int(db.execute("SELECT value FROM meta WHERE key='state_epoch'").fetchone()[0]) == epoch
                assert files() == initial
                assert db.execute("SELECT sha256 FROM files WHERE path=?", (relative,)).fetchone() == (sha256(current).digest(),)

            try:
                for i in range(count):
                    write(original[:offset] + f"return {1 + i % 9};".encode() + original[offset + len(marker):])
            finally:
                if current != original:
                    write(original)

        def standalone():
            result = sync(root, cli, "--index", index)
            assert result["syncMode"] == "tier1a-local" and result["files"] == 2404 and result["epoch"] == epoch

        series(5, standalone)
        with client(root, cli, "--index", index, "--allow-mutations") as (call, _):
            assert call("sync", {})[0].startswith(f"noop (epoch: {epoch}) 2404 files,")
            samples, watcher_joins = [], []

            def resident():
                text, elapsed = call("sync", {})
                mode, _, details = text.partition(" ")
                assert mode in ("tier1a-local", "noop") and details.startswith(f"(epoch: {epoch}) 2404 files,"), text
                if mode == "noop":
                    watcher_joins.append(len(samples))
                samples.append(elapsed)

            series(24, resident)
            dense = impact(db, call, epoch)
        print(json.dumps({"watcher_joins": watcher_joins, "epoch": epoch,
                          "warmup_ms": samples[:4], "samples_ms": samples[4:-1],
                          "warm_ms": summarize(samples[4:-1]), "restore_ms": samples[-1], "impact": dense}))
    status = json.loads(subprocess.check_output([*launch(cli), "sync", "--root", root, "--index", index, "--check", "--json"]))
    assert status["freshness"] == "fresh" and status["epoch"] == epoch
    assert not git("status", "--porcelain", "-uno")


if __name__ == "__main__":
    verify(*(Path(arg).resolve() for arg in sys.argv[1:]))
