from contextlib import closing
from hashlib import sha256
from itertools import permutations
import json
from pathlib import Path
import sqlite3
import subprocess
import sys

from queries import client, compare_impact, direct_impact


def compare(index, baseline, candidate, output, first=None, *, before_pair=None):
    root = index.parent.parent
    assert index.parent.name == ".sharpdeps" and index.is_file()
    assert subprocess.check_output(["git", "rev-parse", "HEAD"], cwd=root).strip() == b"83d0d0e7f76e23e2e085c8ff67d28b772d35967d"
    assert not subprocess.check_output(["git", "status", "--porcelain", "-uno"], cwd=root)
    expected = {}
    with closing(sqlite3.connect(index.as_uri() + "?mode=ro", uri=True)) as db, output.open("x", encoding="utf8") as log:
        targets = [sid for sid, in db.execute("""
            SELECT sid FROM symbols WHERE is_test=0 AND in_degree>0 ORDER BY in_degree DESC, sid LIMIT 104
            """)]
        assert len(targets) == 104 and db.execute("SELECT count(*) FROM files").fetchone() == (2404,)
        epoch = int(db.execute("SELECT value FROM meta WHERE key='state_epoch'").fetchone()[0])
        builds = [("baseline", baseline), ("candidate", candidate)]
        if first:
            builds.append(("first", first))
        schedule = list(permutations(builds)) * (2 if first else 4)
        for pair, group in enumerate(schedule):
            if before_pair:
                before_pair()
            reverse = pair % 4 >= 2 if not first else (pair + pair // 6) % 2 == 1
            for label, cli in group:
                sample = dict(pair=pair, build=label, epoch=epoch, order=[256, 0] if reverse else [0, 256])
                with client(root, cli, "--index", index, startup=sample) as (call, size):
                    def impact(sid, limit):
                        args = {"mode": "impact", "symbol": f"#{sid}"}
                        if limit:
                            args["limit"] = limit
                        text, elapsed = call("relations", args)
                        response = json.loads(text)
                        assert response["epoch"] == epoch and (limit or len(text.encode()) <= 2048)
                        compare_impact(expected, label, sid, limit, text)
                        return elapsed

                    sample["schema_bytes"] = size
                    sample["warmup_ms"] = [impact(sid, 0) for sid in targets[100:]]
                    for limit in sample["order"]:
                        sample[str(limit)] = [impact(sid, limit) for sid in targets[:100]]
                    assert sum(key == label for key, _, _ in expected) == 204
                    sample["responses_sha256"] = sha256(b"\n".join(t.encode() for (key, _, _), t in expected.items() if key == label)).hexdigest()
                if label == "candidate":
                    sample["selection"] = direct_impact(db, expected)
                print(json.dumps(sample), file=log, flush=True)
            print("pair", pair + 1, flush=True)
        assert int(db.execute("SELECT value FROM meta WHERE key='state_epoch'").fetchone()[0]) == epoch


if __name__ == "__main__":
    compare(*(Path(arg).resolve() for arg in sys.argv[1:]))
