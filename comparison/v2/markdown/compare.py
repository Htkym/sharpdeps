import json
import mmap
import os
import re
import sqlite3
import struct
import subprocess
import sys
import time
from contextlib import closing, contextmanager
from hashlib import sha256
from pathlib import Path
from zipfile import ZipFile

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))
from queries import client
from verify import launch

CORPUS = "2f2991534539e0546da08fbb0f16d8f1ad17ccc1b13f76333b8e0aa74e6880d6"
TITLE = "店頭モニターの初期設定"


def extract(path, target):
    if sha256(path.read_bytes()).hexdigest() != CORPUS:
        raise ValueError("Expected Syntamark.4.0.0-verification.zip")
    target.mkdir(parents=True)
    with ZipFile(path) as archive:
        for index in range(45):
            name = f"guide-{index:02d}.md"
            (target / name).write_bytes(archive.read("corpus/guides/" + name))
    assert sum(bool(line.strip()) for p in target.glob("*.md")
               for line in p.read_text(encoding="utf-8-sig").splitlines()) == 1810


def expected_issues(guides):
    issues = []
    for file in sorted(guides.glob("*.md")):
        for number, line in enumerate(file.read_text(encoding="utf-8-sig").splitlines(), 1):
            for target in re.findall(r"\]\((\.\./guide-\d\d\.md#確認|\./images/map\.png)\)", line):
                issues.append(f"broken_link guides/{file.name}:{number} {target}")
    assert len(issues) == 52
    return issues + ["issues: 52"]


def prepare_count(directory, cli):
    workspace = directory / "workspace"
    metrics = workspace / ".sharpdeps" / "metrics"
    result = subprocess.check_output([*launch(cli), "sync", "--full", "--root", workspace,
                                      "--trusted", "--quiet", "--json", "--metrics-directory", metrics])
    assert json.loads(result)["syncMode"] == "tier2-full"
    events = [json.loads(line)["payload"] for path in metrics.glob("*.jsonl")
              for line in path.read_text(encoding="utf8").splitlines()]
    counts = [e["value"] for e in events if e.get("name") == "markdown.prepare.calls"]
    assert counts == [45], counts
    return counts[0]


@contextmanager
def allocations(directory, hook):
    if not hook:
        yield lambda: 0
        return
    name = directory / 'alloc.bin'
    name.write_bytes(bytes(24))
    with name.open("r+b") as stream, mmap.mmap(stream.fileno(), 24) as view:
        before = {k: os.environ.get(k) for k in ("DOTNET_STARTUP_HOOKS", "SHARPDEPS_ALLOCATION_PROBE")}
        os.environ.update(DOTNET_STARTUP_HOOKS=str(hook), SHARPDEPS_ALLOCATION_PROBE=str(name))
        try:
            def sample():
                request = struct.unpack_from("<i", view)[0] + 1
                struct.pack_into("<i", view, 0, request)
                deadline = time.monotonic() + 20
                while struct.unpack_from("<i", view, 4)[0] != request:
                    if time.monotonic() >= deadline:
                        raise TimeoutError("Allocation counter unavailable")
                    time.sleep(0.001)
                return struct.unpack_from("<q", view, 8)[0]
            yield sample
        finally:
            for key, value in before.items():
                if value is None:
                    del os.environ[key]
                else:
                    os.environ[key] = value


def workspace(directory, cli, guides, hook):
    root = directory / "workspace"
    root.mkdir(parents=True)
    docs = root / "guides"
    docs.mkdir()
    for file in guides.glob("guide-*.md"):
        (docs / file.name).write_bytes(file.read_bytes())
    (root / "NuGet.Config").write_text("<configuration><packageSources><clear/></packageSources></configuration>")
    (root / "Display.csproj").write_text('<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup>'
        '<TargetFramework>net11.0</TargetFramework></PropertyGroup></Project>')
    (root / "Device.cs").write_text("public sealed class Device { public int Value => 1; }")
    subprocess.run(["dotnet", "restore", "-v:q"], cwd=root, check=True, stdout=subprocess.DEVNULL)
    path = docs / "guide-00.md"
    original = path.read_bytes()
    data = {}

    def record(key, start, value):
        data[key] = value if hook else (time.perf_counter_ns() - start) / 1e6
        assert data[key] > 0

    def command(key, *args):
        with allocations(directory, hook):
            start = time.perf_counter_ns()
            raw = subprocess.check_output([*launch(cli), *args, "--trusted", "--root", root, "--json"])
            count = struct.unpack_from("<q", (directory / "alloc.bin").read_bytes(), 16)[0] if hook else 0
            record(key, start, count)
        return json.loads(raw)

    full = command("build", "sync", "--quiet")
    assert full["epoch"] == 1 and full["syncMode"] == "tier2-full", full
    found = command("cli_locate", "locate", TITLE, "--scope", "docs")
    assert TITLE in found["text"] and "guides/guide-00.md:6" in found["text"], found
    check = command("cli_check", "check-docs")
    assert check["text"].splitlines() == expected_issues(guides)
    database = root / ".sharpdeps/index.sqlite"
    with closing(sqlite3.connect(database.as_uri() + "?mode=ro", uri=True, isolation_level=None)) as db:
        assert db.execute("SELECT count(*) FROM doc_links").fetchone()[0] == 111
        def epoch():
            return int(db.execute("SELECT value FROM meta WHERE key='state_epoch'").fetchone()[0])

        with allocations(directory, hook) as sample, client(root, cli) as (call, _):
            before = sample()
            text, elapsed = call("locate", {"queries": [TITLE], "scope": "docs"})
            data["mcp_locate"] = sample() - before if hook else elapsed
            assert text == found["text"]
            before = sample()
            text, elapsed = call("check_docs", {})
            data["mcp_check"] = sample() - before if hook else elapsed
            assert text == check["text"]
            assert call("sync", {"checkOnly": True})[0].startswith("fresh") and epoch() == 1
            for i in range(6):
                content = original + f"\n\n## UpdatedGuide{i}\n".encode()
                before = sample()
                start = time.perf_counter_ns()
                path.write_bytes(content)
                deadline = time.monotonic() + 20
                while epoch() == i + 1:
                    if time.monotonic() >= deadline:
                        raise TimeoutError(path)
                    time.sleep(0.001)
                record(f"save{i}", start, sample() - before)
                assert epoch() == i + 2 and db.execute("SELECT sha256 FROM files WHERE path='guides/guide-00.md'").fetchone()[0] == sha256(content).digest()
            assert "guides/guide-00.md" in call("locate", {"queries": ["UpdatedGuide5"], "scope": "docs"})[0]
    path.write_bytes(original)
    assert all(v > 0 for v in data.values())
    return dict(samples=data, files=full["files"], nodes=full["nodes"], edges=full["edges"],
                result=found["text"], issues=check["text"])


def compare(archive, scratch, old, new, old_probe, new_probe, pairs):
    guides = scratch / "guides"
    extract(archive, guides)
    builds = {"baseline": (old, old_probe), "candidate": (new, new_probe)}
    reference = None
    for pair in range(pairs):
        for label, (cli, probe) in (builds.items() if pair % 2 == 0 else reversed(builds.items())):
            parsing = subprocess.check_output(["dotnet", probe, guides], encoding="utf8")
            records = [json.loads(line) for line in parsing.splitlines()]
            root = scratch / f"{label}-{pair}"
            time_result = workspace(root / "wall", cli, guides, None)
            size_result = workspace(root / "allocated", cli, guides, probe)
            for row in (time_result, size_result):
                result = re.sub(r"\[#\d+\]", "[#sid]", row["result"]).splitlines()
                output = row["files"], row["nodes"], row["edges"], result, row["issues"].splitlines()
                reference = reference or output
                assert output == reference, (label, pair, output)
            count = prepare_count(root / "wall", cli) if pair == 0 and label == "candidate" else None
            print(json.dumps(dict(pair=pair, label=label, parsing=records, time=time_result,
                                  allocated=size_result, prepareCalls=count), ensure_ascii=False), flush=True)


if __name__ == "__main__":
    compare(*(Path(p).resolve() for p in sys.argv[1:7]), int(sys.argv[7]))
