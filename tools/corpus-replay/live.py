#!/usr/bin/env python3
"""Layer 3: run the chosen cases in bash and in ps-bash, side by side, in throwaway containers.

A container has no network, no home folder, no capabilities, a read-only file system with the repository copy in it, a small
/tmp in memory, and limits on time, memory and processes. The recorded output is never compared: both results are live.
"""
import argparse
import collections
import json
import os
import re
import shutil
import subprocess
import sys
import tempfile
import threading


def build(image, bin_folder, repo):
    """The image holds only this tool's runner, the ps-bash build and a clean clone of the repository."""
    here = os.path.dirname(os.path.abspath(__file__))
    with tempfile.TemporaryDirectory(dir=os.path.dirname(os.path.abspath(bin_folder))) as context:
        for name in ("Dockerfile", "inside.py"):
            shutil.copy(os.path.join(here, name), context)
        shutil.copytree(bin_folder, os.path.join(context, "bin"))
        shutil.copytree(repo, os.path.join(context, "repo"), symlinks=True)
        subprocess.run(["docker", "build", "-q", "-t", image, context], check=True, stdout=subprocess.DEVNULL)


def cause(result):
    """A short name for the kind of fault: which results differ, in which program, with which message."""
    if "bash" not in result:
        return result["verdict"]
    error = (result.get("got") or ["", "", 0])[1].strip().split("\n")[-1]
    error = re.sub(r"'[^']*'|\"[^\"]*\"|/\S+|\d+", "…", error)[:100]
    first = next((w for w in re.findall(r"[a-z][\w-]*", result["cmd"]) if w not in ("cd", "echo", "repo", "src", "for", "f")), "?")
    return f"{result['verdict']} | {first} | {error}"


def main():
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    ap.add_argument("cases", help="cases.jsonl of the pick layer")
    ap.add_argument("out", help="folder for live.jsonl and live.txt")
    ap.add_argument("--bin", required=True, help="folder with a self-contained ps-bash and ps-bash-host")
    ap.add_argument("--repo", required=True, help="the repository copy the cases were chosen for")
    ap.add_argument("--jobs", type=int, default=max(1, int(os.environ.get("FLEET_RUN_CORES", "4")) // 2))
    ap.add_argument("--stop-after", type=int, default=500, help="end when this many cases in a row bring no new kind of fault")
    args = ap.parse_args()
    os.umask(0o077)
    image = f"ps-bash-corpus-replay:{os.getpid()}"
    build(image, args.bin, args.repo)
    with open(args.cases, encoding="utf-8") as f:
        cases = f.read().splitlines()
    todo, lock, results = iter(enumerate(cases)), threading.Lock(), {}
    kinds, quiet, stop, broken = set(), [0], threading.Event(), []

    def take(count):
        with lock:
            return [] if stop.is_set() else [c for _, c in zip(range(count), todo)]

    def work():
        while batch := take(50):
            command = ["docker", "run", "--rm", "-i", "--network", "none", "--read-only", "--cap-drop", "ALL",
                       "--security-opt", "no-new-privileges", "--memory", "2g", "--memory-swap", "2g", "--cpus", "2",
                       "--pids-limit", "300", "--tmpfs", "/tmp:rw,size=512m,mode=1777", image]
            sent = "".join(c + "\n" for _, c in batch)
            try:
                p = subprocess.run(command, input=sent, capture_output=True, text=True, timeout=50 * 60, check=False)
                got = [json.loads(line) for line in p.stdout.splitlines()]
                if len(got) < len(batch):
                    print(f"container ended after {len(got)} of {len(batch)} cases, exit {p.returncode}: {p.stderr[-600:]}", file=sys.stderr)
                    if not got and not results:
                        broken.append("the first container ran no case")
                        stop.set()
                        return
            except subprocess.TimeoutExpired:
                got = []
            with lock:
                for (index, _), result in zip(batch, got):
                    results[index] = result
                    result["cause"] = cause(result)
                    known = result["verdict"] in ("same", "bash too slow", "bash differs from itself", "too much output")
                    quiet[0] = quiet[0] + 1 if known or result["cause"] in kinds else 0
                    kinds.add(result["cause"])
                for index, case in batch[len(got):]:
                    results[index] = {"id": json.loads(case)["id"], "model": json.loads(case)["model"], "cmd": "", "verdict": "container ended", "cause": "container ended"}
                if args.stop_after and quiet[0] >= args.stop_after:
                    stop.set()

    try:
        threads = [threading.Thread(target=work) for _ in range(args.jobs)]
        for t in threads:
            t.start()
        for t in threads:
            t.join()
    finally:
        subprocess.run(["docker", "image", "rm", "-f", image], stdout=subprocess.DEVNULL, check=False)

    if broken:
        sys.exit(f"live.py: {broken[0]}; nothing was compared")
    done = [results[i] for i in sorted(results)]
    with open(os.path.join(args.out, "live.jsonl"), "w", encoding="utf-8") as f:
        f.writelines(json.dumps(r) + "\n" for r in done)
    with open(os.path.join(args.out, "live.txt"), "w", encoding="utf-8") as f:
        f.write(f"cases run: {len(done)} of {len(cases)}; ended early: {stop.is_set()}\n")
        for model in sorted({r["model"] for r in done}, reverse=True):
            mine = [r for r in done if r["model"] == model]
            f.write(f"## {model}: {len(mine)}\n")
            for verdict, count in collections.Counter(r["verdict"] for r in mine).most_common():
                f.write(f"{count:7}  {100 * count / len(mine):5.1f}%  {verdict}\n")
        f.write(f"both print nothing on stdout: {sum(1 for r in done if r.get('empty') and r['verdict'] == 'same')}\n## causes\n")
        for name, count in collections.Counter(r["cause"] for r in done if r["verdict"] != "same").most_common():
            f.write(f"{count:6}  {name}  ({next(r['id'] for r in done if r['cause'] == name)})\n")


if __name__ == "__main__":
    sys.exit(main())
