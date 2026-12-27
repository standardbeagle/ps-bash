#!/usr/bin/env python3
"""Say whether the merge gate has already tested exactly what a commit on main holds: prints gated=true or gated=false.

true only when all of this holds; anything else, and anything that can't be read, is false, and main gets the full run:
  * the commit is a merge of two parents: main as it was, and the head of a pull request;
  * that head already contained main as it was, and the merge changed nothing in it, so its files are the tested ones;
  * the newest `merge-gate` check on that head, made by GitHub Actions, passed.
A direct push, a squash, a merge past the gate by an administrator and a merge of an outdated branch are all false.
Used by main.yml. Usage: passed-merge-gate.py [COMMIT]; --self-test checks the rules on small repositories of its own.
"""
import json, os, subprocess, sys, tempfile

def git(*args, cwd=None):
    return subprocess.run(["git", *args], cwd=cwd, check=True, capture_output=True, text=True).stdout.strip()

def newest_passed(checks):
    ours = [c for c in checks if c["name"] == "merge-gate" and c["app"]["slug"] == "github-actions"]
    newest = max(ours, key=lambda c: c["started_at"] or "", default=None)
    return newest is not None and newest["status"] == "completed" and newest["conclusion"] == "success"

def checks_of(sha):
    path = f"repos/{os.environ['GITHUB_REPOSITORY']}/commits/{sha}/check-runs?check_name=merge-gate&filter=all&per_page=100"
    out = subprocess.run(["gh", "api", path], check=True, stdout=subprocess.PIPE, text=True).stdout
    return json.loads(out)["check_runs"]

def verdict(commit, checks, cwd=None):
    parents = git("rev-list", "--parents", "-n1", commit, cwd=cwd).split()[1:]
    if len(parents) != 2:
        return False, "not the merge of a pull request"
    before, head = parents
    if subprocess.run(["git", "merge-base", "--is-ancestor", before, head], cwd=cwd).returncode != 0:
        return False, "the branch did not contain main when it was merged"
    if git("rev-parse", f"{commit}^{{tree}}", cwd=cwd) != git("rev-parse", f"{head}^{{tree}}", cwd=cwd):
        return False, "the merge holds something that the branch did not"
    if not newest_passed(checks(head)):
        return False, f"no passed merge-gate on {head}"
    return True, f"merge-gate passed on {head}, which holds the same files"

def self_test():
    def check(conclusion="success", status="completed", at="1", app="github-actions", name="merge-gate"):
        return {"name": name, "status": status, "conclusion": conclusion, "started_at": at, "app": {"slug": app}}
    passed = [check()]
    with tempfile.TemporaryDirectory() as d:
        def g(*a):
            return git("-c", "user.name=t", "-c", "user.email=t@example.invalid", "-c", "commit.gpgsign=false", *a, cwd=d)
        def commit(name, parents, **files):
            g("read-tree", "--empty")
            for path, text in files.items():
                blob = subprocess.run(["git", "hash-object", "-w", "--stdin"], cwd=d, input=text, check=True,
                                      capture_output=True, text=True).stdout.strip()
                g("update-index", "--add", "--cacheinfo", f"100644,{blob},{path}")
            return g("commit-tree", g("write-tree"), "-m", name, *[x for p in parents for x in ("-p", p)])
        g("init", "-q")
        base = commit("base", [], a="1")
        head = commit("head", [base], a="1", b="1")
        moved = commit("main moved", [base], a="2")
        merge = commit("merge", [base, head], a="1", b="1")
        cases = [
            ("a merge through the gate", merge, passed, True),
            ("red first, then passed", merge, [check("failure", at="1"), check(at="2")], True),
            ("no gate (merged past it)", merge, [], False),
            ("passed first, then red", merge, [check(at="1"), check("failure", at="2")], False),
            ("the gate still runs", merge, [check(None, "in_progress")], False),
            ("the gate was cancelled", merge, [check("cancelled")], False),
            ("a gate of the same name from another app", merge, [check(app="other")], False),
            ("another check passed", merge, [check(name="quick")], False),
            ("a direct push or a squash", head, passed, False),
            ("an outdated branch", commit("m", [moved, head], a="2", b="1"), passed, False),
            ("an outdated branch, same files", commit("m", [moved, head], a="1", b="1"), passed, False),
            ("a merge with a change of its own", commit("m", [base, head], a="1", b="2"), passed, False),
        ]
        wrong = [f"{name}: {why}" for name, c, checks, want in cases
                 for got, why in [verdict(c, lambda _: checks, cwd=d)] if got != want]
    for w in wrong:
        print("self-test: wrong verdict for " + w)
    print(f"self-test: {len(cases)} cases, {len(wrong)} wrong")
    return not wrong

def main():
    if "--self-test" in sys.argv:
        return 0 if self_test() else 1
    try:
        gated, why = verdict(sys.argv[1] if len(sys.argv) > 1 else "HEAD", checks_of)
    except (subprocess.CalledProcessError, OSError, ValueError, KeyError, TypeError) as e:
        gated, why = False, f"could not find out ({type(e).__name__}: {e})"
    print(f"gated={str(gated).lower()}")
    print(why, file=sys.stderr)
    return 0

sys.exit(main())
