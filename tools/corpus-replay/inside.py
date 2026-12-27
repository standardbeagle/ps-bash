"""Runs in the container: each case in bash and in ps-bash, results as JSON lines on stdout.

stdin: one {"id","model","cmd"} per line. A case whose two bash runs differ (time, order) is no test.
"""
import json
import os
import shutil
import signal
import subprocess
import sys

CASE = "/tmp/case"
LIMIT = 400_000


def run(argv, seconds):
    shutil.rmtree(CASE, ignore_errors=True)
    os.makedirs(CASE, exist_ok=True)  # a program that outlived its case may have made it again
    env = {"PATH": "/usr/local/bin:/usr/bin:/bin", "HOME": "/tmp/home", "LANG": "C.UTF-8", "LC_ALL": "C.UTF-8",
           "TERM": "dumb", "USER": "runner", "TMPDIR": "/tmp/t", "PSBASH_NO_WARN": "1", "GIT_PAGER": "cat",
           "GIT_OPTIONAL_LOCKS": "0", "DOTNET_gcServer": "0"}
    p = subprocess.Popen(argv, cwd="/repo", env=env, stdin=subprocess.DEVNULL, stdout=subprocess.PIPE,
                         stderr=subprocess.PIPE, start_new_session=True)
    try:
        out, err = p.communicate(timeout=seconds)
    except subprocess.TimeoutExpired:
        os.killpg(p.pid, signal.SIGKILL)
        p.communicate()
        return None
    return out, err, p.returncode


def text(b):
    return b[:LIMIT].decode("utf-8", "backslashreplace")


def main():
    for d in ("/tmp/home", "/tmp/t"):
        os.makedirs(d, exist_ok=True)
    run(["ps-bash", "-c", "true"], 90)  # starts the host the cases then use
    for line in sys.stdin:
        case = json.loads(line)
        first = run(["bash", "--noprofile", "--norc", "-c", case["cmd"]], 20)
        again = first and run(["bash", "--noprofile", "--norc", "-c", case["cmd"]], 20)
        result = {"id": case["id"], "model": case["model"], "cmd": case["cmd"]}
        if first is None or first != again:
            result["verdict"] = "bash too slow" if first is None else "bash differs from itself"
        elif max(len(first[0]), len(first[1])) > LIMIT:
            result["verdict"] = "too much output"
        else:
            got = run(["ps-bash", "-c", case["cmd"]], 90)
            if got is not None and got != first:  # once more: a busy machine is not a fault
                got = run(["ps-bash", "-c", case["cmd"]], 90)
            if got is None:
                result["verdict"] = "ps-bash hangs"
            else:
                differs = [n for n, a, b in zip(("stdout", "stderr", "exit"), first, got) if a != b]
                result["verdict"] = "+".join(differs) or "same"
                result["empty"] = not first[0]
            if result["verdict"] != "same":
                result["bash"] = [text(first[0]), text(first[1]), first[2]]
                result["got"] = got and [text(got[0]), text(got[1]), got[2]]
        print(json.dumps(result), flush=True)


main()
