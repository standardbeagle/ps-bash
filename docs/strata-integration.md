# Strata integration — `Format-Styled`

ps-bash consumes the [Strata](../../strata) selector engine to style object pipelines
with CSS and render them via Spectre.Console. This powers the `Format-Styled` cmdlet
(Phase 3 of the Strata plan: dogfood a real `Format-Styled` command).

## How the dependency is wired

Strata ([standardbeagle/strata](https://github.com/standardbeagle/strata)) is packaged as
**`StandardBeagle.Strata.*`** (the assemblies and C# namespaces stay `Strata.*`; only the package IDs carry the
prefix). The pinned version restores from nuget.org; a local feed (below) is needed only to build against an
unreleased Strata.

1. `src/Strata.props` pins `StrataPublishedVersion` (the nuget.org version) and
   turns `UseStrata` on. Bump the pin when a new Strata release ships. `-p:UseStrata=false` compiles the
   Strata-backed cmdlets (`Format-Styled`, `Show-Styled`, `gtui`, `avtui`) out; tests that need them then skip.
2. `src/PsBash.Cmdlets/PsBash.Cmdlets.csproj` references the packages at `$(StrataVersion)`:
   `StandardBeagle.Strata.Css`, `.Adapters.PSObject`, `.Properties.Styling`, `.Render.Spectre`,
   `.Layout.Yoga`, `.Interaction` (`Spectre.Console`, `Yoga.Net`, `System.Reactive` flow in transitively).
   The static `Format-Styled` renderer uses only the cascade (`Strata.Css` + `Properties.Styling`); Spectre and
   Yoga are used by the interactive viewers.
3. Shipping: `PsBash.Core` embeds `Strata.*.dll` and those three transitive DLLs beside
   `PsBash.Cmdlets.dll` (ModuleExtractor lays them down together); `publish.yml` stages the same set
   into the PSGallery module and fails if no `Strata.*.dll` is present.

### Hacking on Strata (local feed override)

Clone Strata beside the ps-bash checkout and pack it: `../strata/scripts/pack-local.sh` packs the same
`StandardBeagle.Strata.*` ids into `../strata/local-feed/` at a MinVer-stamped version. When that feed
holds a `StandardBeagle.Strata.Css.<version>.nupkg`, `src/Strata.props` uses that version instead of the pin
and adds the feed as a per-project restore source (`RestoreAdditionalProjectSources`; deliberately NOT in
`nuget.config`, where a missing local source is a hard NU1301). From a git worktree (e.g.
`.claude/worktrees/agent-X`) the feed is looked up beside the MAIN checkout named by the worktree's `.git` file.
`-p:StrataLocalFeed=` / `-p:StrataVersion=` override. Delete the feed to go back to the pinned release.

### Refreshing Strata after a change

```bash
( cd ../strata && ./scripts/pack-local.sh )   # repack into local-feed (MinVer-stamped)
dotnet nuget locals global-packages --clear    # only if the version was reused
./scripts/test.sh src/PsBash.Cmdlets.Tests --filter FormatStyled
```

MinVer stamps the same prerelease version until a new `v*` git tag lands in `../strata`,
so iterating on Strata internals reuses the version and NuGet may serve the cached copy.
Clear the global-packages cache (above) after a repack. Pack from an untagged commit: a pack at a
tagged commit has the same version as the (future) nuget.org release and shares its cache entry.

## Using `Format-Styled`

The user-facing guide is `site/src/content/docs/guides/styled-output.mdx`; the behaviour contract is
`docs/specs/styled-output.md`. In short:

```powershell
# Inline CSS (anything containing `{` or a newline is CSS, not a sheet name)
Get-Process | Format-Styled 'Process { color: cyan }' -Property Name,Id

# Tag rows with a class, then style the class
Get-ChildItem -File |
  Select-Object Name, Length, @{ n='class'; e={ if ($_.Length -gt 10000) { 'big' } } } |
  Format-Styled '.big { color: red; font-weight: bold }' -Property Name,Length
```

Parameters:

- `-Css` (position 0, optional; aliases `-Style`, `-Stylesheet`): inline CSS, a `.pcss`/`.css` file path
  (relative to the current location), or the name of a built-in / user sheet (`default`, `ls`, `ps`, `net`, ...).
  Omitted: the family sheet for the rows' kind when every row is one known kind, else `default`.
- `-InputObject` (pipeline): the objects to style. They stream: the first 256 rows fix the columns and widths, then
  each row is written as it arrives.
- `-Property`: columns, in order (a comma list or an array). Omitted: the type's default display set, else the union
  of the rows' properties (ps-bash's own records get a curated view; text records print as their lines).
- `-ClassProperty`: the property holding class labels (default `class`; space-separated string or string sequence).
- `-Table` / `-List`: force a layout. Auto is a table, or a property list when the whole input is one object.
- `-Color auto|always|never`: auto colours only at a terminal; `NO_COLOR`, `FORCE_COLOR` (0 = off) and
  `TERM=dumb` are honoured.
- `-Width N`: the line budget. Default `$COLUMNS`, else the terminal width, else unbounded (no truncation).

Selectors match each row by `Kind` (type name, namespace stripped), `#id` (the `Id`, else `Name`, property) and
`.class`. Output is one string per line (LF only), so `head`, `grep` and `wc -l` work on it. Control characters in
the data are replaced with `?`. A problem in a stylesheet is a warning, not silent: Strata drops the bad declaration or
rule and reports it, and ps-bash prints each report on stderr, named by sheet, line and column
(`Format-Styled: warning: stylesheet './x.pcss':3:3: Unknown property 'colr'`; inline CSS is `(inline)`), then renders
with the rest of the sheet, status 0 (`StyledSheet.Problems`). A sheet file that does not exist is an error (exit 1).

## Default and customizable stylesheets

`Format-Styled` ships built-in stylesheets, embedded in the cmdlet assembly:

| Name | For | Class hooks (project a `class`) |
|------|-----|---------------------------------|
| `default` | any pipeline (used when no stylesheet is given) | `.error .warn .ok .info .muted .bold .strike`; kinds `DirectoryInfo`, `FileInfo`, `Process` |
| `ls` | directory listings | `.dir .exe .symlink .archive .hidden` |
| `ps` | process listings | `.busy .stuck .idle` |

```powershell
Get-Process | Format-Styled              # built-in default
Get-Process | Format-Styled -Style ps    # built-in ps sheet
```

**Customize** by dropping a `.pcss` file (`.css` also loads) with the **same base name** into a user style dir.
Your rules are appended *after* the built-in, so later declarations win (the CSS cascade) —
retune one selector without recopying the whole sheet. Search order:

1. `$PSBASH_STYLE_PATH` — a directory, or a `PATH`-separated list of directories.
2. `~/.config/ps-bash/styles/`
3. `~/.psbash/styles/`

```powershell
# Make the default sheet paint processes green+bold, everything else unchanged:
New-Item ~/.config/ps-bash/styles -ItemType Directory -Force | Out-Null
'Process { color: green; font-weight: bold }' | Set-Content ~/.config/ps-bash/styles/default.pcss
Get-Process | Format-Styled              # now green+bold

# Or keep a project-local style dir:
$env:PSBASH_STYLE_PATH = "$PWD/.styles"
```

**Colors**: the 16 ANSI names (`black red green yellow blue magenta cyan white` + `bright*`, keeping their terminal
palette values), every CSS named colour (`orange`, `purple`, `rebeccapurple`, …, case-insensitive), `transparent`,
or `#rgb`/`#rgba`/`#rrggbb` hex.
Hex colours are written as truecolor when `COLORTERM`/`WT_SESSION` say so, as the nearest 256-colour index when
`TERM` contains `256color`, and as the nearest of the 16 otherwise.
**Properties** the static renderer applies: `color`, `background`, `font-weight: bold`, `font-style: italic`,
`text-decoration: underline | strikethrough`, `text-align: right`. Sibling, position and attribute selectors do not
match static cells (each cell is styled on its own).
