import ctypes
import json
from pathlib import Path
import sys
import time

import edited_impact
import host_pairs
import impact_pairs
import standalone


def counters():
    if sys.platform == "win32":
        ticks = [ctypes.c_ulonglong() for _ in range(3)]
        if not ctypes.windll.kernel32.GetSystemTimes(*(ctypes.byref(x) for x in ticks)):
            raise ctypes.WinError()
        return ticks[0].value, ticks[1].value + ticks[2].value
    with open("/proc/stat", encoding="ascii") as stats:
        values = [int(v) for v in stats.readline().split()[1:9]]
    return values[3], sum(values)


def wait_for_idle(log):
    started = time.monotonic()
    idle, total = counters()
    samples = []
    while len(samples) < 3 or max(samples[-3:]) > 25:
        time.sleep(1)
        current, elapsed = counters()
        if elapsed <= total:
            raise RuntimeError("System CPU counters did not advance.")
        samples.append(100 * (1 - (current - idle) / (elapsed - total)))
        idle, total = current, elapsed
    print(json.dumps(dict(start=time.time(), wait_s=round(time.monotonic() - started, 3),
                          busy_percent=[round(v, 3) for v in samples])), file=log, flush=True)


if __name__ == "__main__":
    operations = {"standalone": standalone.compare, "starts": host_pairs.starts, "edits": host_pairs.edits,
                  "impact": impact_pairs.compare, "edited": edited_impact.compare}
    operation = operations[sys.argv[1]]
    root, baseline, candidate, output = [Path(arg).resolve() for arg in sys.argv[2:]]
    with output.with_suffix(".idle.jsonl").open("x", encoding="utf8") as log:
        operation(root, baseline, candidate, output, before_pair=lambda: wait_for_idle(log))
