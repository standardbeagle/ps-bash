#!/usr/bin/env python3
"""List every skipped test of a results directory, and fail when a skip hides something.

  scripts/skip-report.py RESULTS_DIR LABEL

A skipped test is green in the totals. So a skip is accepted only when its reason names a condition the machine cannot
meet (PLATFORM, ENVIRONMENT). A test skipped because ps-bash is wrong is a known failure under another name: it must be
in KNOWN_GAPS, with its reason and owner; that list only shrinks, and an entry that skips nowhere is reported for removal.
"The binary is not built" is never accepted here: with it, a broken build step skips the whole suite and stays green.
"""
import glob, os, re, sys
import xml.etree.ElementTree as ET

PLATFORM = re.compile(r"\b(windows|linux|macos|posix|unix|bsd|conpty|cmd\.exe)\b|/proc\b|named-pipe fixture", re.I)
ENVIRONMENT = [
    "oracle: live-only case",          # cassette-audit.yml runs these against a live bash
    "opt-in soak",                     # PSBASH_SOAK=1
    "strata is built in",              # the other half of a pair: one of the two always skips
    "strata is not built in",
    "sh is the stand-in program",
    "not installed", "is not on path", "not found on path",
    "file name character elsewhere", "directories of their own elsewhere",  # Windows path rules
    "case-insensitive filesystems only", "allows long working directories",
    "native tput on path overrides",
    "no setsid(1) on this host",
    "no /usr/bin/printf", "needs a native /bin/bash",  # Windows
    "launcher is on path, so the fallback",  # suites.yml runs that one test before the launcher is on the PATH
]
NOT_BUILT = re.compile(r"(launcher|binary|ps-bash|host)\b.*\b(not found|not built|required|not next to|not on path)|build \S+ first", re.I)
_OWNER = "standardbeagle"
_BYTES = ("EXCEPTION, 0.15.7 does the same: ps-bash removes the carriage return before line ends when it writes text to a file, "
          "`sed -i` included, and changes binary output of programs; 0.15.13 (intentional-differences.md, Bytes in files). This test: ")
KNOWN_GAPS = {  # test (class.method): (owner, what ps-bash does wrong)
    "ExportedEnvironmentDifferentialTests.APlainlyStartedProgram_SeesExportedVariables":
        (_OWNER, "a program PowerShell starts itself also sees variables that are not exported (environment-model.md)"),
    "NativeStdioBytesTests.NativeStdin_ProgramThatIgnoresStdin_DoesNotWaitForAnEndlessProducer":
        (_OWNER, "Linux, macOS: 'Broken pipe' and the program's output is lost (docs/bugs/native-stdin-endless-producer-broken-pipe.md)"),
    "NativeStdioBytesTests.NativeStdout_CommandSubstitution_IsExactBytes": (_OWNER, _BYTES + "a program's CR is dropped and a final newline added"),
    "NativeStdioBytesTests.NativeStdout_CommandSubstitution_KeepsCarriageReturns": (_OWNER, _BYTES + "a program's CR is dropped"),
    "NativeStdioBytesTests.NativeStdout_IntoAnotherNative_IsExactBytes": (_OWNER, _BYTES + "a program's CR is dropped and a final newline added"),
    "NativeStdioBytesTests.NativeStdout_IntoReadLoop_KeepsCarriageReturn": (_OWNER, _BYTES + "a program's CR is dropped"),
    "NativeStdioBytesTests.NativeStdout_ToPipeFileTeeAndRedirect_KeepsCarriageReturnAndMissingNewline":
        (_OWNER, _BYTES + "a program's CR is dropped and a final newline added"),
    "RawBytesDifferentialTests": (_OWNER, "Linux, macOS: a variable cannot hold a byte that is not valid UTF-8 (0.15.13)"),
    "EvalDifferentialTests.Differential_Eval_ExitCodeFromFalse_PropagatedTo": (_OWNER, "eval's status is not in $?"),
}
GAP = re.compile(r"known gap|hard-bug|quarantin|cannot carry escaped-byte|\brace\b|flak", re.I)

def skips(path):
    ns = {"t": "http://microsoft.com/schemas/VisualStudio/TeamTest/2010"}
    for r in ET.parse(path).getroot().iterfind(".//t:UnitTestResult", ns):
        if r.get("outcome") == "NotExecuted":
            msg = r.find("t:Output/t:ErrorInfo/t:Message", ns)
            if msg is None: msg = r.find("t:Output/t:StdOut", ns)
            yield r.get("testName", "?"), " ".join(((msg.text if msg is not None else "") or "").split())

def verdict(test, reason):
    if NOT_BUILT.search(reason): return "NOT BUILT"
    gap = next((k for k in KNOWN_GAPS if f".{k}" in f".{test}"), None)
    if gap: return "known gap"
    if GAP.search(reason): return "UNLISTED GAP"
    if PLATFORM.search(reason) or any(e in reason.lower() for e in ENVIRONMENT): return "ok"
    return "UNKNOWN REASON" if reason else "NO REASON"

def main(directory, label):
    files = glob.glob(os.path.join(directory, "**", "*.trx"), recursive=True)
    if not files:
        print(f"::error::{label}: no test results in {directory}; the suite did not run to its end"); return 1
    counts, bad = {}, 0
    for f in sorted(files):
        for test, reason in sorted(skips(f)):
            v = verdict(test, reason); counts[v] = counts.get(v, 0) + 1
            print(f"{v:<15} {test} - {reason[:220]}")
            bad += v.isupper() or v.startswith(("NOT", "UN", "NO "))
    print(f"\n{label}: {sum(counts.values())} skipped in {len(files)} suite(s): " + (", ".join(f"{n} {v}" for v, n in sorted(counts.items())) or "none"))
    if bad:
        print(f"::error::{label}: {bad} test(s) skipped for a reason that is not accepted (scripts/skip-report.py)")
    return 1 if bad else 0

sys.exit(main(*sys.argv[1:3]))
