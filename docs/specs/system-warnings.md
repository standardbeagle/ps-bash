# System-setting warnings

A system setting that makes ps-bash work around something, or makes a command fail, gets a warning, also when the
workaround is complete. A workaround with no downside is the default behaviour, never an option. Ids, texts and the
off switch live in `Transpiler/SystemWarnings.cs`; warnings the launcher can tell from its own environment in
`Core/Runtime/StartupWarnings.cs`.

| Id | Setting | Default behaviour | Shown |
|---|---|---|---|
| `long-temp-path` | `TMPDIR` / `XDG_RUNTIME_DIR` / `TEMP` too long for the socket names | Automatic session names are shortened; when even those do not fit, the sockets go to `/tmp/ps-bash-<uid>` (Windows `%LOCALAPPDATA%\ps-bash`), modules and scratch files stay | Once per user (marker `~/.psbash/warned-long-temp-path`, under `PSBASH_HOME` when set), and by every `ps-bash host status` |
| `symlink-privilege` | Windows without Developer Mode, not elevated | None without a downside: a junction stores only absolute directory targets, a copy is not a link. The command fails as before | After the failed link, once per command |
| `windows-path-limit` | Windows' `MAX_PATH` | None: Windows refuses the long path itself. `cd`, `pushd`, `popd`, `env -C` fail with "File name too long" and move nothing; a program file fails with 126. Commands given a long path (`cat`, `cp`, `grep`) work | With each such failure, on the line after it |

- Form: `ps-bash: warning: TEXT (hide this warning: PSBASH_NO_WARN=ID)`, on stderr. It never changes an exit status.
- `PSBASH_NO_WARN`: `1`, `true`, `yes`, `on` or `all` hides every warning; otherwise a list of ids separated by `,`, `;` or blanks.
- A once-per-user warning whose marker cannot be written is not shown, so it cannot repeat on every command.
- Test harnesses set `PSBASH_NO_WARN=1`: the runner's own settings are not command output.
