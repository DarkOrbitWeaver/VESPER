#!/usr/bin/env python3
"""Measure process launches, idle memory/CPU and queue scrolling on an X11 desktop."""

import argparse
import json
import os
from pathlib import Path
import re
import statistics
import subprocess
import tempfile
import time


def has_window(pid):
    windows = subprocess.check_output(["xprop", "-root", "_NET_CLIENT_LIST"], text=True)
    for window in re.findall(r"0x[0-9a-fA-F]+", windows):
        result = subprocess.run(["xprop", "-id", window, "_NET_WM_PID"], capture_output=True, text=True)
        if re.search(rf"= {pid}\s*$", result.stdout):
            return True
    return False


def wait_for_window(process):
    deadline = time.monotonic() + 20
    while time.monotonic() < deadline:
        if process.poll() is not None:
            raise RuntimeError(f"Desktop exited with status {process.returncode}")
        if has_window(process.pid):
            return
        time.sleep(0.005)
    raise TimeoutError("VESPER did not register a window with the X11 window manager")


def cpu_seconds(pid):
    fields = Path(f"/proc/{pid}/stat").read_text().rsplit(")", 1)[1].split()
    return (int(fields[11]) + int(fields[12])) / os.sysconf("SC_CLK_TCK")


def memory_mib(pid):
    status = Path(f"/proc/{pid}/smaps_rollup").read_text()
    fields = dict(re.findall(r"^(Rss|Pss|Private_Clean|Private_Dirty):\s+(\d+)", status, re.MULTILINE))
    return {
        "rss": int(fields["Rss"]) / 1024,
        "pss": int(fields["Pss"]) / 1024,
        "private": (int(fields["Private_Clean"]) + int(fields["Private_Dirty"])) / 1024,
    }


def stop(process):
    if process.poll() is None:
        process.terminate()
        try:
            process.wait(timeout=5)
        except subprocess.TimeoutExpired:
            process.kill()
            process.wait()


def main():
    arguments = argparse.ArgumentParser(description=__doc__)
    arguments.add_argument("executable", type=lambda path: Path(path).resolve())
    arguments.add_argument("--runs", type=int, default=10)
    arguments.add_argument("--idle-seconds", type=int, default=20)
    args = arguments.parse_args()
    if args.runs < 1 or args.idle_seconds < 1:
        arguments.error("runs and idle-seconds must be positive")

    starts = []
    with tempfile.TemporaryDirectory(prefix="vesper-benchmark-") as directory:
        for run in range(args.runs):
            env = {**os.environ, "VESPER_TEST_DATA_DIRECTORY": str(Path(directory) / str(run))}
            started = time.perf_counter()
            process = subprocess.Popen([args.executable], env=env, stdout=subprocess.DEVNULL)
            try:
                wait_for_window(process)
                starts.append(round((time.perf_counter() - started) * 1000, 2))
                if run == args.runs - 1:
                    time.sleep(3)
                    begin = time.monotonic()
                    before = cpu_seconds(process.pid)
                    samples = []
                    while time.monotonic() - begin < args.idle_seconds:
                        samples.append(memory_mib(process.pid))
                        time.sleep(1)
                    idle_cpu = (cpu_seconds(process.pid) - before) / (time.monotonic() - begin) * 100
                    idle_memory = {key: round(statistics.median([row[key] for row in samples]), 2) for key in samples[0]}
            finally:
                stop(process)
        result = subprocess.run([args.executable, "--ui-preview", "--rows", "2000", "--benchmark-scroll"],
                                check=True, capture_output=True, text=True, timeout=45)
    print(json.dumps({
        "executable": str(args.executable),
        "start_ms": starts,
        "start_median_ms": statistics.median(starts),
        "idle_cpu_percent_one_core": round(idle_cpu, 3),
        "idle_memory_mib": idle_memory,
        "scroll": json.loads(result.stdout),
    }, indent=2))


if __name__ == "__main__":
    main()
