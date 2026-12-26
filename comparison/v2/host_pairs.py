from contextlib import closing
from hashlib import sha256
import json
from pathlib import Path
import sqlite3
import sys
import time

from queries import client, check_impact, check_hops
from standalone import stored
from verify import check_call


def starts(base, baseline, candidate, output, *, before_pair=None):
    empty = base.parent / "empty"
    assert empty.is_dir() and not (empty / ".sharpdeps").exists()
    builds = [("baseline", baseline), ("candidate", candidate)]
    expected = {}
    with output.open("x", encoding="utf8") as stream:
        for pair in range(8):
            if before_pair:
                before_pair()
            for source in ("empty", "git", "plain") if pair % 2 == 0 else ("plain", "git", "empty"):
                root = empty if source == "empty" else base / source
                args = ["--allow-mutations"] if source == "empty" else ["--index", root / ".sharpdeps/index.sqlite"]
                for key, cli in (reversed(builds) if pair % 2 else builds):
                    row = dict(pair=pair, source=source, build=key)
                    if source != "empty":
                        epoch, snapshot, *_ = stored(root, (root / "Guide0.md").read_bytes(), "Device22")
                        row.update(epoch=epoch, snapshot=snapshot)
                    start = time.perf_counter_ns()
                    with client(root, cli, *args, startup=row) as (call, size):
                        row["schema_bytes"] = size
                        if source == "empty":
                            assert not (root / ".sharpdeps").exists()
                        else:
                            text, ms = call("relations", {"mode": "impact", "symbol": "Area25.Device25.Normalize"})
                            check_impact(text, epoch)
                            assert text == expected.setdefault((source, key), text)
                            if key == "candidate":
                                check_hops(json.loads(text))
                            row.update(ms=ms, bytes=len(text.encode()), sha256=sha256(text.encode()).hexdigest())
                    row["exit_ms"] = (time.perf_counter_ns() - start) / 1e6
                    assert size == (4562 if key == "baseline" else 4810)
                    print(json.dumps(row), file=stream, flush=True)
            print("pair", pair + 1, flush=True)


def edits(root, baseline, candidate, output, *, before_pair=None):
    builds = [("baseline", baseline), ("candidate", candidate)]
    index = root / ".sharpdeps/index.sqlite"
    guide = root / "Guide0.md"
    file = root / "Area25/Device25.cs"
    docs, code = guide.read_bytes(), file.read_bytes()
    assert b"value + 100" in code and b"Device22" in docs
    epoch = stored(root, docs, "Device22")[0]

    with output.open("x", encoding="utf8") as stream, closing(sqlite3.connect(index.as_uri() + "?mode=ro", uri=True)) as db:
        for pair in range(8):
            if before_pair:
                before_pair()
            for key, cli in (reversed(builds) if pair % 2 else builds):
                sample = dict(pair=pair, build=key)
                with client(root, cli, "--allow-mutations", startup=sample) as (call, size):
                    init, sample["noop_ms"] = call("sync", {})
                    assert init.startswith(f"noop (epoch: {epoch}) 2029 files"), init

                    def impact():
                        text, ms = call("relations", {"mode": "impact", "symbol": "Area25.Device25.Normalize"})
                        check_impact(text, epoch)
                        return ms

                    sample["first_ms"] = impact()
                    turns = [
                        (guide, docs.replace(b"Device22", b"Device44"), "Device44", "doc"),
                        (guide, docs, "Device22", "doc_reset"),
                        (file, code.replace(b"value + 100", b"Limit(value) - 31"), "Limit", "code"),
                        (file, code, None, "code_reset")
                    ]
                    current = {guide: docs, file: code}
                    try:
                        for path, data, target, name in turns:
                            if path.read_bytes() != current[path]:
                                raise RuntimeError("Concurrent edit. Leaving the file untouched.")
                            assert data != current[path]
                            path.write_bytes(data)
                            current[path] = data
                            reply, ms = call("sync", {})
                            epoch += 1
                            assert f"(epoch: {epoch}) 2029 files" in reply, reply
                            elapsed = impact()
                            digest = sha256(data).digest()
                            assert db.execute("SELECT sha256 FROM files WHERE path=?", (path.relative_to(root).as_posix(),)).fetchone() == (digest,)
                            if path == guide:
                                assert stored(root, data, target)[0] == epoch
                            else:
                                check_call(db, target)
                            sample[name] = dict(sync_ms=ms, impact_ms=elapsed, msg=reply, sha256=digest.hex(), again_ms=impact())
                    finally:
                        for path, content in ((guide, docs), (file, code)):
                            if current[path] != content and path.read_bytes() == current[path]:
                                path.write_bytes(content)
                print(json.dumps(sample), file=stream, flush=True)
            print(pair, epoch, flush=True)


if __name__ == "__main__":
    {"starts": starts, "edits": edits}[sys.argv[1]](*(Path(arg).resolve() for arg in sys.argv[2:]))
