# Agent call corpus report

What ps-bash and compact output do with the Bash calls our agents really made. Measured 2026-12-27 on Linux, with
the changes of [#95](https://github.com/standardbeagle/ps-bash/pull/95) and
[#96](https://github.com/standardbeagle/ps-bash/pull/96), except the last fixes of #96 (links in `ls`, two
rare `sed` cases). To repeat it: `tools/corpus-replay/README.md`.

## Results

| | Opus 5.6 | Sonnet 5.6 | Fable 5.2 | Opus 5.5 |
|---|---|---|---|---|
| Calls | 182,088 | 3,464 | 4,551 | 252,040 |
| Read correctly | 99.99% | 99.97% | 100% | 99.98% |
| Allowed to run | 41.7% | 55.1% | 45.7% | 45.7% |
| Cases run | 4,085 | 25 | 57 | 683 |
| Same stdout, stderr and exit code as bash | 90.1% | 88.0% | 78.9% | 89.9% |
| Same, before the fixes | 83.9% | 80.0% | 68.9% | 86.7% |

- **ps-bash reads what agents write.** Of 182,088 Opus 5.6 calls it gets five wrong: it refuses two, writes PowerShell that
  does not parse for two, and accepts one that bash refuses. Thirteen more are refused by bash too.
- **Compact output is safe and saves nothing.** It loses no text an agent used later, and saves 0.1% of the characters.
  It is not worth a trial on two lanes (see below).
- **The cases are chosen to be unlike each other**, so 90.1% is not the share of calls that behave the same. That share is
  likely higher, because the common commands count once each, but it was not measured.

## 1. Reading

Each command went through the transpiler, the result through PowerShell's own parser, and the command through `bash -n`.

| Opus 5.6 | Before | After |
|---|---|---|
| Read | 182,058 | 182,070 |
| ps-bash refuses, bash does not | 13 | 2 |
| PowerShell that does not parse | 3 | 2 |
| Bash refuses, ps-bash does not | 1 | 1 |
| Both refuse | 13 | 13 |

Left: `( >(exec cmd) )` (three calls with Opus 5.5's one), `break` or `return` out of a block that PowerShell runs as
`finally` (two), and a nested `$( )` that is not closed in the result (two, none of them Opus 5.6).

## 2. Compact output

The recorded output of every call went through the compactor. "Weighted" counts a character once for each later turn it
stayed in the session. A call "lost" something when a dropped line held a path, line number, name or error text that the
agent used in a later call.

| Opus 5.6, 161,748 calls | Before | After |
|---|---|---|
| Characters saved | 31.2% | 0.1% |
| Characters saved, weighted | 27.6% | 0.1% |
| Calls whose output became longer | 106,669 | 0 |
| Calls that lost something used later | 19,595 (12%) | 0 |
| Failed calls that lost error text | 1,001 of 2,984 | 0 |

The other models are alike: 0.1% to 0.2% saved after, nothing lost, nothing longer.

- **The old saving was the harm.** It came from cutting long successful output, which is what the agent had asked for.
- **"Used later" counts too much.** A word of a cut line often turns up later by chance. In another check of our sessions,
  words of the cut part came back in 55% of cases, and words of an unrelated session in 42%. So 12% is
  not a count of harm. (It also misses lines the agent used without naming them, which nothing here can measure.)
- **"After" was tuned on these sessions.** Zero lost says the rules hold here, not that they cannot fail elsewhere.
- Not judged: 20,340 calls whose output or exit code was not recorded, or was already cut.
- Not measured: compact output also starts a plain `git status` in its short form. The replay sees only recorded output.

**Verdict: no trial.** The rules are safe enough for one, but there is nothing to gain. Our agents already limit their
output with `head`, `tail`, `grep` and `sed -n`: 98% of the outputs pass through unchanged, and the other 2%
become 3% shorter. What is left to save is text agents asked for, and only the agent can know it is not needed.

## 3. Running

Bash and ps-bash ran the same command in the same container: no network, no home folder, a read-only copy of this
repository, limits on time and memory. Paths and search words were replaced by ones of that copy. A command was chosen when it
added a part no earlier one had (a program with an option, an operator, a kind of expansion). The run stopped after 4,850 of
6,216 cases, because 500 in a row had brought no new kind of fault.

| Opus 5.6 | First run | Last run |
|---|---|---|
| Same | 4,570 (83.9%) | 3,681 (90.1%) |
| Different stdout | 501 (9.2%) | 132 (3.2%) |
| Different stderr | 246 (4.5%) | 181 (4.4%) |
| Both | 55 (1.0%) | 18 (0.4%) |
| Documented difference | – | 15 (0.4%) |
| No verdict: too much output, bash differs from itself or is too slow | 75 (1.4%) | 58 (1.4%) |

The exit code was never the only difference. The tool chose somewhat different cases in the two runs, because it was improved in
between. On the 2,665 cases both runs had, 2,218 (83.2%) were the same first and 2,412 (90.5%) last, and none that was the same
in the first run differs in the last.

### Left out

106,236 Opus 5.6 calls (58.3%) hold something that is not on the list of reading programs. The first reason found counts:

| Reason | Share of all calls |
|---|---|
| `python3` | 10.0% |
| git command that changes something | 6.5% |
| writes a file | 5.8% |
| `gh` | 5.1% |
| our runner script | 3.5% |
| `date` | 3.2% |
| `sleep` | 3.0% |
| `sed` that writes, or is not understood | 2.8% |
| a program given by its path | 2.4% |
| `ssh` | 2.2% |
| `bash` | 2.1% |
| reads the state of the system | 1.6% |
| about 100 more | 10.1% |

These are unproven, not wrong. Loops with background jobs, file writes and nested shells are covered only by the other suites.

## Faults

### Silent wrong output, fixed in #96

Each has a differential test. The numbers are calls that use the construct, so they are **the most** a fault can have
touched: most of those calls gave the right answer.

| Construct | Opus 5.6 | Sonnet 5.6 | Fable 5.2 | Opus 5.5 |
|---|---|---|---|---|
| `ls -l` or `-F` | 11,041 | 43 | 153 | 3,751 |
| `sed` range beside `s` or `d` | 9,158 | 153 | 151 | 5,893 |
| `read` without `-r` | 7,067 | 59 | 63 | 5,453 |
| `head`, `tail`, `sort`, `uniq` on `<( )` | 556 | 4 | 1 | 181 |
| a filter after a failed command, then an "or" list | 304 | 0 | 12 | 393 |
| `xargs` or `find -exec` with stderr redirected | 243 | 2 | 1 | 192 |
| `fold` | 223 | 13 | 10 | 423 |
| `read` with `IFS` set | 214 | 10 | 0 | 193 |
| `awk` with `printf` | 198 | 2 | 1 | 157 |
| `find -printf` with a time | 194 | 1 | 0 | 42 |
| `sed` range `addr,+N` or `addr,~N` | 140 | 19 | 0 | 97 |
| `sed` with N, D or the hold space | 44 | 0 | 0 | 31 |
| `rg` or `paste -s` | 29 | 0 | 0 | 29 |
| `awk` with RS, ARGV or nextfile | 14 | 0 | 0 | 5 |
| `local IFS` | 2 | 0 | 0 | 1 |

What went wrong with each is in the description of #96. Refused outright, now read: a `for` list with a reserved word or a brace,
and an assignment with an open parenthesis in quotes after `&&` (11 Opus 5.6 calls).

### Not fixed

| Difference | Cases, all models | Where it stands |
|---|---|---|
| Order of `find` and `grep -r` results, and lists cut from them by `head` | 147 | Not a fault: neither shell sorts. Bash shows the order of the disk |
| Error messages that name a file or a cause in other words than GNU | about 220 | Backlog |
| `ls --time-style=+FORMAT`, `ls -L`, `diff --exclude`, `strings -e` | 12 | Refused with a message, documented; backlog |
| `file` knows fewer types (JSON, XML, JavaScript) | 4 | Known |
| The name of a `<( )` file | 3 | Known: a real file stands behind it |
| `type cat`, version texts, where `diff` puts an equal choice of lines | 4 | Known |

Also found and filed: a redirect that hides the errors of a `$( )` in its words, `touch -d` with nanoseconds, a `<( )` file
deleted while in use, and `( >(exec cmd) )`.

## Limits

- Everything ran on Linux. Windows and macOS are covered by the regression tests, not by the replay.
- Replacing paths and search words keeps the shape of a command but not its data, so faults that need the agent's own files
  are missed.
- Sonnet 5.6 and Fable 5.2 ran only what Opus 5.6 had not already covered: 25 and 57 cases, too few to compare models.
