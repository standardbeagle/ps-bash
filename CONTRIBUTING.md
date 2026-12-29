# Contributing to ps-bash

Issues and pull requests are welcome. For a bug, include the bash input, what ps-bash printed
and its exit status, and what bash 5.2 prints for the same input. Check
[Known Issues & Differences](https://dev.standardbeagle.com/ps-bash/reference/known-issues/)
first; a deliberate difference is listed there with its reason.

## Layout

[CODE_MAP.md](CODE_MAP.md) maps the source: the transpiler (`src/PsBash.Transpiler`), the
host and interactive shell (`src/PsBash.Host`), the commands (`src/PsBash.Cmdlets`, one
`*Command.cs` per command) and the launcher (`src/PsBash.Shell`). The design specs are in
[`docs/specs/`](docs/specs/README.md). The emitter only maps a command name to its cmdlet
and forwards the arguments; flag parsing belongs in the cmdlet. [GLOSSARY.md](GLOSSARY.md) says what the project's words mean.

## Build and test

You need the .NET 10 SDK and PowerShell 7.4 or later.

```bash
dotnet build ps-bash.sln
dotnet test src/PsBash.Core.Tests
dotnet test src/PsBash.Differential.Tests --filter "FullyQualifiedName~Pipefail"   # compares output with real bash
```

Run one build or test command at a time. Two at once write the same `src/*/bin` folders
and corrupt each other's output. A build can also fail to replace DLLs that a still-running
`ps-bash-host` from your build holds open; stop that process and build again.

The maintainers run these commands through `tman`, a local job queue that serializes builds
and tests across checkouts. [AGENTS.md](AGENTS.md) holds those instructions; you do not need
`tman` to contribute.

No test ever starts a command that deletes, moves or overwrites on a root, a home folder, or a
variable that may be empty, not even to see it refused: the day the code it tests is wrong, the
test deletes the machine it runs on. Test the decision with strings, and run the command only on
a temp folder the test made itself. `NoTestTouchesARootGuardTests` checks this.

## Checks on a pull request

A push runs the quick checks, on Windows and Linux only. The long suites, and everything on macOS, run once: when a
maintainer sets the label `merge-ready`. Their result is the check `merge-gate`. Green checks without a `merge-gate` say
nothing about macOS.

A pull request that touches platform code gets a warning about this from `platform-note.yml`. To look at macOS before the
merge, start the workflow "Single Test (manual)" on the branch with platform `macos`. The label `mac` turns the warning off
once somebody has looked; it starts no job. What differs on macOS in tests is listed in
[`docs/specs/platform-dependencies.md`](docs/specs/platform-dependencies.md).

## Editing PsEmitter.cs

`src/PsBash.Transpiler/Parser/PsEmitter.cs` holds three raw `0x85` bytes, in two comment lines, that are not valid UTF-8. A
script that reads the file as text and writes it back changes them. Edit it as bytes and check that `git diff` shows only
your lines. `PsEmitterRawBytesGuardTests` counts the bytes.

## Documentation

The user documentation is the website, built from `site/src/content/docs/`. Run
`npm ci && npm run build` in `site/`. The build runs `scripts/lint-docs.mjs` first and checks
every in-site link and anchor afterwards. Output shown on a page must come from a real run.
For the getting-started, core-concepts, object-types and cookbook pages, and the hero listing,
`site/scripts/capture/` holds the fixture and commands behind each output block; run them on
Windows to refresh the output after a release (see its README). Numbers that several pages
repeat, such as download sizes and the host's idle timeout, live in `site/src/data/facts.json`,
and the lint rejects a page that writes one by hand.
