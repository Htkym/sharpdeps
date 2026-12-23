from hashlib import sha256
import json
from pathlib import Path
import subprocess
import sys

from queries import client, check_impact, launch


def compare(main, tree, baseline, candidate, output):
    dbs = [main / ".sharpdeps/index.sqlite", tree / ".sharpdeps/overlay.sqlite"]
    assert (tree / ".git").is_file() and not (tree / ".sharpdeps/index.sqlite").exists()

    def hashes():
        for db in dbs:
            wal = db.with_name(db.name + "-wal")
            assert not wal.exists() or wal.stat().st_size == 0
        return [sha256(db.read_bytes()).hexdigest() for db in dbs]

    before = hashes()
    symbol = "Area25.Device25.Normalize"
    added = "Area25.QueueReader.Load"
    expected = {}
    for name in [symbol, added]:
        result = json.loads(subprocess.check_output([*launch(baseline), "relations", "--impact", name,
                                                     "--root", tree, "--json"]))
        assert result["mode"] == "worktree-overlay"
        expected[name] = result
    epoch = expected[symbol]["epoch"]
    builds = [("baseline", baseline), ("candidate", candidate)]
    with output.open("x", encoding="utf8") as out:
        for pair in range(6):
            for build, cli in (reversed(builds) if pair % 2 else builds):
                row = dict(pair=pair, build=build, epoch=epoch, databases=before)
                with client(tree, cli, startup=row) as (call, size):
                    assert size == 4562
                    timings = []
                    for _ in range(21):
                        text, ms = call("relations", {"mode": "impact", "symbol": symbol})
                        assert check_impact(text, epoch) == expected[symbol]
                        timings.append(ms)
                    row.update(first=timings[0], repeats=timings[1:], sha256=sha256(text.encode()).hexdigest())
                    text, row["overlay_only"] = call("relations", {"mode": "impact", "symbol": added})
                    assert json.loads(text) == expected[added]
                assert hashes() == before
                print(json.dumps(row), file=out, flush=True)


if __name__ == "__main__":
    compare(*(Path(arg).resolve() for arg in sys.argv[1:]))
