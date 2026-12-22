#!/usr/bin/env python3
"""Record what real bash 5.2 does for named corpus cases (docs/specs/spec-suite.md section 5).

  record-bash.py CASES.tsv [--write]     CASES.tsv: file<TAB>case name, one per line, file relative to spec/

For a Linux box; SpecRecorder does the same through WSL on Windows. Each case runs in a new private directory, with a
PATH that holds only the tools below, no inherited environment and no descriptors above 2. Prints old and new answer as
one JSON object per case; --write puts the new one into the file. The bash version must be 5.2, the corpus's.
"""
import json, os, re, shutil, signal, subprocess, sys, tempfile

TOOLS = "bash sh cat chmod cut date echo egrep env fgrep grep head ls mkdir od printf ps rmdir sed seq sleep sort tail tee touch tr true false uname wc".split()
# Only on the PATH of a case whose script names them.
ON_REQUEST = "base64 find mktemp rm".split()
SPEC = os.path.join(os.path.dirname(os.path.abspath(__file__)), "..", "..", "spec")

def read(path):
    with open(path, encoding="utf-8", errors="surrogateescape", newline="") as f:
        return f.read()

def find(lines, name):
    start = [i for i, l in enumerate(lines) if l == "#### " + name]
    if len(start) != 1:
        raise SystemExit(f"{len(start)} cases named {name!r}")
    s = start[0]
    end = next((i for i in range(s + 1, len(lines)) if lines[i].startswith("#### ")), len(lines))
    body = next((i for i in range(s + 1, end) if lines[i].startswith("## ")), end)
    return s, body, end

def expectation(lines):
    """(stdout, status, indexes of the lines that say so) of a canonical case's primary answer."""
    out = status = None; used = []; i = 0
    while i < len(lines):
        l = lines[i]
        if l == "## STDOUT:":
            j = lines.index("## END", i); out = "".join(x + "\n" for x in lines[i + 1:j]); used += range(i, j + 1); i = j
        elif l.startswith("## stdout-json: "): out = json.loads(l[16:]); used.append(i)
        elif l.startswith("## stdout:"): out = (l[10:].lstrip(" ") + "\n") if l[10:].strip() else ""; used.append(i)
        elif l.startswith("## status: "): status = int(l[11:]); used.append(i)
        i += 1
    return out, status, used

def written(out, status):
    if out == "": r = ["## stdout:"]
    elif not out.endswith("\n"): r = ["## stdout-json: " + json.dumps(out, ensure_ascii=False)]
    elif out.count("\n") == 1 and len(out) > 1 and out[0] != " ": r = ["## stdout: " + out[:-1]]
    else: r = ["## STDOUT:", *out[:-1].split("\n"), "## END"]
    return r + [f"## status: {status}"]

def default_signals():
    # A job runner may start us with SIGINT and SIGQUIT ignored; bash would inherit that, and `trap` would print it.
    for n in signal.valid_signals() - {signal.SIGKILL, signal.SIGSTOP}:
        try: signal.signal(n, signal.SIG_DFL)
        except OSError: pass

def run(script, top):
    d = tempfile.mkdtemp(dir=top); case = os.path.join(d, "case"); os.mkdir(case)
    tools = os.path.join(d, "bin"); os.mkdir(tools)
    for t in TOOLS + [t for t in ON_REQUEST if re.search(rf"\b{t}\b", script)]:
        if shutil.which(t): os.symlink(shutil.which(t), os.path.join(tools, t))
    if "_tmp" in script: os.mkdir(os.path.join(case, "_tmp"))
    f = os.path.join(d, "case.sh")
    with open(f, "w", encoding="utf-8", errors="surrogateescape", newline="") as h:
        h.write(("SH=bash; " if "$SH" in script or "${SH}" in script else "") + script)
    env = {"PATH": tools, "HOME": d, "TMPDIR": d, "LANG": "C.UTF-8", "TERM": "dumb", "OLDPWD": case}
    p = subprocess.Popen(["bash", f], cwd=case, env=env, stdin=subprocess.DEVNULL, stdout=subprocess.PIPE,
                         stderr=subprocess.PIPE, start_new_session=True, preexec_fn=default_signals, executable=os.path.join(tools, "bash"))
    try:
        out, err = p.communicate(timeout=60)
    except subprocess.TimeoutExpired:
        os.killpg(p.pid, signal.SIGKILL); raise SystemExit("bash itself did not finish")
    return out.decode("utf-8", "surrogateescape"), p.returncode, err.decode("utf-8", "replace")

def main():
    version = subprocess.run(["bash", "-c", "echo $BASH_VERSION"], capture_output=True, text=True).stdout.strip()
    if not version.startswith("5.2."): raise SystemExit(f"bash {version}: the corpus is recorded with 5.2")
    write = "--write" in sys.argv
    top = tempfile.mkdtemp(prefix="spec-record.")
    try:
        for row in read(sys.argv[1]).splitlines():
            file, name = row.split("\t"); path = os.path.join(SPEC, file); lines = read(path).split("\n")
            s, body, end = find(lines, name)
            old_out, old_status, used = expectation(lines[body:end])
            script = "\n".join(lines[s + 1:body]).rstrip("\n") + "\n"
            out, status, err = run(script, top)
            same = run(script, top)[:2] == (out, status)
            print(json.dumps(dict(file=file, case=name, bash=version, old=dict(stdout=old_out, status=old_status),
                                  new=dict(stdout=out, status=status), stderr=err[:400], repeatable=same)))
            if write and same:
                rest = [l for i, l in enumerate(lines[body:end]) if i not in used]
                while not lines[body - 1].strip(): body -= 1 # the answer goes right under the script
                lines[body:end] = written(out, status) + rest + ([] if rest or end == len(lines) else [""])
                with open(path, "w", encoding="utf-8", errors="surrogateescape", newline="") as h: h.write("\n".join(lines))
    finally:
        shutil.rmtree(top)

main()
