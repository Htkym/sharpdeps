from pathlib import Path
import json
import shutil
import subprocess
import sys

from verify import launch, sync


def verify(root, cli):
    shutil.copytree(Path(__file__).with_name("fullstack"), root,
                    ignore=shutil.ignore_patterns("obj", "bin", ".sharpdeps"))
    subprocess.run(["dotnet", "restore", "Smoke.csproj", "-v:q"], cwd=root, check=True)
    before = sync(root, cli)

    def query(*args):
        return subprocess.check_output([*launch(cli), *args, "--root", root], encoding="utf8")

    path = query("relations", "Smoke.Page.Open", "--to", "Smoke.Display")
    print(path)
    for hop in ("calls Smoke.DashboardApi.Get", "calls_endpoint GET /api/displays/{id:int}",
                "maps_route Smoke.Startup.Configure", "member_access Smoke.Store.Displays",
                "contains Smoke.Store", "persists_entity Smoke.Display"):
        assert hop in path, path
    assert "at Page.razor:16" in path, path
    impact = json.loads(query("relations", "--impact", "Smoke.Display"))
    assert set(impact["affectedEndpoints"]) == {"GET /api/displays/{id:int}", "GET /start"}, impact
    summary = query("inspect", "Smoke.IDashboard", "Smoke.Settings", "Smoke.Asset", "Smoke.Display",
                    "Smoke.Listener.Start", "Smoke.Page.Open", "Smoke.Page", "Smoke.DashboardApi.Get")
    for edge in ("registers_scoped Smoke.DashboardController", "impl_bridge", "binds_options Smoke.Consumer",
                 "binds_options Smoke.Startup.AddScreens", "binds_options Smoke.Validator", "persists_entity Smoke.Mapping",
                 "calls_endpoint Smoke.Updates.Save", "calls_endpoint Smoke.INotifications.Changed",
                 "serializes_polymorphic Smoke.Display", "renders_component Smoke.Dialog", "renders_component Smoke.Details",
                 "calls_endpoint GET /details/{Id:int}", "Page.razor:9 (x2)", "Page.razor:18",
                 "calls_js wwwroot/modules/player.js.play", "calls_js wwwroot/global.js.dashboard.refresh"):
        assert edge in summary, (edge, summary)
    assert "registers_scoped Smoke.Repository<T>" in query("inspect", "Smoke.IRepository<T>")
    assert "implements Smoke.Display" not in query("relations", "Smoke.Mapping", "--edge-kind", "implements")
    mapping = query("relations", "Smoke.Mapping", "--edge-kind", "signature")
    assert any("signature Smoke.Display" in line and "at Model.cs:18" in line for line in mapping.splitlines()), mapping
    print("Verified UI, DI, options, HTTP, SignalR, JS, DTOs, EF and impact")
    module = root / "wwwroot/modules/player.js"
    original = module.read_bytes()
    try:
        module.write_bytes(original.replace(b"play()", b"pause()"))
        after = sync(root, cli)
        assert after["epoch"] > before["epoch"]
        assert "player.js.play" not in query("relations", "Smoke.Page.Open", "--edge-kind", "calls_js")
        print("Removed stale JavaScript edge")
    finally:
        module.write_bytes(original)
        final = sync(root, cli)
    assert final["files"] == before["files"] and final["edges"] == before["edges"]
    assert "player.js.play" in query("relations", "Smoke.Page.Open", "--edge-kind", "calls_js")


if __name__ == "__main__":
    verify(*(Path(arg).resolve() for arg in sys.argv[1:]))
