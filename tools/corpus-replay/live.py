#!/usr/bin/env python3
"""Layer 3: run the chosen cases in bash and in ps-bash, side by side, in throwaway containers.

A container has no network, no home folder, no capabilities, a read-only file system, a read-only copy of the repository, a small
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


def build(image, bin_folder):
    """The image holds only this tool's runner and the ps-bash build."""
    here = os.path.dirname(os.path.abspath(__file__))
    with tempfile.TemporaryDirectory(dir=os.path.dirname(os.path.abspath(bin_folder))) as context:
        for name in ("Dockerfile", "inside.py"):
            shutil.copy(os.path.join(here, name), context)
        shutil.copytree(bin_folder, os.path.join(context, "bin"))
        subprocess.run(["docker", "build", "-q", "-t", image, context], check=True, stdout=subprocess.DEVNULL)


def sorted_copy(source, target):
    """Copy a tree so that listing a folder gives its names in byte order.

    grep -r and find print names as the file system lists them, ps-bash sorts; both are right, and with `| head` the results
    share no line. A memory file system lists the newest name first, so names are made in reverse.
    """
    os.makedirs(target, exist_ok=True)
    names = sorted(os.listdir(source), key=os.fsencode, reverse=True)
    folders = [n for n in names if os.path.isdir(os.path.join(source, n)) and not os.path.islink(os.path.join(source, n))]
    for name in names:  # every name of this folder, before anything is put below them
        if name in folders:
            os.mkdir(os.path.join(target, name))
        else:
            shutil.copy2(os.path.join(source, name), os.path.join(target, name), follow_symlinks=False)
    for name in folders:
        sorted_copy(os.path.join(source, name), os.path.join(target, name))
    shutil.copystat(source, target)


# Programs a difference can be put down to, for naming its cause.
TOOLS = set("""awk basename cat cmp column comm cut diff dirname du expand file find fmt fold git grep head jq join ls md5sum nl od
paste printf read readlink realpath rev rg sed seq sha256sum sort stat strings tac tail tr tree uniq wc xargs xxd""".split())


DOCUMENTED = "same but for a documented difference"


def without_documented(text):
    """What docs/specs/intentional-differences.md lists: a line's CR, a mark at the start of a file, the name of <( )."""
    text = text.replace("\r\n", "\n").replace("\ufeff", "")
    return re.sub(r"/dev/fd/\d+|\S*/proc-sub/psub-[\w-]+", "/dev/fd/N", text)


def shape(line):
    """A line without what it is about: names, paths, numbers and quoted text."""
    return re.sub(r"'[^']*'|\"[^\"]*\"|\S*/\S*|\S*\.\w+|\d+", "…", line)[:90]


def cause(result):
    """A short name for the kind of fault: which results differ, and how."""
    if "bash" not in result or result["verdict"] == DOCUMENTED:
        return result["verdict"]
    if result["got"] is None:
        return "ps-bash hangs"
    says = [line for line in result["got"][1].split("\n") if "not supported by ps-bash" in line]
    if says:
        return "unsupported | " + re.sub(r"=\S+?'", "=…'", says[0])[:90]
    ways = []
    for name, index in (("stdout", 0), ("stderr", 1)):
        a, b = (result[side][index].split("\n") for side in ("bash", "got"))
        if a == b:
            continue
        if sorted(a) == sorted(b):
            ways.append(f"{name}: other order")
        elif index == 1:
            ways.append("stderr: " + next((f"{shape(x)} -> {shape(y)}" for x, y in zip(a, b) if x != y), "more or fewer lines"))
        else:
            missing, extra = collections.Counter(a) - collections.Counter(b), collections.Counter(b) - collections.Counter(a)
            way = "lines missing" if not extra else "lines too many" if not missing else "other text"
            ways.append(f"stdout: {way}")
    if result["bash"][2] != result["got"][2]:
        ways.append(f"exit {result['bash'][2]} -> {result['got'][2]}")
    # The last program that can have made the text, for a difference on stdout: the text itself says little.
    names = [n for n in re.findall(r"[a-z][\w-]*", result["cmd"]) if n in TOOLS] if ways and ways[0].startswith("stdout: ") else []
    return (" + ".join(ways) or "bytes that are not text") + (" | " + names[-1] if names else "")


def complete(output):
    """The results up to the first line that is not one: a container that is killed can end in the middle of a line."""
    got = []
    for line in output.splitlines():
        try:
            got.append(json.loads(line))
        except ValueError:
            break
    return got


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
    with open(args.cases, encoding="utf-8") as f:
        cases = f.read().splitlines()
    shelf = tempfile.mkdtemp(prefix="ps-bash-corpus-", dir="/dev/shm")
    todo, lock, results = iter(enumerate(cases)), threading.Lock(), {}
    kinds, quiet, stop, ran, idle = set(), [0], threading.Event(), [0], [0]

    def take(count):
        with lock:
            return [] if stop.is_set() else [c for _, c in zip(range(count), todo)]

    def work():
        while batch := take(50):
            name = f"ps-bash-corpus-{os.getpid()}-{batch[0][0]}"
            command = ["docker", "run", "--name", name, "--rm", "-i", "--network", "none", "--read-only", "--cap-drop", "ALL",
                       "--security-opt", "no-new-privileges", "--memory", "2g", "--memory-swap", "2g", "--cpus", "2",
                       "--pids-limit", "300", "-v", f"{shelf}/repo:/repo:ro", "--tmpfs", "/tmp:rw,size=512m,mode=1777", image]
            sent = "".join(c + "\n" for _, c in batch)
            try:
                p = subprocess.run(command, input=sent, capture_output=True, text=True, timeout=50 * 60, check=False)
                got = complete(p.stdout)
                if len(got) < len(batch):
                    print(f"container ended after {len(got)} of {len(batch)} cases, exit {p.returncode}: {p.stderr[-600:]}", file=sys.stderr)
            except subprocess.TimeoutExpired:  # ends the client only
                subprocess.run(["docker", "rm", "-f", name], stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL, check=False)
                got = []
            with lock:
                ran[0] += len(got)
                idle[0] = 0 if got else idle[0] + 1
                if not ran[0] and idle[0] >= args.jobs:  # none works: do not go through every case
                    stop.set()
                for (index, _), result in zip(batch, got):
                    results[index] = result
                    if result.get("got") and result["bash"] != result["got"] and [without_documented(t) for t in result["bash"][:2]] == [without_documented(t) for t in result["got"][:2]] \
                            and result["bash"][2] == result["got"][2]:
                        result["verdict"] = DOCUMENTED
                    result["cause"] = cause(result)
                    known = result["verdict"] in ("same", DOCUMENTED, "bash too slow", "bash differs from itself", "too much output")
                    quiet[0] = quiet[0] + 1 if known or result["cause"] in kinds else 0
                    kinds.add(result["cause"])
                for index, case in batch[len(got):]:
                    results[index] = {"id": json.loads(case)["id"], "model": json.loads(case)["model"], "cmd": "", "verdict": "container ended", "cause": "container ended"}
                if args.stop_after and quiet[0] >= args.stop_after:
                    stop.set()

    try:
        build(image, args.bin)
        os.chmod(shelf, 0o755)
        os.umask(0o022)
        sorted_copy(args.repo, os.path.join(shelf, "repo"))
        os.umask(0o077)
        threads = [threading.Thread(target=work) for _ in range(args.jobs)]
        for t in threads:
            t.start()
        for t in threads:
            t.join()
    finally:
        shutil.rmtree(shelf)
        subprocess.run(["docker", "image", "rm", "-f", image], stdout=subprocess.DEVNULL, check=False)

    if cases and not ran[0]:
        sys.exit("live.py: no container ran a case; nothing was compared")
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
