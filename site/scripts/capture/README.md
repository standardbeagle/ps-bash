# Docs output capture

The output blocks on the pages below are real output, captured on Windows 11 with the current
PowerShell Gallery `PsBash` and the current `ps-bash` release. These scripts re-create each page's
fixture and run its commands again, so a page can be refreshed after a release.

| Script | Page |
|---|---|
| `pages/getting-started.ps1` | `getting-started.mdx` |
| `pages/index-hero.ps1` | `index.mdx` and `README.md` hero listing |
| `pages/core-concepts.ps1` | `core-concepts.mdx` (module blocks) |
| `pages/object-types.ps1` | `reference/object-types.mdx` |
| `pages/cookbook.ps1` | `guides/cookbook.mdx` |
| `pages/shell-blocks.ps1` | `ps-bash` shell blocks on `core-concepts.mdx` and `getting-started-shell.mdx` |
| `pages/git.ps1` | `commands/git.mdx` |
| `pages/file-listing.ps1` | `commands/file-listing.mdx` |
| `pages/compression.ps1` | `commands/compression.mdx` |
| `pages/processes-and-jobs.ps1` | `commands/processes-and-jobs.mdx` (output varies by machine) |
| `pages/system-and-environment.ps1` | `commands/system-and-environment.mdx` (output varies by machine) |

Run one on a Windows machine with PowerShell 7:

```powershell
pwsh -NoProfile -File site/scripts/capture/run.ps1 cookbook > cookbook.out
```

`header.ps1` saves the newest Gallery `PsBash` into `%TEMP%\psbash-doccap` and imports it from
there, so an installed PsBash is neither used nor changed. A page script that uses `$PsBashExe`
also gets `shell.ps1`, which downloads the newest Windows release zip into
`%TEMP%\psbash-doccap-shell` and checks it against the release's `.sha256` file. Each page builds
its fixture in a fresh folder under the temp directory and deletes it at the end. The
`getting-started`, `core-concepts` and `cookbook` scripts create that folder with the same line the page shows, so
the fixture a reader pastes is the one that was captured. `run.ps1` replaces
the account name with `you`, which is how the pages print it.

Then compare the output with the page and paste what changed. Timestamps always change; sizes and
hashes change only if the fixture does.

## Writing a page script

- Run each documented command as `. $CapRun 'command'`. It prints `PS> command` and the
  console output, and runs in the script's scope, so `$x = …` persists to the next line.
- Do not name a variable `$CapRun`, `$S` or `$__cmd`: PowerShell variable names ignore case,
  so `$s = stat x` would replace a runner named `$S`.
- Do not name a function `R`; it is PowerShell's alias for `Invoke-History`.
- `$CapRun` captures output written to the error stream only when the command writes it as a
  PowerShell error. For a command's stderr text, run it directly and look at `$LASTEXITCODE`.
- An assignment prints an empty line; drop it when pasting.
