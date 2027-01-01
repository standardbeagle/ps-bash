# Styled output — interactive Format-Styled

How ps-bash turns a pipeline of PowerShell objects into **styled, button-bearing,
expandable** output, and how a user opts that in as the default. Built on the Strata
selector/cascade engine (see [`strata-integration.md`](../strata-integration.md)).

## Goal

Three deliverables, in dependency order:

1. **Integrate latest Strata** — the `StandardBeagle.Strata.*` widgets release (Button /
   Dialog kinds, `z-index`, `:expanded` pseudo-class, the Terminal.Gui projection). *(done — P1)*
2. **Stylesheets that add buttons + detail expansion to common objects** — shared CSS for
   filesystem (`FileInfo`/`DirectoryInfo`), process/service, a generic PSObject fallback, and
   error records. One stylesheet drives **both** renderers (static Spectre, interactive
   Terminal.Gui), exactly as Strata's `procs.css` / `show-processes.css` pair demonstrates.
3. **Opt-in: Format-Styled as the default output** — a session/env switch that routes
   `Out-Default` through styled rendering. Off by default (no regression to golden/differential
   suites); on → interactive viewer when a real terminal is present, static ANSI otherwise.

## Two renderers, one cascade

```
objects ──► StyledRenderer (classify, sample, plan) ──► StyledSheet (Strata cascade, memoized) ──► SGR text lines  (Format-Styled)
objects ──► StyledNode tree (kind/class/:pseudo) ──► CSS cascade ──► SpectreProjection ──► repaint loop  (Show-Styled, a terminal)
                              ▲
              shared built-in stylesheets (fs / procsvc / object / error / net / git / av / …)
```

- **Static** (`Format-Styled`, `StyledRenderer.cs`): text LINES, one output record per line, LF only, streaming.
  The first 256 records decide the view (rows, columns, widths, numeric columns, sheet); later records are written
  as they arrive. Styles come from the Strata cascade run once per distinct (kind chain, classes) signature over a
  two-node tree (`StyledSheet`), so a 100k-row table cascades a handful of nodes. Layout (column widths, fitting,
  truncation with `…`, alignment) is ps-bash's own, measured with `TextWidth`; the Spectre projection and the
  Yoga pass are not used for static output.
- **Interactive** (`Show-Styled` at a terminal): unchanged — `StyledInteractiveSession` drives the Spectre repaint
  loop. **Not a terminal** (`-c`, a pipe, a file, CI, tests): `Show-Styled` passes its input objects through
  unchanged (`TuiList.WhyNotInteractive`), as `less` passes text through; the default formatter (or
  `PSBASH_DEFAULT_FORMAT`) then prints them. The old one-line "headless" summary is gone: it dropped the data.

### What a record becomes (Format-Styled)

| Record | Rendered as |
|---|---|
| a scalar (string, number, date, …) with no `BashText` | its text, one line |
| a ps-bash text record (`BashText`, kind with no family sheet and no `DefaultDisplayPropertySet`: `seq`, `grep`, `printf`, `ls -l`'s `total N`) | its lines, in place |
| a dictionary | one `Name`/`Value` row per key |
| `FileSystemInfo`, `LsEntry`, `StatEntry`, `FindEntry` | the curated `fs` view (tag + name, size + meter, modified) |
| `PsEntry` | the curated process view (PID, User, %CPU, MemMB (resident MB), Command; `.busy` over 50% CPU) |
| `DuEntry` | size + path |
| anything else | a table row: `-Property` (comma lists split), else `DefaultDisplayPropertySet`, else the UNION of the sampled rows' properties in first-seen order (`class` and `BashText` excluded) |

One object (and no `-Table`) is a property list; several are a table; `-List` / `-Table` force it. An entry whose
kind arrives after the view is decided (and does not fit it) is written as its own list block, never dropped.
Curated views apply unless `-Property` or `-List` is given; a named sheet only changes the colours.

### Sheet choice

No sheet named → the family sheet of the objects' kind when they are all one kind
(`StyledStyles.AutoStyleForKind`: fs, procsvc, error, net, git, av), else `default`. The structural sheet (`table` or
`list`) is parsed FIRST, then the chosen sheet, so the user's rules win a tie. Each source is parsed alone first so a
problem names its own sheet with a line and column counted in it (`stylesheet './x.pcss':3:3: …`, inline CSS
`(inline)`), one warning line per problem (`Format-Styled: warning: …`), and never quotes a built-in. A problem does
not stop the render: the dropped declaration or rule is left out and the status is 0. A sheet path resolves
against the current location (`Set-Location`, `cd`), not the process directory; a path-looking value that does not
exist is "No such file or directory". Errors (an unreadable or missing sheet): stderr + status 1; success, with or
without warnings, sets status 0.

Selectors that depend on a cell's position or siblings (`:first-child`, `+`, `~`) or on property values
(`[CPU > 50]`) do not match a static cell (styles are per signature). Project a `class` property instead.

### Terminal policy

| Question | Rule (`StyledColor`) |
|---|---|
| colour? | `-Color always|never` wins; then `FORCE_COLOR` (set and not `0`/`false` → on, `0` → off); `NO_COLOR` non-empty → off; `TERM=dumb` → off; else on only when stdout is a terminal |
| a terminal? | the LAST pipeline stage, and `PSBASH_PTY_ATTACHED` (the ps-bash REPL, as `ls`/`grep` decide) or an unredirected console (a PowerShell session) |
| colour depth | `COLORTERM=truecolor|24bit` or `WT_SESSION` → 24-bit; `TERM=*256color*` → 256; else the 16 ANSI colours, nearest match (`#88ccff` → bright cyan). A named colour always uses its 16-colour code. A colour no rule set is no SGR at all (the terminal's own foreground). |
| width | `-Width`; else `$COLUMNS`; else the terminal's width at a terminal; else no limit (nothing cut) |
| data text | control characters (C0, DEL, C1, ESC) print as `?`; tab/CR/LF in a cell is one space |
| line ends | one record per line, no CR (the host adds the platform's line end only at a terminal) |

Without colour the table header gets a dash rule, as `Format-Table` draws it.

**Why not Strata's Terminal.Gui projection:** it was built and verified to draw over a PTY, but
Terminal.Gui v2 (prealpha) drives the tty through its own input loop + native termios and leaves the
host's stdin dead on exit — no termios reset, subprocess isolation, or job-control reclaim recovered
it. The `Console.ReadKey` + Spectre loop shares the exact terminal path the line editor uses
(`browse`/`vim`), so it exits cleanly; it also drops the Terminal.Gui / System.Reactive native-dep
embedding entirely. (`StandardBeagle.Strata.Interaction` is still referenced — only for the
`command:` property descriptor so the stylesheets parse.)

## The TTY model

In the **interactive REPL (`ps-bash -i`)** the launcher spawns the host **attached to the real PTY
slave** as its stdio (the same path `browse` and `vim` use), so the host's `Console` *is* the
terminal — `Show-Styled` reads keys with `Console.ReadKey` directly, no launcher↔host handshake. In
the **non-interactive** modes (`-c`, stdin pipe, file, SDK) the host's stdio is IPC-piped, so
`Console.IsOutputRedirected` is true and `Show-Styled` passes its objects through instead.

So the mode split is automatic:

- **Interactive REPL** → host owns the PTY → `Show-Styled` runs the `ReadKey` repaint loop and
  exits cleanly (the shell stays responsive — verified by `ShowStyledPtyTests`, which navigates,
  quits, and round-trips an `echo` afterward).
- **`-c` / pipe / file / SDK** → redirected → `Show-Styled` passes the objects through; the styled *default*
  (`PSBASH_DEFAULT_FORMAT`, P3) renders them with `Format-Styled` (colour per the terminal policy above).

Windows ConPTY runtime verification is CI-gated (the POSIX PTY tests `Skip.If(Windows)`).

## Stylesheets (built-in, embedded)

`src/PsBash.Cmdlets/styles/*.css`, logical name `PsBash.Cmdlets.styles.<name>.css`. User overrides
of the same base name append after the built-in (cascade — later wins); search order in
`FormatStyledCommand.ResolveStylesheet`.

| Name | Objects | Classes / kinds | Buttons (`command:`) | Expansion |
|------|---------|-----------------|----------------------|-----------|
| `fs` | `FileInfo`, `DirectoryInfo` | `.dir .exe .symlink .hidden .large` | `open`, `cd` | size/dates/attrs/acl |
| `procsvc` | `Process`, `Service` | `.busy .idle .stopped .running` | `stop`, `restart` | path/memory/threads/status |
| `object` | any `PSObject` (fallback) | — | `copy`, `inspect` | full property list |
| `error` | `ErrorRecord` | `.error .warn` | `dismiss` | stack / invocation / category |

Each sheet defines kind + `.class` colour rules, `:focused` (full-screen focus cursor), `:expanded`
detail styling, `Button` chrome, and the `command:` key bindings (`navigate-*`, `toggle-expand`,
the per-family actions). The colour/`.class`/`Button` rules also apply under the static Spectre
projection; `:focused` and `command:` are inert there (no input loop) but harmless.

## Opt-in default (P3)

`FlushFormatBuffer` in `SdkWorker.Output.cs` (the point where buffered native PSObjects would be handed to
`Out-String`) reads `$env:PSBASH_DEFAULT_FORMAT` at each flush:

| Value | Object output rendered by | Notes |
|-------|---------------------------|-------|
| (unset / other) | PowerShell `Out-String` (stock) | golden/differential suites untouched |
| `styled` | `Format-Styled` (styled lines) | works in every mode (`-c`, pipe, file, REPL); colour only at a terminal unless `FORCE_COLOR` |
| `interactive` | `Show-Styled` (full-screen viewer) **when a TTY is present**, else `Format-Styled` | REPL only; redirected → degrades to the static string, never a blocking UI |

Read from the host's PROCESS environment at each flush (not when the invocation starts): set it before starting
ps-bash, or with `export` (also earlier in the same command line, test
`SdkWorkerStyledDefaultTests.ExecuteAsync_StyledDefaultSetByTheScript_AppliesToItsOwnOutput`); a prefix assignment (`PSBASH_DEFAULT_FORMAT=styled cmd`) is restored before the output is formatted
and does nothing. Only PowerShell *object* output is affected — ps-bash's own `Invoke-Bash*` BashText fast-path streams
unchanged. Each path falls back to stock formatting on failure (data preserved). `interactive` only
fires at end-of-pipeline (runspace free), so a full-screen viewer never interrupts interleaved text.

## Status

All on branch `feat/strata-interactive-styled`.

- **P1** Strata integration — **done**. `StandardBeagle.Strata.*` @ `0.1.0-alpha.1.2`, FormatStyled 11/11.
- **P2** stylesheets (`fs`/`procsvc`/`object`/`error`) + `command:` descriptor in the static path —
  **done**. 4 theory cases parse+render green (15/15).
- **P3** opt-in `PSBASH_DEFAULT_FORMAT=styled` at the SdkWorker flush point — **done**. Native
  PSObject output styled with ANSI when on, stock formatting when off; SdkWorker suite 18/18.
- **P4** interactive `Show-Styled` viewer — **landed + verified over a real PTY, exits clean**. The
  cmdlet, the mutable node model (`StyledNode`), the shared resolver (`StyledStyles`, which
  `Format-Styled` delegates to), and the `Console.ReadKey` + Spectre repaint loop
  (`StyledInteractiveSession`) build the `Surface → (Row | Detail)*` tree, cascade it, and repaint on
  each keystroke. `ShowStyledPtyTests` drives `seq 1 5 | Show-Styled` through `ps-bash -i` under a real
  pseudo-terminal: the viewer renders, navigates, quits, and the shell round-trips an `echo`
  afterward (clean exit). Headless path unit-tested (3/3). The Terminal.Gui projection was built,
  verified to draw over a PTY, then **removed** (post-exit stdin death — see above), along with its
  native-dep embedding and the subprocess-isolation experiment.
- **P5a** route the styled *default* to the interactive viewer in the REPL — **done**.
  `PSBASH_DEFAULT_FORMAT=interactive` hands buffered object output to `Show-Styled` (TTY-gated);
  `InteractiveDefault_RoutesObjectOutputIntoViewer` drives it under a real PTY (no explicit
  `| Show-Styled`) and confirms clean exit.
- **P5b** **ping / tracert** styled sources — **done**. `Invoke-BashPing` (managed ICMP) and
  `Invoke-BashTraceroute` (native binary, managed TTL fallback) emit `PsBash.PingReply` /
  `PsBash.TraceHop` objects — a native-style `BashText` line plus a latency `class` — so `ping host`
  reads like the real tool, `ping host | Show-Styled` (auto `net` sheet) is the navigable styled
  viewer, and `PSBASH_DEFAULT_FORMAT=interactive` opens it automatically. Mapped in the emitter
  (`ping`/`tracert`/`traceroute`); aliased in psm1. Tests: `InvokeBashPingCommandTests` 3/3.
