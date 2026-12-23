from contextlib import closing
from hashlib import sha256
from pathlib import Path
import json
import sqlite3
import sys
import time

from queries import client, summarize
from verify import check_call, corpus, inputs, reference, sync


def verify(root, cli):
    corpus(root, reference(cli))
    epoch = sync(root, cli)["epoch"]
    before = inputs(root)
    database = (root / ".sharpdeps/index.sqlite").as_uri() + "?mode=ro"
    with client(root, cli) as (call, _), closing(sqlite3.connect(database, uri=True)) as db:
        assert call("sync", {"checkOnly": True})[0].startswith("fresh")

        def save(path, content):
            nonlocal epoch
            start = time.perf_counter_ns()
            (root / path).write_bytes(content)
            while True:
                current = int(db.execute("SELECT value FROM meta WHERE key='state_epoch'").fetchone()[0])
                elapsed = (time.perf_counter_ns() - start) / 1e6
                if current != epoch:
                    break
                assert elapsed < 15000, (path, epoch)
                time.sleep(.001)
            assert current == epoch + 1
            epoch = current
            saved = db.execute("SELECT sha256 FROM files WHERE path=?", (path,)).fetchone()
            assert saved == (sha256(content).digest(),)
            return elapsed

        for path in ("Guide0.md", "Area25/Device25.cs"):
            original = (root / path).read_bytes()
            samples = []
            try:
                for i in range(25):
                    target = "Scale" if i % 2 else "Limit"
                    if path.endswith(".cs"):
                        content = original.replace(b"value + 100", f"{target}(value) - {i + 20}".encode())
                    else:
                        content = original.replace(b"Device22", f"Device{i + 44}".encode())
                    samples.append(save(path, content))
                    if path.endswith(".cs"):
                        check_call(db, target)
            finally:
                save(path, original)
            print(json.dumps({"path": path, "warm_ms": summarize(samples[5:]), "warmup_ms": samples[:5],
                              "samples_ms": samples[5:]}), flush=True)
        check_call(db, None)
        assert inputs(root) == before


if __name__ == "__main__":
    verify(*(Path(arg).resolve() for arg in sys.argv[1:]))
