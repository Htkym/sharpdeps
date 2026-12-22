from contextlib import closing
from hashlib import sha256
from pathlib import Path
import json
import sqlite3
import sys

from queries import check_impact, client, summarize
from verify import check_call, corpus, inputs, reference, sync


BINDING = """---
sharpdeps:
  symbols:
    - documentationId: "M:Area25.Device25.Run(System.Int32)"
      project: Area25/Area25.csproj
    - fullName: global::Area25.Device25.Normalize
---

[API](./Area25/Device25.cs)
"""


def edits(root, cli, rebuild):
    source, guide, other = root / "Area25/Device25.cs", root / "Guide0.md", root / "Guide1.md"
    original = {path: path.read_bytes() for path in (source, guide, other)}
    samples = {name: [] for name in ("markdown", "bindings", "two_documents", "body", "impact")}
    primes = {name: [] for name in samples}
    joined = 0
    with client(root, cli, "--allow-mutations") as (call, _):
        start, start_ms = call("sync", {"full": rebuild})
        assert start.startswith("tier2-full" if rebuild else "noop"), start
        paths = inputs(root)
        with closing(sqlite3.connect((root / ".sharpdeps/index.sqlite").as_uri() + "?mode=ro", uri=True)) as db:
            def generation():
                return int(db.execute("SELECT value FROM meta WHERE key='state_epoch'").fetchone()[0])

            epoch = generation()

            def impact():
                text, elapsed = call("relations", {"mode": "impact", "symbol": "Area25.Device25.Normalize"})
                check_impact(text, epoch)
                return elapsed

            cold_impact = impact()

            def publish(mode, *changed):
                nonlocal epoch, joined
                msg, elapsed = call("sync", {})
                expected = "tier1a-local" if mode == "body" else "markdown-delta"
                assert msg.startswith((expected, "noop")) and "2029 files" in msg, msg
                joined += int(msg.startswith("noop"))
                current = generation()
                assert 1 <= current - epoch <= len(changed), (msg, epoch, current)
                epoch = current
                for path in changed:
                    stored = db.execute("SELECT sha256 FROM files WHERE path=?",
                                        (path.relative_to(root).as_posix(),)).fetchone()
                    assert stored == (sha256(path.read_bytes()).digest(),), (path, msg)
                return elapsed

            try:
                for i in range(-5, 20):
                    for mode in ("bindings", "markdown", "two_documents"):
                        prefix = "" if mode == "markdown" else BINDING
                        guide.write_text(f"{prefix}# 機器管理 {mode} {i}\n\n## 設定 {i}\n\n利用するのは `Device25` です。\n",
                                         encoding="utf8")
                        changed = [guide]
                        if mode == "two_documents":
                            other.write_text(f"# 関連仕様 {i}\n\n[機器管理](Guide0.md)\n", encoding="utf8")
                            changed.append(other)
                        (primes if i < 0 else samples)[mode].append(publish(mode, *changed))
                        links = db.execute("""
                            SELECT d.raw_target, s.full_name FROM doc_links d
                            JOIN files f ON d.doc_file_id=f.file_id JOIN symbols s ON s.sid=d.resolved_sid
                            WHERE f.path='Guide0.md' AND d.link_kind=2
                        """).fetchall()
                        targets = db.execute("""
                            SELECT t.path FROM doc_links d JOIN files t ON d.resolved_file_id=t.file_id
                            JOIN files f ON d.doc_file_id=f.file_id WHERE f.path='Guide0.md' AND d.status=1
                        """).fetchall()
                        assert targets == ([("Area25/Device25.cs",)] if prefix else [])
                        if prefix:
                            assert ("M:Area25.Device25.Run(System.Int32)", "Area25.Device25.Run") in links, links
                            assert len(links) == 2
                        else:
                            assert not links
                for path in (guide, other):
                    path.write_bytes(original[path])
                publish("two_documents", guide, other)
                for i in range(-5, 20):
                    target = "Limit" if i % 2 == 0 else "Scale"
                    expression = f"{target}(value) - {i + 20}".encode()
                    source.write_bytes(original[source].replace(b"value + 100", expression))
                    times = primes if i < 0 else samples
                    times["body"].append(publish("body", source))
                    times["impact"].append(impact())
                    check_call(db, target)
                source.write_bytes(original[source])
                publish("body", source)
                check_call(db, None)
                assert inputs(root) == paths
            finally:
                for path, content in original.items():
                    if path.read_bytes() != content:
                        path.write_bytes(content)
    return {"rebuilt": rebuild, "initial_sync_ms": start_ms, "first_impact_ms": cold_impact, "watcher_joins": joined,
            "warmup_ms": primes, "warm_ms": {key: summarize(items) for key, items in samples.items()},
            "samples_ms": samples}


def standalone_markdown(root, cli):
    guide = root / "Guide0.md"
    original = guide.read_bytes()
    assert original.count(b"Device22") == 1
    paths = inputs(root)
    with closing(sqlite3.connect((root / ".sharpdeps/index.sqlite").as_uri() + "?mode=ro", uri=True)) as db:
        epoch = int(db.execute("SELECT value FROM meta WHERE key='state_epoch'").fetchone()[0])

        def publish(content, target):
            nonlocal epoch
            guide.write_bytes(content)
            result = sync(root, cli)
            assert result["syncMode"] == "markdown-delta" and result["files"] == 2029
            epoch += 1
            assert result["epoch"] == epoch and inputs(root) == paths
            assert db.execute("SELECT sha256 FROM files WHERE path='Guide0.md'").fetchone() == (sha256(content).digest(),)
            names = db.execute("""
                SELECT c.name FROM files f JOIN symbols s USING(file_id) JOIN edges e ON e.src_sid=s.sid
                JOIN symbols c ON c.sid=e.dst_sid WHERE f.path='Guide0.md' AND e.kind_id=17
            """).fetchall()
            assert sorted(name for name, in names) == sorted(f"Device{i if i != 22 else target}" for i in range(30))

        try:
            for target in (44, 45, 46):
                publish(original.replace(b"Device22", f"Device{target}".encode()), target)
        finally:
            publish(original, 22)


if __name__ == "__main__":
    root, cli = (Path(arg).resolve() for arg in sys.argv[1:])
    corpus(root, reference(cli))
    for rebuild in (True, False):
        print(json.dumps(edits(root, cli, rebuild)), flush=True)
    standalone_markdown(root, cli)
