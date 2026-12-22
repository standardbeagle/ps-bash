#!/usr/bin/env python3
"""Fail when a workflow holds a step or job that cannot fail the build and does not say why.

Flagged: `continue-on-error` (unless false), an `allow-failure` key, and a shell line whose failure is thrown away
(`|| true`, `|| :`, `|| echo ...`, `|| exit 0`). Each needs a comment beginning "Not blocking because", at the end of
the line or in the comment block directly above it. Run by build.yml; --self-test checks the rules themselves.
"""
import glob, os, re, sys

HIDES = [
    (re.compile(r"^\s*(?:-\s+)?continue-on-error\s*:(?!\s*false\s*(?:#|$))"), "continue-on-error"),
    (re.compile(r"^\s*(?:-\s+)?allow-failure\s*:(?!\s*false\s*(?:#|$))"), "allow-failure"),
    (re.compile(r"\|\|\s*(?:true\b|:(?=\s|$|[;)])|echo\b|printf\b|exit\s+0\b)"), "a failure thrown away with ||"),
]
REASON = re.compile(r"#\s*Not blocking because \S")

def problems(text):
    lines = text.splitlines()
    for i, line in enumerate(lines):
        if line.lstrip().startswith("#"):
            continue
        what = next((name for rule, name in HIDES if rule.search(line)), None)
        if what is None or REASON.search(line):
            continue
        j = i - 1
        while j >= 0 and lines[j].lstrip().startswith("#") and not REASON.search(lines[j]):
            j -= 1
        if j < 0 or not REASON.match(lines[j].lstrip()):
            yield i + 1, what, line.strip()

def self_test():
    bad = ["  continue-on-error: true", "  continue-on-error: ${{ matrix.x }}", "  - allow-failure: true",
           "  # because it is slow\n  continue-on-error: true", "    cmd || true", "    x=$(cmd || echo 0)", "    cmd ||:",
           "  # Not blocking because of x.\n\n  continue-on-error: true", "  # Not blocking because\n  continue-on-error: true"]
    good = ["  continue-on-error: false", "  continue-on-error: false # default", "  # cmd || true", "    a || b",
            "  # Not blocking because a later step reads the outcome.\n  continue-on-error: true",
            "  # Not blocking because a later step\n  # reads the outcome.\n  continue-on-error: true",
            "    cmd || true # Not blocking because the file may be absent.", "    [ -n \"$v\" ] || v=1", "    cmd || { echo no; exit 1; }"]
    wrong = [t for t in bad if not list(problems(t))] + [t for t in good if list(problems(t))]
    for t in wrong:
        print("self-test: wrong verdict for:\n" + t)
    return not wrong

def main():
    if "--self-test" in sys.argv:
        return 0 if self_test() else 1
    root = os.path.join(os.path.dirname(os.path.abspath(__file__)), "..", ".github")
    files = [f for p in ("workflows/*.yml", "workflows/*.yaml", "actions/**/*.yml", "actions/**/*.yaml")
             for f in glob.glob(os.path.join(root, p), recursive=True)]
    if not files:
        print("no workflow found: this check looked in the wrong place"); return 1
    found = 0
    for f in sorted(files):
        with open(f, encoding="utf-8") as h:
            for line, what, text in problems(h.read()):
                found += 1
                print(f"::error file={os.path.relpath(f, os.path.join(root, '..'))},line={line}::{what}, without a comment that "
                      f"begins 'Not blocking because': {text}")
    print(f"{len(files)} workflow files, {found} hidden failure(s) without a reason")
    return 1 if found else 0

sys.exit(main())
