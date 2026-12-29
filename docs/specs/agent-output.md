# Long shell results for agents

**Status: tried for a day, not in use.** `tools/agent-output/agent-output-hook.py` shortens long results of the Bash
tool in Claude Code. The cost per finished task did not go down (see [The result](#the-result)), so it does not move into
ps-bash and is installed nowhere.

## What it does

bash runs every command unchanged. Afterwards Claude Code hands the result to the hook (`PostToolUse`), and what the
hook returns as `updatedToolOutput` is what the agent sees. Exit codes, pipes, files and variables are not involved.

A result of up to 12,000 characters stays byte for byte. A longer one is written whole to a file, and the agent sees:

1. The same lines in fewer characters, if that is enough: a path once per file in search results, runs of equal lines
   counted, no trailing blanks. The first line says so and names the file.
2. Otherwise the beginning (two thirds of the limit) and the end (one third) on whole lines, in that shorter form.
   Between them stays every line with a word such as `error`, `fail`, `warn`, `expected` (`ERROR_WORDS`), with the
   lines indented under it and the one after them. An error that uses none of these words is left out. The first gap names what is missing and the command that shows it; later gaps give their
   line numbers. Line numbers are those of the file.

```
[agent-output: 955 of 1501 lines left out: lines 371-699 first, 2 parts in all; lines with error words are kept. To see them: sed -n '371,1326p' /home/me/.cache/ps-bash/agent-output/18f5-e4.txt]
```

Kept errors come on top of the limit. The result is left as it was when:

- shortening would save less than 2,000 characters, or more than 28,000 would remain, as with a result that is nearly
  all errors (above 30,000 characters Claude Code's own preview then stands, without the errors);
- its beginning or end is one line too long to show;
- the command reads a saved file, or the result is an image;
- it is over 300 kB: Claude Code then shows its own 2,000 characters and names its own file;
- anything goes wrong in the hook, a limit that is no number included. It exits 1 with the kind of fault, never with any of the text.

## Settings

`AGENT_OUTPUT_MAX_CHARS` is the limit; `0` turns the hook off. The first of these that is set counts:

| for | how |
|---|---|
| one command | `AGENT_OUTPUT_MAX_CHARS=0 cat big.log` |
| a session | in its environment |
| a machine or project | under `env` in `settings.json` |

Install it by naming the script in a `settings.json`. In a project's `.claude/settings.json` it reaches sessions
started in that folder only.

```json
{"hooks": {"PostToolUse": [{"matcher": "Bash", "hooks": [
  {"type": "command", "command": "/absolute/path/agent-output-hook.py", "timeout": 5}]}]}}
```

It needs Linux or macOS and `/usr/bin/python3`.

## Saved files

`~/.cache/ps-bash/agent-output/` (or under `XDG_CACHE_HOME`), folder 0700, files 0600. A result can hold secrets, so
nothing else records it. Files go after three days, and the oldest go once all are over 100 MB. This is checked when a
result is saved, at most every ten minutes, so the size can go over in between, and files stay while nothing is saved.

## What Claude Code does by itself (2.1.358, tested 27 Dec 2026)

- Over 30,000 characters (`bashOutputMaxChars`) it saves the result and shows the first 2,000. The hook then gets the
  first 30,000 and `persistedOutputPath`. It reads the whole from there and must leave that field out of its answer,
  otherwise the agent gets Claude Code's preview of the replacement.
- A command that fails (`PostToolUseFailure`) cannot be replaced: tried, ignored. It matters little: of 655 failures
  4 were over 12,000 characters.
- The hook also runs in subagents (documentation).

Other agents, from their documentation, not tried: **Codex** cannot rewrite a result, but `"decision": "block"` with a
`reason` puts the reason in its place, also for failed commands. **agy** has no way to change a result.

## Measured before the trial

21,255 recorded results of this machine, 85 million characters, replayed through the filter:

| limit | results shortened (12,000-30,000 long) | shell text saved |
|---|---|---|
| 12,000 | 1,678 | 12.4 % |
| 10,000 | 2,158 | 17.1 % |
| 8,000 | 2,335 | 21.5 % |

(Results of 8,000 to 12,000 characters were not replayed, so the two lower limits save somewhat more than this.)

Against it stand the 318 results over 30,000 characters: the agent now sees about 16,000 characters of each instead of
2,200, about 5 % of the shell text. In return it sees their errors and their end. With the built-in preview 41 % of
those results were opened again.

Time of the whole hook on the busy hub, process start included, 99 % of the calls: under 48 ms for a short result (half
under 26), under 42 ms for 12,000-30,000 characters, under 46 ms above that. The slowest took 65, 52 and 120 ms. The
filter's own part is 2 ms (99 % under 9). Tidying up adds about 50 ms once in ten minutes with 8,000 files.

## The trial

From 27 Dec 2026, 5:30 PM, one full day, limit 12,000. Lanes `unblocker` and `tman` have the hook, `loop` and
`backlog-flow` do not. They were chosen among the lanes with work to do and no other trial. From 25 Dec, 5 PM to 27 Dec, 5 PM:

| | turns | cost | finished | cost each | calls each | characters each |
|---|---|---|---|---|---|---|
| tman | 61 | $107 | 10 | $10.68 | 154 | 1,249,000 |
| unblocker | 95 | $158 | 59 | $2.68 | 44 | 280,000 |
| loop | 45 | $63 | 11 | $5.76 | 83 | 592,000 |
| backlog-flow | 19 | $41 | 3 | $13.65 | 189 | 1,431,000 |

Finished = a pull request opened in the window and merged by the time of the report. The two sides begin at $3.84 and
$7.45, so each lane is compared with its own row, and the change on one side with the change on the other. `loop` took
the place of `devtools` ($3.33) before that lane had a turn in the window: another trial starts there the same evening.
`trial-report.py --since ... LANE...` prints this table with cuts and second fetches; `thread-stats.py` of
dev-setup gives the token view.

What it can show is limited: the work of a lane changes from day to day by more than the few percent expected here.
A small difference in cost is no result. Characters per call, cuts and second fetches are firmer, and a clear loss
would show.

### The result

27 Dec, 5:30 PM to 28 Dec, 5:30 PM:

| | hook | turns | cost | finished | cost each | before | cost of a call | before | characters a call | before |
|---|---|---|---|---|---|---|---|---|---|---|
| unblocker | yes | 44 | $53.88 | 11 | $4.90 | $2.68 | 5.5 c | 6.0 c | 5,970 | 6,307 |
| tman | yes | 5 | $6.44 | 0 | - | $10.68 | 7.0 c | 7.0 c | 6,347 | 8,130 |
| loop | no | 12 | $9.79 | 2 | $4.89 | $5.76 | 6.6 c | 7.0 c | 7,499 | 7,177 |
| backlog-flow | no | 7 | $10.96 | 2 | $5.48 | $13.65 | 7.0 c | 7.2 c | 7,708 | 7,572 |

With the hook $3.84 became $5.48 for a finished task, without it $7.45 became $5.19. This does not prove that the hook
costs money: `tman` finished nothing, the other side finished four, `backlog-flow` closed at noon, and the work of
`unblocker` was of another kind than before. It shows no gain, and a gain was the condition. The cost of a call fell by
9 % and 0 % with the hook, by 5 % and 3 % without it.

Why little was to be gained:

- 121 results were cut. After 24 the agent read the saved copy. After about 58 more it soon opened a file named in the
  command again; that count is a guess, since long results that were not cut score about half as well.
  `trial-report.py` counts only reads of the saved copy.
- 68 of the 121 were the lane's own files (brief, state, rules), read at the start of a turn because all of it is needed.
  There the cut added a call and saved nothing. These files are better made shorter.
- No case was found of an agent misled by a cut: where it needed the rest, it said so and fetched it. Not every turn was
  read through for this.

Another try would leave printed files whole and shorten only the output of programs, and would need several days.
