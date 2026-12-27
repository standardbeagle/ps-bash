# ps-bash

**Run bash scripts on Windows without WSL, Git Bash or Cygwin, and on Linux and macOS too. In PowerShell, the same commands return objects.**

ps-bash transpiles bash to PowerShell and runs it on a resident PowerShell host. It runs
whole scripts — functions, arrays, traps, `set -e`, `pipefail`, here-docs, process
substitution, background jobs — and implements the common Unix commands (`ls`, `grep`,
`sort`, `sed`, `awk`, `jq`, `find`, `tar`, …) as .NET cmdlets that accept GNU flags. In a
PowerShell session those commands return typed objects; at a terminal they print the text
GNU coreutils would.

[![CI](https://github.com/standardbeagle/ps-bash/actions/workflows/main.yml/badge.svg)](https://github.com/standardbeagle/ps-bash/actions/workflows/main.yml)
[![PSGallery](https://img.shields.io/powershellgallery/v/PsBash.svg?label=PSGallery)](https://www.powershellgallery.com/packages/PsBash)
[![License: MIT](https://img.shields.io/badge/License-MIT-green.svg)](LICENSE)

**Documentation: [dev.standardbeagle.com/ps-bash](https://dev.standardbeagle.com/ps-bash/)** ·
[Changelog](CHANGELOG.md) · [Known issues](https://dev.standardbeagle.com/ps-bash/reference/known-issues/)

<picture>
  <source srcset="site/assets/demo.webp" type="image/webp">
  <img src="site/assets/demo.gif" alt="ps-bash demo showing typed pipeline objects" width="800">
</picture>

## bash commands that return objects

On Windows, PowerShell already has `ls`, `cat` and `sort`, but they are aliases for `Get-ChildItem`,
`Get-Content` and `Sort-Object`, and they reject bash flags: `ls -l` and `sort -k5 -n` fail.
With the PsBash module imported, the bash spelling works and the result is still an object:

```powershell
PS> ls -l demo | grep '\.ps1$' | sort -k5 -n

-rwxr-xr-x 1 you you  301 Nov 30 11:28 deploy.ps1
-rwxr-xr-x 1 you you 1205 Nov 30 11:28 build.ps1

PS> $f = ls -l demo | grep '\.ps1$' | sort -k5 -n
PS> $f[0].PSObject.TypeNames[0]
PsBash.LsEntry
PS> $f.Name
deploy.ps1
build.ps1
PS> ($f | Measure-Object SizeBytes -Sum).Sum
1506
```

`grep` and `sort` matched and ordered the text you see, but passed the original `LsEntry`
objects through. Commands that rewrite text (`cut`, `sed`, `awk`) return strings instead;
[Object Types](https://dev.standardbeagle.com/ps-bash/reference/object-types/) lists what
each command returns.

When `grep` reads files itself, it returns match objects:

```powershell
PS> $m = grep -n TODO demo/build.ps1
PS> $m.FileName, $m.LineNumber, $m.Line
demo/build.ps1
1
# TODO: sign the output
```

The text tools are built in, so a pipeline like this needs no external binaries on Windows:

```powershell
PS> cat app.log | grep ERROR | awk '{print $4}' | sort | uniq -c | sort -rn
      3 DatabaseError
      1 TimeoutError
      1 AuthError
PS> echo '{"db":"postgres","port":5432}' | jq '.db'
"postgres"
```

These are real outputs from Windows 11. The `demo` folder and `app.log` come from
[`site/scripts/capture/pages/index-hero.ps1`](site/scripts/capture/pages/index-hero.ps1), which
builds them and runs every command above.

## Install

ps-bash ships in two forms that share the same commands.

**The `ps-bash` shell** is a self-contained executable (it carries its own .NET runtime and
PowerShell SDK). Use it as a terminal shell, to run scripts, or as the bash an AI coding
agent calls.

```powershell
# Windows, in PowerShell 7 (pwsh); see the install page for Windows PowerShell 5.1
iwr https://raw.githubusercontent.com/standardbeagle/ps-bash/main/install.ps1 | iex
```

```bash
# Linux / macOS
curl -fsSL https://raw.githubusercontent.com/standardbeagle/ps-bash/main/install.sh | bash
```

Release archives are built for Windows x64, Linux x64 and macOS arm64.

**The `PsBash` PowerShell module** puts the commands into your own PowerShell 7.4+ session:

```powershell
Install-Module PsBash
Import-Module PsBash -DisableNameChecking
```

Upgrading, uninstalling and manual installs are covered in
[Install, Upgrade, Uninstall](https://dev.standardbeagle.com/ps-bash/install/); Docker images in
[Agent Setup](https://dev.standardbeagle.com/ps-bash/agents/setup/#docker).

## Use it as the shell for an AI coding agent

Coding agents emit bash. On Windows that usually means Git Bash, where `$PWD` is `/c/...`,
PowerShell is a subprocess away, and every command spawns a fresh MSYS process. ps-bash runs
the same bash on a warm host that stays up between commands.

On Windows, Claude Code runs the shell named by `CLAUDE_CODE_GIT_BASH_PATH` only when the
file is called `bash.exe`, `sh.exe`, `bash` or `sh`. Copy the launcher under that name **in its own
package folder**, where `install.ps1` put it, and point Claude Code at the copy in
`~/.claude/settings.json`:

```powershell
Copy-Item "$env:LOCALAPPDATA\ps-bash\ps-bash.exe" "$env:LOCALAPPDATA\ps-bash\bash.exe"
```

```json
{
  "env": {
    "CLAUDE_CODE_GIT_BASH_PATH": "C:\\Users\\you\\AppData\\Local\\ps-bash\\bash.exe",
    "PSBASH_UNIX_PATHS": "1"
  }
}
```

Restart Claude Code, since it picks its shell at startup, and repeat the copy after each
upgrade. [Agent Setup](https://dev.standardbeagle.com/ps-bash/agents/setup/) covers OpenCode and
GitHub Copilot, Docker images, and how to confirm the agent really runs ps-bash. It also explains why
Gemini CLI cannot use ps-bash as its shell. Compact output for agent logs is in
[Shell Configuration](https://dev.standardbeagle.com/ps-bash/guides/shell-configuration/). ps-bash
is not a sandbox; read
[Running Untrusted Shell Text](https://dev.standardbeagle.com/ps-bash/guides/policy/) before
you give an agent free rein.

## How it works

```
bash text → BashLexer → BashParser (AST) → PsEmitter (PowerShell text)
          → ps-bash-host (a pool of warm PowerShell runspaces) → Invoke-Bash* cmdlets → objects → text
```

The emitter maps each command name to its cmdlet (`grep` → `Invoke-BashGrep`) and forwards
every argument unchanged; the cmdlet parses its own GNU flags. Each object carries the line
GNU would print in a `BashText` property, which is what reaches the terminal.
[How It Works](https://dev.standardbeagle.com/ps-bash/internals/how-it-works/) follows one
pipeline through every stage.

## How close to bash is it?

Behavior is checked against bash 5.2 and GNU coreutils in two ways. The spec suite in
[`spec/`](spec/) holds several thousand cases, many imported from the Oils project's spec
tests, with expected output and exit status recorded from bash 5.2. The differential tests in
`src/PsBash.Differential.Tests` compare ps-bash's output and status with bash's for the
same input. A case that is known to differ carries an expected-failure mark that names its
reason, and a marked case that starts passing fails the suite, so the list of differences
cannot silently go stale.

ps-bash is not bash, and the differences have consequences. Some come from Windows:
paths print as `C:/Users/x`, there is no `/bin/sh`, and file modes are synthesized.
Some are reimplementation gaps: `select` and `coproc` are refused, `grep -r` skips
`node_modules` and `bin`, `du` reports apparent sizes. Most real GNU options that a command
does not implement fail with an error that names them; a few are accepted and do nothing. [Known Issues & Differences](https://dev.standardbeagle.com/ps-bash/reference/known-issues/)
lists them with workarounds.

## Compared with the alternatives

| | ps-bash | Git Bash | WSL | Cygwin |
|---|---|---|---|---|
| Runs on | Windows, Linux, macOS | Windows | Windows | Windows |
| Install size (v0.15.6) | about 144 MB unpacked (win-x64), or a 3.4 MB module | a few hundred MB, Git included | a GB or more per distro | hundreds of MB to several GB |
| Paths a script sees on Windows | `C:/Users/x` | `/c/Users/x` | `/mnt/c/Users/x` | `/cygdrive/c/Users/x` |
| Output is | text, or objects in PowerShell | text | text | text |
| Commands available | built-in cmdlets plus any program on `PATH` | real GNU tools (coreutils, grep, sed, awk; no jq) | a full Linux userland | full GNU |
| Bash compatibility | bash 5.2 semantics; differences [listed](https://dev.standardbeagle.com/ps-bash/reference/known-issues/) | full bash | full bash | full bash |

If you need full Linux semantics — real `fork`, `/proc`, Linux binaries — use WSL. The
[Comparison](https://dev.standardbeagle.com/ps-bash/comparison/) page covers when each one
is the better choice, including PowerShell Crescendo.

## Documentation

- [Getting started in PowerShell](https://dev.standardbeagle.com/ps-bash/getting-started/) — install the module, first commands, the objects they return
- [Getting started with bash scripts](https://dev.standardbeagle.com/ps-bash/getting-started-shell/) — install the `ps-bash` shell, run a first script
- [Core Concepts](https://dev.standardbeagle.com/ps-bash/core-concepts/) — the typed pipeline and where objects become text
- [Command index](https://dev.standardbeagle.com/ps-bash/reference/commands/) — every command, builtin and `ps-bash` option, A to Z, linked to its reference
- [Object Types](https://dev.standardbeagle.com/ps-bash/reference/object-types/) — every object a command can return
- [The Interactive Shell](https://dev.standardbeagle.com/ps-bash/guides/interactive-shell/) — prompt, completion, history, startup files
- [Pipeline Cookbook](https://dev.standardbeagle.com/ps-bash/guides/cookbook/) — task-oriented recipes

## Contributing

Issues and pull requests are welcome. [CONTRIBUTING.md](CONTRIBUTING.md) covers the source
layout, building and testing, and the docs site.

## License

MIT
