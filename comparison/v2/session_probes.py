from contextlib import closing
import io
import json
from pathlib import Path
import signal
import sqlite3
import subprocess
import sys
import time

from idle_pairs import wait_for_idle
from queries import check_hops, client, resident_bytes
from standalone import stored
from verify import check_call, launch
from watch import observed_save


def verify_owner(database, process):
    owner = json.loads(Path(str(database) + ".owner.json").read_text(encoding="utf-8-sig"))
    assert owner["processId"] == process.pid and Path(owner["indexPath"]) == database


def memory(root, cli):
    hosts = []
    sample = {}
    database = root / ".sharpdeps/index.sqlite"
    with client(root, cli, "--index", database, startup=sample, opened=hosts.append) as (call, size):
        process = hosts[0]
        verify_owner(database, process)
        sample["owner_at_discovery"] = True
        sample["size"] = size
        sample["ms"] = []
        for _ in range(4):
            result, ms = call("relations", {"mode": "impact", "symbol": "Area25.Device25.Normalize"})
            check_hops(json.loads(result))
            sample["ms"].append(ms)
        sample["initial"] = resident_bytes(process)
        if sys.platform == "linux":
            proc = Path("/proc") / str(process.pid)
            counters = dict(line.split(": ") for line in (proc / "io").read_text().splitlines())
            sample["read_bytes_after_four_queries"] = int(counters["read_bytes"])
            sample["major_faults_after_four_queries"] = int((proc / "stat").read_text().rsplit(")", 1)[1].split()[9])
        time.sleep(1.5)
        sample["tier1"] = resident_bytes(process)
    return sample


def dedicated(root, cli):
    guide, source = root / "Guide0.md", root / "Area25/Device25.cs"
    doc, code = guide.read_bytes(), source.read_bytes()
    assert doc.count(b"`Device22`") == 1 and b"value + 100" in code
    epoch = stored(root, doc, "Device22")[0]
    database = root / ".sharpdeps/index.sqlite"
    command = [*launch(cli), "watch", "--root", root, "--trusted", "--json"]
    group = ({"creationflags": subprocess.CREATE_NEW_PROCESS_GROUP} if sys.platform == "win32"
             else {"start_new_session": True})
    sample = {"command": "watch --trusted", "initial": epoch}

    def confirm():
        data = json.loads(subprocess.check_output([*launch(cli), "sync", "--root", root, "--trusted", "--quiet", "--json"],
                                                 cwd=root, timeout=65))
        assert data["syncMode"] == "noop" and data["epoch"] == epoch

    with subprocess.Popen(command, stdin=subprocess.DEVNULL, stdout=subprocess.PIPE, stderr=subprocess.PIPE,
                          cwd=root, encoding="utf8", **group) as process:
        try:
            banner = process.stderr.readline()
            assert "watching workspace changes" in banner, banner
            verify_owner(database, process)
            confirm()
            with closing(sqlite3.connect(database.as_uri() + "?mode=ro", uri=True)) as db:
                for key, path, original, change in (
                    ("doc", guide, doc, doc.replace(b"Device22", b"Device44")),
                    ("code", source, code, code.replace(b"value + 100", b"Limit(value) - 31")),
                ):
                    relative = path.relative_to(root).as_posix()
                    assert path.read_bytes() == original
                    try:
                        sample[key] = observed_save(db, root, relative, change, epoch)
                        epoch += 1
                        if key == "code":
                            check_call(db, "Limit")
                        assert path.read_bytes() == change
                        sample[key + "_reset"] = observed_save(db, root, relative, original, epoch)
                        epoch += 1
                    finally:
                        if path.read_bytes() == change:
                            path.write_bytes(original)
                    assert path.read_bytes() == original
                check_call(db, None)
            confirm()
            assert process.poll() is None
        finally:
            if process.poll() is None:
                try:
                    process.send_signal(signal.CTRL_BREAK_EVENT if sys.platform == "win32" else signal.SIGINT)
                    process.wait(timeout=20)
                except (OSError, subprocess.TimeoutExpired):
                    process.kill()
                    process.wait()
                    raise
        assert process.returncode == 0, process.stderr.read()
        assert json.load(process.stdout)["result"]["coordinatorState"] == "stopped"
    assert epoch == sample["initial"] + 4
    return dict(sample, final=epoch, shutdown="stopped")


if __name__ == "__main__":
    if len(sys.argv) != 4 or sys.argv[1] not in ("memory", "watch"):
        raise SystemExit("session_probes.py memory|watch GENERATED_PLAIN_ROOT CLI")
    location, executable = (Path(arg).resolve() for arg in sys.argv[2:])
    previous = None
    for trial in range(3 if sys.argv[1] == "memory" else 8):
        if sys.argv[1] == "memory":
            measurement = memory(location, executable)
        else:
            log = io.StringIO()
            wait_for_idle(log)
            ready = json.loads(log.getvalue())
            measurement = dedicated(location, executable)
            assert previous is None or previous == measurement["initial"]
            previous = measurement["final"]
            measurement.update(before_s=ready["wait_s"], busy_percent=ready["busy_percent"][-3:])
        print(json.dumps(dict(measurement, trial=trial)), flush=True)
