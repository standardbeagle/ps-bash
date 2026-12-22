#!/usr/bin/env python3
"""The list of known failures may only shrink.

  scripts/check-known-failures.py BASE_REF      compare this checkout with BASE_REF
  scripts/check-known-failures.py --self-test

The list is every `## XFAIL ps-bash` mark in spec/ (one entry per case and system) and KNOWN_GAPS in skip-report.py.
An entry the base does not have is printed and fails, unless KNOWN_FAILURES_APPROVED=1: known-failures.yml sets that when
the pull request carries the label `known-failure-approved`, which a reviewer adds after reading the new entries.
That an entry has a reason, an owner and a record of what ps-bash does today is Spec.Tests' part (SpecCorpusHygieneTests,
CorpusTests), as is failing the build when a listed case passes or fails in another way.
"""
import os, re, subprocess, sys

ROOT = os.path.join(os.path.dirname(os.path.abspath(__file__)), "..")
SYSTEMS = ("linux", "macos", "windows")
MARK = re.compile(r"^## XFAIL ps-bash(?:@(\S+))? (.*)$")

def marks(file, text):
    """(entry, reason) for each mark; a mark without systems counts for each of them."""
    case = None
    for line in text.split("\n"):
        if line.startswith("#### "): case = line[5:].strip()
        elif m := MARK.match(line):
            for system in (m[1].split(",") if m[1] else SYSTEMS):
                yield f"{file} | {case} | {system}", m[2]

def gaps(text):
    block = re.search(r"^KNOWN_GAPS = \{.*?^\}", text, re.S | re.M)
    for name in re.findall(r'^    "([^"]+)":', block[0] if block else "", re.M):
        yield f"skipped test | {name}", "KNOWN_GAPS in scripts/skip-report.py"

def git(*args):
    return subprocess.run(["git", "-C", ROOT, *args], check=True, capture_output=True).stdout.decode("utf-8", "replace")

def entries(ref):
    """The list at a commit, or in the working tree when ref is None."""
    def read(path):
        if ref: return git("show", f"{ref}:{path}")
        with open(os.path.join(ROOT, path), encoding="utf-8", errors="replace") as f: return f.read()
    names = git("ls-tree", "-r", "--name-only", ref, "spec", "scripts") if ref else git("ls-files", "spec", "scripts")
    found = {}
    for path in names.splitlines():
        if path.endswith(".spec.sh"): found.update(marks(path, read(path)))
        elif path == "scripts/skip-report.py": found.update(gaps(read(path)))
    return found

def self_test():
    text = "#### a\necho\n## XFAIL ps-bash@linux,macos gap-x owner=o why\n#### b\n## XFAIL ps-bash gap-y why\n"
    got = sorted(e for e, _ in marks("f", text))
    assert got == ["f | a | linux", "f | a | macos", "f | b | linux", "f | b | macos", "f | b | windows"], got
    assert [e for e, _ in gaps('KNOWN_GAPS = {\n    "A.b": (1,\n        "x"),\n    "C": (1, "y"),\n}\n')] == ["skipped test | A.b", "skipped test | C"]

def main(args):
    if args == ["--self-test"]:
        self_test(); return 0
    base, here = entries(args[0]), entries(None)
    # The base had no KNOWN_GAPS list before skip-report.py: its skips were there, and nobody listed them.
    if not any(e.startswith("skipped test") for e in base):
        base.update((e, r) for e, r in here.items() if e.startswith("skipped test"))
    new, gone = sorted(set(here) - set(base)), sorted(set(base) - set(here))
    print(f"known failures: {len(here)} (base {len(base)}); {len(gone)} removed, {len(new)} new")
    for e in new:
        print(f"::warning::new known failure: {e}: {here[e]}")
    if not new: return 0
    if os.environ.get("KNOWN_FAILURES_APPROVED") == "1":
        print("approved by the label known-failure-approved"); return 0
    print("::error::the list of known failures grew. Fix the case, or have a reviewer read the entries above and add the label known-failure-approved")
    return 1

sys.exit(main(sys.argv[1:]))
