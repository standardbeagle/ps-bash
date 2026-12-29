# Glossary

The words ps-bash uses for its own things, one meaning each. Code, commands, messages, docs, tests and commits use them.
This file says what a word means; how the thing behaves is in the linked spec. Where the code still says another word, the
word here is the one users see.

The website explains the words users meet, at more length, in
[its glossary](site/src/content/docs/reference/glossary.mdx). A word in both means the same: change both together.

## From bash to PowerShell

**Transpiler**
The part that turns bash source into a PowerShell script: the lexer, the parser and the **emitter** (`src/PsBash.Transpiler`).
- Avoid: translator, converter, compiler.

**Emitter**
The last stage of the **transpiler**: it walks the parsed bash and writes PowerShell text (`PsEmitter`, `PsBuild`). See [emitter-strategy.md](docs/specs/emitter-strategy.md).
- Avoid: generator, code writer.

**Passthrough principle**
The rule that the **emitter** maps a command's name and forwards every argument as written. Flags are parsed by the command itself.
- Avoid: argument mapping, flag translation.

**Fused pipeline**
A pipeline of text commands that runs as one compiled loop over lines, with no object made per line (`Invoke-BashFusedPipeline`). See [emitter-strategy.md](docs/specs/emitter-strategy.md).
- Avoid: fused lane, compiled lane, fast path. The compiled plan lane is a design that would follow it, not another name for it.

**PowerShell fallback**
Running a text as PowerShell when it does not parse as bash and clearly looks like PowerShell. Nothing else a script holds is ever run as PowerShell code (`PowerShellFallback`).
- Avoid: raw mode, bypass.

## Commands and what flows between them

**Cmdlet**
A command ps-bash implements, compiled, named `Invoke-Bash*`: `grep` is `Invoke-BashGrep` (`src/PsBash.Cmdlets`). See [runtime-command-reference.md](docs/specs/runtime-command-reference.md).
- Avoid: runtime function, wrapper, handler.

**Program**
An executable file the shell starts as a process, such as `git`. A **cmdlet** is not one.
- Avoid: native command, external, binary.

**Record**
One object in a pipeline: a string, a `PsBash.TextOutput` or a typed object such as `PsBash.LsEntry`. It mostly stands for one line, but `printf a` gives a record that is only a piece of one.
- Avoid: item, row, line (a line is what records are put together to).

**BashText**
The property of a **record** that holds the exact text the GNU command would print for it.
- Avoid: display text, rendered line.

**Filter**
A command that passes some of the **records** it gets on, unchanged: `grep`, `sort`, `head`. The object stays typed.
- Avoid: selector. An **output filter** is another thing.

**Transformer**
A command that changes the text of what it gets, such as `cut`, `sed` or `awk`, and so writes new **records**.
- Avoid: mapper, converter.

**Shared stdin**
The standard input of a compound command, a loop or a whole `-c` script, read in turn by every command inside it (`SharedStdin`, `StdinCursor`). What one command leaves, the next one reads. See [stdio-messaging.md](docs/specs/stdio-messaging.md).
- Avoid: stdin queue, input buffer.

**Descriptor table**
The shell's own open files by number, set with `exec 3<file` and used with `>&3` (`BashFdTable`). See [shell-fds-and-bash-source.md](docs/specs/shell-fds-and-bash-source.md).
- Avoid: handle table, fd map.

**Raw bytes**
Data kept byte for byte where it turns from bytes to text and back, also when it is not valid UTF-8 (`RawBytes`).
- Avoid: binary mode, latin1.

## Processes

**Launcher**
The small native program `ps-bash`. It finds or starts a **host**, sends it the script, and passes output, input and the exit status on.
- Avoid: client, shim, frontend.

**Host**
The process `ps-bash-host`, which runs commands in a warm PowerShell. Say which kind where it matters: **main host**, **executor slot**, **overflow host**, **private host** or **job host**. See [host-lifecycle-contract.md](docs/specs/host-lifecycle-contract.md).
- Avoid: daemon, server, worker process.

**Main host**
The one **host** a **session**'s commands go to first. `ps-bash host list` shows it as `main`.
- Avoid: shared host, hub.

**Executor slot**
A further **host** for the same **session**, started when the **main host** is busy. `ps-bash host list` shows it as `slot`. See [executor-slots.md](docs/specs/executor-slots.md).
- Avoid: secondary host, nested host.

**Overflow host**
A **host** started when the **main host** and every **executor slot** stay busy.
- Avoid: extra slot, spill host.

**Private host**
A **host** that serves one **launcher** and ends with it, as with `PSBASH_PER_INVOCATION=1`.
- Avoid: per-invocation worker, one-shot host.

**Job host**
A **host** that runs one background job (`cmd &`), so that the job has its own variables and folder as after bash's fork. See [background-jobs.md](docs/specs/background-jobs.md).
- Avoid: job process, child worker.

**Spare**
Something started ahead of need and not yet used: a **runspace** the **host** keeps warm, or a waiting **job host**.
- Avoid: pool member, standby.

**Runspace**
A PowerShell execution environment with its own variables and functions. The **host** gives each command of a stateless **session** a fresh one.
- Avoid: context, sandbox, worker.

**Session**
The `ps-bash` commands that share one **main host**. It is stateless, each command starting clean, unless it was started with `ps-bash session start NAME`.
- Avoid: connection, workspace.

**Stateful session**
A named **session** in which variables, functions and the working folder carry over from one command to the next.
- Avoid: durable session, persistent shell.

**Session anchor**
The long-lived shell or agent above the **launcher** in the process tree. It decides which **session** a command belongs to, and the **host** ends soon after it does.
- Avoid: owner, parent, leader.

**Nested shell**
A bash started from inside a running command, by `bash -c`, `sh file` or a script's `#!` line (`NestedShell`). It sees exported variables only. A subshell `( … )` is not one.
- Avoid: inner shell, child shell.

## Ways to use it

**Shell mode**
Running bash with the `ps-bash` program: a script, `-c` or the interactive shell.
- Avoid: standalone mode, native mode.

**Module mode**
Using ps-bash as the PowerShell module `PsBash` inside one's own PowerShell session.
- Avoid: import mode, library mode.

**Embedding**
Another program that runs a ps-bash **session** inside its own process.
- Avoid: integration, plugin.

**Host terminal**
A real terminal that an **embedding** lends to **programs** that need one, such as an editor. See [host-terminal.md](docs/specs/host-terminal.md).
- Avoid: PTY (one way to have a terminal), console.

## Variables

**Export attribute**
Whether a shell variable is given to the processes the shell starts. ps-bash keeps it in a table of its own (`ShellExports`). See [environment-model.md](docs/specs/environment-model.md).
- Avoid: export flag, visibility.

**Session secret**
A value an **embedding** gives one **session**, which is never put in the process environment and is masked in listings (`ShellSecrets`). See [environment-model.md](docs/specs/environment-model.md).
- Avoid: hidden variable, credential.

## The interactive shell

**Autosuggestion**
The dimmed rest of a command shown after the cursor, taken from history. See [autosuggestions.md](docs/specs/autosuggestions.md).
- Avoid: ghost text, inline completion.

**Directory jump**
Going to a visited folder by a part of its name with `z` or `zi`, ranked by how often and how recently it was used. See [frecency-jump.md](docs/specs/frecency-jump.md).
- Avoid: smart cd. Frecency is the name of the ranking only.

**Command assist**
Turning a request in plain words into a command that the user reviews before it runs. See [command-assist.md](docs/specs/command-assist.md).
- Avoid: AI assist, copilot.

**Styled output**
Objects drawn with a stylesheet, with buttons and details that open. See [styled-output.md](docs/specs/styled-output.md).
- Avoid: rich output, pretty print.

## Output for agents

**Compact output**
An opt-in mode that leaves out of a command's output what tells nothing, and never the error text of a failure. See [compact-output.md](docs/specs/compact-output.md).
- Avoid: digest, summary, compaction (the name of the code folder).

**Output filter**
The rules, in a JSON file, for what **compact output** leaves out for one **program**.
- Avoid: filter alone (that is a pipeline command).

## Compared with bash

**Oracle**
Real GNU bash and the GNU tools on Linux. What they print is right, and ps-bash is tested against it.
- Avoid: reference shell, expected output.

**Cassette**
The recorded output of the **oracle** for one script, checked in and replayed by the tests, so that they start no bash.
- Avoid: recording, snapshot.

**Golden**
A checked-in file with the output a test expects of ps-bash, written again with `UPDATE_GOLDENS=1`.
- Avoid: baseline, approved file. A **cassette** is bash's output, not ours.

**Intentional difference**
A place where ps-bash behaves otherwise than bash on purpose, with its reason. See [intentional-differences.md](docs/specs/intentional-differences.md).
- Avoid: deliberate difference, limitation.

**Known gap**
A place where ps-bash differs from bash and should not. The spec suite marks its case `XFAIL`. See [spec-gaps.md](docs/specs/spec-gaps.md).
- Avoid: known failure (a red test), unsupported feature.
