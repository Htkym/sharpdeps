from hashlib import sha256
from pathlib import Path
import json
import shutil
import sqlite3
import subprocess
import sys
import time
from contextlib import closing


def launch(cli):
    return ["dotnet", cli] if cli.suffix == ".dll" else [cli]


def reference(cli):
    if cli.suffix == ".dll":
        return cli.with_name("SharpDeps.Analysis.Contracts.dll")
    assemblies = list(cli.parent.glob(".store/sharpdeps/*/sharpdeps/*/tools/*/any/SharpDeps.Analysis.Contracts.dll"))
    assert len(assemblies) == 1, "Use an isolated --tool-path install"
    return assemblies[0]


def corpus(root,reference,files=1954):
    root.mkdir(parents=True)
    (root/"NuGet.Config").write_text("<configuration><packageSources><clear /></packageSources></configuration>")
    (root/"Directory.Build.props").write_text("""<Project><PropertyGroup>
    <TargetFramework>net11.0</TargetFramework><EnableNETAnalyzers>false</EnableNETAnalyzers>
    <GenerateAssemblyInfo>false</GenerateAssemblyInfo><GenerateTargetFrameworkAttribute>false</GenerateTargetFrameworkAttribute>
    </PropertyGroup></Project>""")
    (root/"Services.slnx").write_text("<Solution>"+''.join(f'<Project Path="Area{i}/Area{i}.csproj"/>' for i in range(26))+"</Solution>")
    (root/".gitignore").write_text("bin/\nobj/\n.sharpdeps/\n")
    for i in range(26):
        p=root/f'Area{i}'
        p.mkdir()
        refs='<ProjectReference Include="../Area0/Area0.csproj"/>' if i else ''
        if i==1:
            shutil.copy(reference,p/"SharpDeps.Analysis.Contracts.dll")
            refs+='<Reference Include="SharpDeps.Analysis.Contracts"><HintPath>SharpDeps.Analysis.Contracts.dll</HintPath></Reference>'
        sdk="Microsoft.NET.Sdk"
        if i==25:
            sdk+=".Razor"
            refs+='<FrameworkReference Include="Microsoft.AspNetCore.App"/>'
            (p/'Dashboard.razor').write_text('@page "/dashboard"\n<h1>@Area25.Device25.Run(42)</h1>\n')
        (p/f'Area{i}.csproj').write_text(f'<Project Sdk="{sdk}"><ItemGroup>{refs}</ItemGroup></Project>')
    for j in range(files):
        i=j%26
        methods=''.join(f'    public static int Compute{k}(int value) => Normalize(value) + Scale(value) + Limit(value) + {k};\n' for k in range(13))
        (root/f'Area{i}/Device{j}.cs').write_text(f"""namespace Area{i};
public static class Device{j}
{{
    public static int Run(int value) => Compute0(value) + Compute1(value) + Compute2(value);
    private static int Normalize(int value) => value + 100;
    private static int Scale(int value) => value * 3;
    private static int Limit(int value) => value % 60;
{methods}}}
""")
        if j == 51:
            with (root / "Area25/Device51.cs").open("a") as other:
                other.write("""
internal sealed class FactAttribute : System.Attribute { }
public sealed class DashboardTests
{
    [Fact]
    public void DisplaysNormalizedValue()
    {
        if (Device25.Run(42) != 933) throw new System.InvalidOperationException();
    }
}
""")
    for i in range(45):
        (root/f'Guide{i}.md').write_text(f'# 機器管理 {i}\n\n' + ''.join(f'## 取り込み設定 {j}\n\n`Device{i+j}` の取り込み結果を表示する。\n\n' for j in range(30)),encoding="utf8")
    subprocess.run(["dotnet","restore","Services.slnx","-v:q"],cwd=root,check=True)

def sync(root, cli, *args):
    start = time.perf_counter()
    process = subprocess.run([*launch(cli), "sync", "--trusted", "--root", root, "--json", "--quiet", *args],
                             stdout=subprocess.PIPE, check=True)
    elapsed = 1000 * (time.perf_counter() - start)
    result = json.loads(process.stdout)
    print(json.dumps({"ms": round(elapsed, 2), **result}), flush=True)
    return result


def inputs(root):
    with closing(sqlite3.connect((root / ".sharpdeps/index.sqlite").as_uri() + "?mode=ro", uri=True)) as db:
        assert db.execute("PRAGMA user_version").fetchone() == (6,)
        assert db.execute("SELECT count(*) FROM projects").fetchone() == (26,)
        paths = {row[0] for row in db.execute("SELECT path FROM files")}
        assert len(paths) == 2029 and not any(path.endswith(".dll") for path in paths)
        blob = db.execute("SELECT pe_references FROM projects WHERE name='Area1'").fetchone()[0]
        decode = "process.stdout.write(require('node:zlib').brotliDecompressSync(require('node:fs').readFileSync(0)))"
        references = json.loads(subprocess.check_output(["node", "-e", decode], input=blob))
        path = "Area1/SharpDeps.Analysis.Contracts.dll"
        entry, = (row for row in references if row["Path"] == path)
        content = (root / path).read_bytes()
        assert entry["ByteLength"] == len(content) and entry["ContentHash"] == sha256(content).hexdigest()
        return paths


def check_call(db, target):
    rows = db.execute("""
        SELECT d.name FROM edges e
        JOIN symbols s ON e.src_sid=s.sid JOIN symbols d ON e.dst_sid=d.sid
        WHERE s.full_name='Area25.Device25.Normalize' AND e.kind_id=4
    """).fetchall()
    assert rows == ([(target,)] if target else []), (rows, target)


def verify(root, cli):
    corpus(root, reference(cli))
    before = sync(root, cli)
    assert before["syncMode"] == "tier2-full" and before["files"] == 2029
    assert before["nodes"] >= 30997 and before["edges"] >= 91647
    paths = inputs(root)
    source = root / "Area25/Device25.cs"
    metrics = root / ".sharpdeps/metrics"
    text = source.read_text()
    base_edges = before["edges"]
    revisions = ("value + 101", "value + 102", "Limit(value) - 31", "Scale(value) - 32", "value + 100")
    for body in revisions:
        source.write_text(text.replace("value + 100", body))
        after = sync(root, cli, "--metrics-directory", metrics)
        assert after["syncMode"] == "tier1a-local" and after["epoch"] == before["epoch"] + 1
        assert after["snapshotId"] != before["snapshotId"] and after["files"] == len(paths)
        target = body.partition("(")[0] if "(" in body else None
        assert after["edges"] == base_edges + int(target is not None)
        with closing(sqlite3.connect((root / ".sharpdeps/index.sqlite").as_uri() + "?mode=ro", uri=True)) as db:
            check_call(db, target)
        assert inputs(root) == paths
        before = after
    logs = list(metrics.glob("*.jsonl"))
    assert len(logs) == len(revisions)
    for log in logs:
        phases = {json.loads(line)["payload"].get("phase") for line in log.read_text(encoding="utf-8-sig").splitlines()}
        assert "writer.commit" in phases and phases.isdisjoint({"graph.project", "projection.adjacency"})


if __name__ == "__main__":
    verify(Path(sys.argv[1]).resolve(), Path(sys.argv[2]).resolve())
