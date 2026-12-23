from contextlib import closing
from hashlib import sha256
from pathlib import Path
import json
import sqlite3
import subprocess
import sys
import time

from verify import launch


def verify(base, worktree, cli):
    def git(*args):
        subprocess.run(["git", "-c", "core.autocrlf=false", "-c", "commit.gpgsign=false",
                        "-c", "user.name=Fixture", "-c", "user.email=fixture@example.invalid", *args],
                       cwd=base, check=True, stdout=subprocess.DEVNULL)

    def command(*args):
        result = subprocess.run([*launch(cli), *args, "--root", worktree, "--json"], check=True, capture_output=True)
        return json.loads(result.stdout)

    assert not worktree.exists()
    db = base / ".sharpdeps/index.sqlite"
    assert db.is_file() and (base / "Services.slnx").is_file()
    if not (base / ".git").exists():
        git("init", "-q")
        git("add", ".")
        git("commit", "-qm", "Fixture")
    git("worktree", "add", "--detach", "-q", worktree)
    before = sha256(db.read_bytes()).hexdigest()
    with closing(sqlite3.connect(db.as_uri() + "?mode=ro", uri=True)) as main:
        nodes, edges = main.execute("SELECT (SELECT count(*) FROM symbols), (SELECT count(*) FROM edges)").fetchone()
    (worktree / "Area25/QueueReader.cs").write_text(
        "namespace Area25;\npublic class QueueReader { public int Load() => Device25.Run(42); }\n")
    start = time.perf_counter()
    result = command("sync", "--trusted", "--quiet")
    elapsed = 1000 * (time.perf_counter() - start)
    overlay = worktree / ".sharpdeps/overlay.sqlite"
    assert result["syncMode"] == "worktree-overlay" and result["files"] == 2030
    assert result["nodes"] > nodes and result["edges"] > edges
    assert not (worktree / ".sharpdeps/index.sqlite").exists()
    assert overlay.stat().st_size <= 2_000_000
    assert "Area25.Device25.Run" in command("relations", "Area25.QueueReader.Load")["text"]
    assert "Area25.QueueReader.Load" in command("relations", "Area25.Device25.Run", "--direction", "incoming")["text"]
    with closing(sqlite3.connect(overlay.as_uri() + "?mode=ro", uri=True)) as delta:
        assert delta.execute("SELECT path FROM files").fetchall() == [("Area25/QueueReader.cs",)]
    assert before == sha256(db.read_bytes()).hexdigest()
    print(json.dumps(dict(ms=round(elapsed, 2), bytes=overlay.stat().st_size, main=before,
                          main_symbols=nodes, main_edges=edges, **result)), flush=True)
    assert elapsed <= 2000


if __name__ == "__main__":
    verify(*(Path(arg).resolve() for arg in sys.argv[1:]))
