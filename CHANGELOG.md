# PsBash Release Notes Archive

Full, detailed release notes for every version. The module manifest
(`src/PsBash.Module/PsBash.psd1`) carries only condensed one-line summaries of
the most recent releases to stay under the PSGallery ReleaseNotes size cap; this
file is the complete history. See also the GitHub releases:
https://github.com/standardbeagle/ps-bash/releases

## Unreleased

**A busy host is not killed because the ps-bash that started it was.** If a `ps-bash` was killed while its host was starting, a later
`ps-bash` of another version could take that host for one that never came up, when it was only slow to answer, and end it along with the
command on it. ps-bash now sees that the host did start and uses another one while it is busy.

**A command no longer goes to another build's host that was just starting.** ps-bash waited for such a host and then used it without checking
its build. This could happen right after a rebuild of the same version. The host is now replaced if it is idle, and left alone if it is busy.

**A command that times out no longer ends the host under another command.** With `PSBASH_TIMEOUT` set, a command that timed out on an
overloaded machine could end the shared host, and a command that somebody else ran on it stopped with exit 125. ps-bash now ends a host
only when it gives no answer for 10 seconds and does no work in that time. With a host that really hangs, the exit 124 comes 10 to 40
seconds later than before.

**`while read` treats a last line without a newline as bash does.** `while read l; do ...; done < f` ran its body for such a line, and the
variable was empty after the loop. The body no longer runs for it, and the variable holds it. A script that needs the body to run for
that line uses `while read l || [ -n "$l" ]`, as in bash.

**A nested shell that uses `exec` for a redirection keeps its caller's descriptors.** `exec 3>f; bash -c 'echo n >&3; exec 3>g'` said
`3: Bad file descriptor` and left `f` empty. A nested shell with `trap`, `kill`, `umask` or `exec cmd` in its text still does not get
descriptors 3 and up.

**A failed `cd` in module mode is a failure.** After `Import-Module PsBash`, `cd nope && rm x` went on and removed `x` from the folder it was
still in. It now prints `cd: nope: No such file or directory` and sets the status to 1 and `$?` to false, as `cd` in ps-bash does.

**A host says which build it is.** Its health answer left the build out, so ps-bash could send a command to a running host of another build
when that host had no metadata file. After this update each host of an earlier build is replaced once it is idle; one that runs a command
finishes it first. `ps-bash` and the `ps-bash-host` beside it must be of one build: a mixed pair no longer runs commands. With
`PSBASH_PER_INVOCATION=1` the message says so at once; otherwise the start fails after the startup timeout.

**A command that moved to another host is no longer ended by the first one.** When the session's host was busy and the command ran on
another host, the end of the first host could end the command with `host process exited` and status 125. If the host that ran the command
ended, ps-bash could miss it and wait on.

**An old host that does not answer a shutdown is left alone.** After an update, ps-bash asks an idle host of the old version to shut down.
If that host did not answer, ps-bash killed it a few seconds later, along with any command that had started on it in the meantime (exit
125). It now uses another host and leaves the old one running. `ps-bash host drain` tries such a host again until its deadline, then
reports it as `unresponsive` and no longer as `retired`.

## v0.15.19

**An install for all users on Windows.** `install.ps1 -AllUsers`, run as administrator, installs ps-bash under Program Files and adds it to
the `PATH` of all users. Use it if you run ps-bash as administrator. The default install stays as it is, in your own folder.

**ps-bash started as administrator on Windows keeps its module files under Program Files.** They are in `%ProgramFiles%\ps-bash-modules`. It
keeps no cache of transpiled scripts and no index of module commands on disk, so its first unknown command is slower. Nothing changes for
ps-bash started normally, or on Linux and macOS.

**Compact output keeps what a command was asked for.** This concerns the opt-in `--compact-output`. A success now keeps every line, except
progress and similar lines that a filter for that program knows; it used to be cut to a head and a tail. A failure never loses its error
text. The header line and the `[out]` and `[err]` marks are gone, and a result that would not be shorter is printed as it was. If you read
those marks in a script, change it.

**A group or pipeline is judged by its own status.** `cat nofile 2>/dev/null | head -5 || echo X` printed `X`, and so did a group, loop, `if`
or `case` that ends in such a pipeline. The status is that of the last stage, as in bash.

**`read` and `while read` split a line the same way.** The loop ignored backslashes without `-r`, and an `IFS` that was not a literal word.
`local IFS=,` had no effect, and `local IFS; IFS=,` changed the caller's. NUL bytes in the input are skipped, as in bash.

**A loop around `ps-bash -c` keeps its list.** `while read -r f; do ps-bash -c 'read x <<< q'; done < list` ended after one round. ps-bash
now takes its stdin only when a command reads it, or a program is started that could. Such a command still takes all of it: give it
`< /dev/null`.

**More scripts parse.** `for s in todo doing done` with reserved words, `{`, `}` or `!` in the list, a quoted parenthesis inside
`$(( $(grep -c '(' f) - 1 ))`, and `true && P="a ( b"` were refused.

**`head`, `tail`, `sort` and `uniq` read `<( )` as a file.** They took the producer's lines for file names.

**A child's errors go where the redirect says.** `... | xargs grep x 2>/dev/null` still printed them, and `2>f` left `f` empty. The same held for
the programs `find` starts.

**`sed` works through its commands as GNU sed does.** A range was worked out from the unchanged input lines, so an earlier `s` or `d` did not
change where it began. `addr,+N` and `addr,~N` work. `D`, `N`, `q` and the hold space with `-s` and `-i` follow GNU. Text after a one-letter
command is an error.

**`awk` reads `RS`, `ARGV`, `ARGC` and `var=value` operands.** They were ignored or taken for files. `nextfile` goes to the next file, output
without a final newline gets none, and `RS="\r\n"` cuts input with Windows line ends.

**`ls` shows a link as a link, with its target.** `ls -l` showed a link to a folder as that folder. `link/` and `.` are the folder itself. `ls`
shows a folder's real size and follows `LC_ALL`.

**A command that is given a folder to read says `Is a directory`.**

**Smaller:** `rg` and `paste -s` with an empty pipe read that pipe; `rg` searched the folder. `fold` counts bytes and gives a tab its width, `grep -c x DIR`
shows its count, and `find -printf` shows times to the last digit.

## v0.15.18

0.15.16 and 0.15.17 were tagged but never published; their changes are the ones listed here.

**ps-bash follows the computer's script policy.** Where AppLocker or App Control limits PowerShell on Windows, ps-bash does not run: a
command ends with the reason and status 126, and `Import-Module PsBash` stops with the reason. The same holds in a PowerShell session
that is limited in another way. ps-bash needs full PowerShell, and running half of a script would be worse than running none of it. Under
a policy that only audits, and without a policy, nothing changes.

**On Windows, a shared host is kept per user and per rights.** ps-bash started as administrator and ps-bash started normally now each have
a host of their own, also under the same `PSBASH_SESSION`. With an explicit `PSBASH_IPC_ENDPOINT` that belongs to a host with other rights,
ps-bash stops with status 125 and says so. The files of an administrator's ps-bash are in `%TEMP%\psb-admin`.

**With `PSBASH_PTY=1` on Linux and macOS, a signal sent to ps-bash is passed on to its own shell only.** This concerns the opt-in
terminal mode and a `SIGINT` or `SIGTSTP` sent to the ps-bash process, for example with `kill`; a typed Ctrl-C or Ctrl-Z takes another
way there. In the instant in which ps-bash was starting, a `SIGTSTP` went to ps-bash's own process group instead, which could include
the program that had started it. After the shell had ended, the signal went to its old process number, which may already belong to
another program. Both were found by reading the code; earlier versions have them too.

**With `PSBASH_PTY=1` on Linux and macOS, ps-bash ends after `exit`.** In this opt-in terminal mode the shell ended, but ps-bash itself
never returned, because it kept its own terminal open and waited for that terminal's output to end. If a program the shell started still
holds the terminal, ps-bash waits two seconds for the last output and then returns.

**Files and pipes keep their bytes.** ps-bash removed the carriage return before line ends when it wrote text to a file, `sed -i` included,
and changed the binary output of programs. `cat`, `head`, `tail`, `sort`, `sed`, `sed -i`, `grep` and `prog > f`, `prog | tee f` and
`prog | prog2` now write what bash writes. Still different: `$(prog)` and `prog | while read` leave out the carriage return of a line end,
and so does the redirected output of a function or of `bash -c` that runs a program. On Linux and macOS a variable now keeps a byte that is
not valid UTF-8.

**A script reaches the shared host exactly.** This concerns a script text or input with a carriage return, a line `<<<END>>>`, a first line
that looks like a header, or a line over 1 MB.

**`rm`, `cp`, `mv` and `grep` treat links as GNU does.** `rm` removes a link itself; when that fails, it says so and leaves the target alone.
`cp` and `mv` handle `dir/.` and `link/.`. `grep -r` and `rg` pass over links and pipes they meet; `grep -R` follows links and ends at a loop.

**`xargs` and here-documents.** An unmatched quote in the input of `xargs` is an error; it changed the items. When the reader of `xargs`,
`less` or `time` stops early, the script goes on. In a here-document without a quoted delimiter, a backslash at a line end joins the lines.

**One arithmetic for every place.** Slices, subscripts, `unset`, `declare -i` and nested `$(( ))` are calculated the same way. An arithmetic
error ends the command, as in bash.

**Words are split as in bash.** This concerns the end of `${...}`, nested and stepped sequences such as `{x,{1..10..3}}`, `~` after a `:` in an
assignment, and `~user` on Linux and macOS.

**One pattern compiler for every place.** `case`, `[[ == ]]`, `${x#...}`, `${x/.../...}` and file names now read brackets, `+(...)` and quoted
characters by the same rules. `[[ s =~ re ]]` takes the longest match on the left, as bash does. No pattern makes ps-bash hang.

**A word is expanded in one pass.** With `x='a b'`, the words `$x$x`, `$x*` and `"$@"$x` are split as in bash; they stayed one word. Every
quoted `*` form, such as `"${*:2}"` and `"${a[*]:1}"`, joins with the first character of `IFS`. `"${z[@]}"` of an unset array is no word at all.
A quoted word keeps its value, whatever characters are in it.

**`exec > file` holds until the script changes it.** In a function, a loop, an `if` or sourced text it ended with that part. File descriptors are
kept in one table, so `exec 5>&1; exec >log; exec >&5` restores the output, and `3>&1 1>&2 2>&3` swaps the two. A command's redirects are made
from left to right; when one fails, the command does not run, and the message goes where standard error points at that moment.

**`cat` and `grep` refuse to read the file they are writing.** They read it without an end. `echo` to a closed output is an error, status 1.

**`set -e` ends a script where bash ends it.** Whether a failure counts is decided once after each command. A redirect that cannot be opened
counts too, for every kind of command.

**Commands in a group, their programs and their jobs read one input.** Each goes on where the one before it stopped, also when a background
job is among them.

**`nohup command &` is a job of the shell.** `jobs`, `wait`, `kill %1` and `$!` know it.

**`mapfile`, `unset -v` and `trap -p` refuse wrong options and names.** They ignored some of them.

**An associative array that is local to a function ends with it.** After `f() { local -A u; }`, `u=(y z)` in any later function stored one
pair, `y` with the value `z`, instead of two elements, with no error.

**`unset` of a function's own array leaves the shell's array alone while `set -x` is on.** `f() { local -a a=(x); unset a; }` showed the
shell's `a` afterwards, and a second `unset a` removed it.

**An array unset in a function has no elements.** After `local -a u=(1); unset u`, `"${u[@]}"` still gave a command one empty argument, and
`${u[*]-word}` was empty instead of `word`.

**For embedding hosts:** a host that runs several sessions in one process can keep each session's variables itself (`IShellVariables`,
`ShellVariablesSession.Attach`).

## v0.15.15

**Quoted text beside a variable is text.** `"$x"$e` with `x='a[b]'` was taken for a pattern and gave the file `ab`; `'*'$e` and `{'*',c}`
gave every file in the folder. Only unquoted text and the value of an unquoted variable are a pattern now, as in bash.

**A quoted `~/x` and a name such as `Temp:x` are file names.** `cat '~/x'` read the file in your home folder, and `cat Temp:x` read `/tmp/x`.
In a bash script they now mean the file of that name, as in bash. On Windows `C:/x` is still the drive. A ps-bash command that you call
from PowerShell yourself still reads both the way PowerShell does. `[ -e 'q[b]' ]` no longer says yes for a file `qb`, and `pushd 'd[1]'`
no longer enters `d1`.
On Windows, which keeps the `:` for hidden streams, a command that would create `Temp:x` stops with an error instead of hiding the text in one.

**A file named like an option can be read with `<`.** `cat < -n` and `x=$(< -n)` failed. A name that begins with `-` is only a name there.

**The host log says when a host could not write its own file.** ps-bash's shared host writes a small file with its process id, by which
`ps-bash host list` and `kill` find it. When that failed, the host kept working and nothing told you why it was missing. It still keeps
working, and the host log now has a line `host metadata not written` with the path and the error.

**A partly quoted name works in tests and `case`.** `[ -f ./"$name" ]` said no although the file was there, and `[ a'b'c = abc ]` and
`case a'b'c in abc)` did not match. The quote marks were taken for part of the name.

**In `[[ $x =~ ... ]]`, a backslash before a letter, digit or `_` only quotes it, as in bash.** `[[ $x =~ \d ]]` now looks for the letter `d`; it
used to look for a digit. If you relied on `\d`, `\s` or `\w` there, write `[0-9]`, `[[:space:]]` or `[[:alnum:]_]`.

## v0.15.14

**On Windows, `/tmp` can no longer be the root of the drive.** `/tmp` was put together from `TEMP` each time it was used. With `TEMP`
missing, empty or `C:\`, `/tmp/x` was therefore `C:\x`, so `rm -rf /tmp/x` could remove a folder in the root. It is now the first of
these that is a full path and not the root of a drive: `TEMP`, `TMP`, then your account's own temporary folder. Without any of them the
command stops with `/tmp: no folder for temporary files`. Earlier versions have this fault; 0.15.13 was checked. **Until you have
updated, don't empty or unset `TEMP`**, and check it before you use `/tmp`: `[ -d "$TEMP" ]`.

**On Windows, `/tmp` stays where it is while a command runs.** `export TEMP=...`, `TEMP=` or `unset TEMP` in a script moved it from one
line to the next. It is now fixed when the command starts, as in Git Bash. The programs a script starts still get the `TEMP` it set.
Git Bash asks `TMP` before `TEMP`; ps-bash asks `TEMP` first, as it always has. `/tmp` is now always spelled with long folder names,
also when `TEMP` holds a short one such as `RUNNER~1`. With such a `TEMP`, `dirs` now shortens a `HOME`
below `/tmp` to `~`, as bash does.

**`mktemp` and `<( )` use the caller's temporary folder.** They used the folder of whoever had called ps-bash's shared host first. An
empty or relative `TMPDIR` is now passed over for `/tmp` on Linux and macOS. It used to put scratch files in the folder you were in.

**ps-bash starts without `TEMP`, `TMP` and `USERPROFILE` on Windows.** The first call hung or failed with "Access to the path ... is
denied".

**`~` is your own home folder, or an error.** With an empty `HOME`, or on Windows a `USERPROFILE` that is no full path, `~/x` could be `/x`,
a folder below the current one or an earlier caller's home. It is now the home folder of your account, and an error when that is not known.
`~+/x` stays as typed when `PWD` is unset, as in bash. It used to become `/x`. At the prompt,
`source ~/file` after `HOME=...` reads the file in the new home. It took one of that name in the old home first.

**On Windows, a `HOME` that is no full path no longer puts a history file on the current drive.** `HOME=/home/x` gives no history file
now. A folder below `/tmp` still does.

**Settings paths must be absolute, or are made so once.** A relative `PSBASH_TRACE` or `PSBASH_HOST_LOG` named another file in each
folder a command moved to. Such a path now counts from the folder ps-bash was started in. A `PSBASH_HOME` that is not absolute is
passed over for the default folder.

**The install scripts stop when a folder they need is not set.** Without a usable temporary folder, `LOCALAPPDATA` or `HOME` they now
end with an error that names the variable.

**`rm` protects both home folders.** It refuses the folder `HOME` names now and the home folder of your account. It used to know only
one of them when the two differ. On Windows a script that points `HOME` at its own temporary folder and then removes that folder
(`HOME=$d; ...; rm -rf "$d"`) is therefore refused now, as it already was on Linux and macOS. Use a folder inside it as the home:
`mkdir "$d/home"; HOME=$d/home; ...; rm -rf "$d"`.

**Inside a folder whose name holds a backslash, commands no longer work in the folder before it (Linux, macOS).** After `cd 'a\b'`,
`pwd` named `a\b`, but PowerShell's location cannot enter such a folder and stayed where it was, and most commands went by it. So
`cd 'a\b' && rm notes` removed `notes` in the folder you came from. Confirmed in 0.15.7 and 0.15.13 on Linux and macOS:

- Deleting, moving and overwriting: `rm`, `rmdir`, `mv`, `cp`, `install`, `ln -f`, `sed -i`, `gzip`, `tee`, `sort -o`, `uniq IN OUT`,
  `find -delete`, `find -exec rm`, `xargs rm`, awk's `print >`, sed's `w`, `exec N>`, and every program (`/bin/rm`, `sh -c 'echo > f'`),
  also in a subshell, a job, `bash -c`, `nohup` and `env`.
- Creating: `touch`, `mkdir`, `mktemp`, `ln -s`, `split`, `tar`, `git init`; `chmod` changed the mode there.
- Reading: `cat`, `ls`, `grep`, `head`, `tail`, `sort`, `sed`, `awk`, `find`, `< f`, `$(< f)`, globs, `. ./script`, `./prog`.
- `[ -e f ]`, `[[ -f f ]]`, `stat`, `wc -c < f` and `du` did not find a file that was there.

A plain `>` or `>>` wrote to the right folder. `bash -c 'echo x > f'` did not in 0.15.7. Windows isn't affected: `\` separates there.
For earlier versions: use full paths in such a folder.

In such a folder `pwd -P`, `realpath` and `readlink -f` now name it `a\b`, not `a/b`, and `cd` by a path with `..` that ends in such a
folder is no longer refused.

**When the folder a script stands in is removed or renamed, later commands report an error instead of working in another folder.** After
`( cd /other; rmdir "$dir" )`, for example, a relative name in the script itself meant one in `/other`, with status 0. Seen in 0.15.7 and
0.15.13 on Linux, macOS and Windows. The script now stays in the folder that is gone: `pwd` and `$PWD` name it, relative names fail, and
`cd` to a full path leads out of it. Two things are stricter than bash:

- After a rename, relative names fail. bash follows the renamed folder.
- A program (`git`, `/bin/ls`) started from such a folder can be refused with status 126, `the current folder is gone`. bash starts it.
  Commands inside awk, sed's `e` command and `bash -l` are always refused there; `sed -i` then leaves the file as it was.

A script that stops for this reason needs a `cd` to a full path before the next command: `cd /; rm -rf "$tmp"; git -C "$repo" status`.

**`sed -i.bak` makes its backup when the edit is done**, as GNU sed does. An edit that stopped with an error left a backup, or replaced
an earlier one.

**A name with a colon (`a:b`) is a file in the current folder (Linux, macOS).** Some commands looked it up in the folder of the shared
host's process, which another shell may have moved.

**On macOS, closing a terminal no longer hangs.** When a program outlived the interactive shell that had started it, `ps-bash` could wait
forever while it closed the terminal. Seen in 0.15.7 in our tests; 0.15.13 was not checked.

**`history` keeps listing new commands after `( ... )` in a terminal that embeds ps-bash.** Such a terminal can give ps-bash its own
history list. The first subshell replaced that list with a copy, so `history` stopped at the commands before it. The terminal's list now
stays in place, and what the subshell did to the history is still undone. `( history -w file )` no longer makes a later `history -a`
skip the commands before the subshell.

**Differs from bash:** `pushd` from a folder whose name holds a backslash is refused with status 1 and moves nothing (`pushd` into one
works).

**The launch order of background jobs is tested by turn, not by clock.** Jobs start as before. A test failed on macOS because it compared
the times that two jobs' first commands read, and those can swap by a fraction of a millisecond. ps-bash gives jobs their turns in launch
order; the first commands of two jobs started right after each other can still run in either order.

## v0.15.13

0.15.12 was tagged but never published; its changes, listed below, are new in this release too.

**Without `HOME`, `~` was another caller's home folder.** When ps-bash was started without `HOME` (`env -i`, a service, a container),
its shared host used the `HOME` of whoever had called it before, or none at all: `env -u HOME ps-bash -c 'echo ~/x'` printed the
earlier caller's `~/x`, or `/x`. So `rm -rf ~/x` could remove another folder than the one meant. 0.15.7 to 0.15.10 do this in every
call checked on Linux. It is now your own home folder, as in bash. **Update from 0.15.10 or earlier**, and set `HOME` until you have.
In 0.15.7, `~` in a background job (`echo ~/x &`) could be another caller's even with `HOME` set, when two callers of one user had
different `HOME`s; there, write the path in full.

**One caller's `HOME` and `TMPDIR` no longer reach the next caller.** The shared host opens its next sessions ahead of time and gave
them the folders of the command that ran at that moment. After a few commands with a `HOME` that can't be created, everybody's commands
failed with "worker failure"; after some with a `TMPDIR` that doesn't exist, a later command printed "The specified drive root … does
not exist". A script that set `TMPDIR` to such a folder itself could see that message too. Earlier versions do this too; 0.15.7 was checked.

**`cd my\ dir` enters the folder.** When a name began without quotes and had a quoted or escaped part (`cd my\ dir`, `cd ./'my dir'`,
`cd a"b"`), `cd` stayed where it was and still reported success. So `cd my\ dir && rm -rf *` ran the `rm` in the folder you were in, and
`set -e` didn't stop the script. PowerShell also ran the name as a command: a program of that name started, and `cd` took its output for the folder. Versions up to
0.15.10 do this; 0.15.7 was checked. `cd 'my dir'`, `cd "$dir"` and `cd ./"$dir"` were right.

For earlier versions: put the whole name in quotes, `cd 'my dir'` or `cd "my dir"`, also after `./`: `cd './my dir'`.

**`cd` never reports success without having moved.** When its target comes out empty, for whatever reason, it now says
`cd: null directory` with status 1, as bash 5.3 does for `cd ''` and `cd "$unset"`. bash 5.2 stays in the folder with status 0 there.
Bash goes to the home folder for an unquoted `cd $unset`; ps-bash reports the error for that too.

## v0.15.12 (never published)

**On Windows, `\\*` no longer lists the root of the drive.** A word that begins with a literal backslash was read as a path from
the root of the current drive. So `rm -rf $dir\\*` with an empty `dir` got the name of everything there, where bash passes the text
`\*`. The fault came with 0.14.3; 0.15.7 was checked. A backslash now separates only after a name or a drive letter
(`dir\\*`, `C:\\dir\\*`); one that begins a name stays text, as in bash. This holds for every command, `for` lists, arrays,
`set --`, redirect targets and `eval`. `\\\\server\\share\\*` stays text too.

**Words a script passes on reach a program unchanged.** On Linux and macOS, ps-bash's words to external programs were expanded a
second time, by PowerShell, which also reads a backslash as a slash. So `sudo rm -rf $dir\\*` with an empty `dir` gave `rm` the name of everything in
the root, `git rm -- "$@"` with an argument `*` the name of every file, and `~` became the home directory. Earlier versions do this
too; 0.15.7 was checked. This covers `prog "$@"`, `prog "${a[@]}"`, `prog $v`, `prog *` with a file whose own name is a pattern, a
program named by a variable, and `xargs`, `find -exec`, `command` and `time` in front of a program. A program whose own name is
written as a pattern (`/usr/bin/print?`) still gets such words expanded twice.

**On Windows, `rm` and `mv` refuse a drive root in every spelling.** `C:`, `C:.` and `C:..` are the current folder of that drive and
its parent: `rm -rf C:` could remove that folder, and is now refused like `rm -rf .`. The device names of a volume
(`\\?\GLOBALROOT\Device\…`) and `\\` count as the root too. `mv` refuses a root as its source before it copies anything. `C:foo`
stays an ordinary name.

**A program in a background job keeps its output on Linux and macOS** when it is done before it has read its input:
`{ seq 20000 | prog; } &` could print nothing.

**Nested shells and background jobs start as children of their own shell.** Since 0.15.8, `sh -c` and `bash -c` could see the `HOME` of
an earlier call to the same host, and `shopt` options that another nested shell had set. `~` in a background job could be an earlier
caller's in 0.15.7 too. Each now gets its own caller's `HOME`; a job gets its shell's options, a nested shell the defaults.

**`HOME` and `~`.**

- A `HOME` set in a subshell ends with it: `(HOME=/x); echo ~` printed `/x`.
- `~user` is that user's home folder on Linux and macOS. It stayed text.
- Commands run when `HOME` can't be created. The host used to end with an error.

**`export SHELLOPTS` passes the options on as they are now**, also from a nested shell, and `bash -c - 'cmd'` runs `cmd`. Both were
wrong since 0.15.8.

**macOS: Ctrl+C reaches the shell** of a `ps-bash session` terminal, and with `PSBASH_PTY=1`.

**Known issues.** Earlier versions do the same.

- **Quoted text beside an unquoted variable** still counts as a pattern: with `f='photo[1]'` and `ext=.jpg`, `rm "$f"$ext` gets
  `photo1.jpg` when that file exists. Quote the whole word: `"$f$ext"`. The same happens inside braces: `rm {'*',c}` gets every file in
  the folder. Write the words out: `'*' c`.
- **`[ ]` and `[[ ]]` count a quoted name as a pattern too**, `./q[b]` as well: `[ -e 'q[b]' ]` and `[ -f '*' ]` can say a file is there when
  only another one is. `test -e 'q[b]'` and `test -f '*'` take the name as it stands.
- **A name that begins with `~`**: ps-bash's own commands read a quoted `'~/build'` as `build` in the home folder. Write `"./~/build"` for
  the folder called `~`, and `"$HOME/build"` for the one in the home folder.
- **`~` and `$HOME` don't follow `HOME`** after `read HOME`, `local HOME=/x`, `unset HOME` or `HOME=/x somefunction`. Write `HOME=/x` or
  `export HOME=/x` on a line of its own.
- **`rm -r link`**: when the link itself can't be removed, for example in a read-only folder, ps-bash empties the folder it points to.
  Check with `ls -ld` that you may write to the folder that holds the link, or use a real bash.
- **A program that ends before it has read all of its piped input** can lose its output, and its status can read 0, on Linux and macOS.
- **Line ends and binary data**: ps-bash removes the carriage return before line ends when it writes text to a file, `sed -i` included,
  and changes binary output of programs. Use `cp`, a program's own output option (`curl -o`, `git archive -o`), or a real bash for files
  with Windows line ends or binary data.
- **Text that isn't valid UTF-8** is changed on Linux and macOS when it is kept in a variable: a Latin-1 file read with `$(cat file)` and
  written back is damaged. Copy such files with `cp`.
- **Array names that differ only in case** are one array, on Windows plain variables too: after `files=(a b)` and `FILES=(c)`,
  `rm "${files[@]}"` gets `c`. Give such variables different names.

This version also brings everything below, which was prepared as v0.15.11 and never published.

**One bash word is always one argument.** Several words became two arguments, so a command could act on a name the script
never wrote:

- `{}` glued to text: `xargs -I{} rm -rf {}/build` ran `rm -rf x /build`, and `find -exec cp {} {}.bak \;` gave `cp` three names.
- A no-break space (or another blank only PowerShell knows) in a name: a command got the two
  halves as two names.
- `"$dir"é/x` read a variable called `diré` and became `/x`; `~-/x` with no `OLDPWD` became `/x`; `~{}`, `!{`, `!#x`.
- `--rcfile=<(cmd)`, `-x.y`, `-x[y` and `-j$((n))` to a program; `\*` and `\~` to a program were expanded.
- A here-document delimiter that is no plain name: with `<<!` the body lines ran as commands, and `<<{}.end` failed.

About 3,700 joined words are now compared with bash's own answers in the test suite.

**A deleting or overwriting command is never run on a word that was cut.** When ps-bash finds that a word of `rm`, `mv`, `cp`,
`git`, `chmod`, `tar`, `tee`, `sed -i`, `find -delete`, `xargs rm` … or of a command named by a variable did not stay one
argument, it prints why and returns 2 instead of running it. No known command line meets this check.

**`!rm x` without a blank no longer runs `rm`.** As in bash it names a command called `!rm` (not found, 127); only a `!` of its own
negates.

**`rg` and `grep -r` allocate far less.** Files that cannot match are ruled out from their bytes, before a string is made per
line. Small files in memory are decoded into pooled buffers, for every command that reads lines.

**Faster tree searches, and `--no-index`.** `rg` and `grep -r` list directories and read files on several threads, open each
file once instead of two or three times, and on Windows take sizes and times from the directory listing. NTFS can update
that listing late: while another program keeps a file open, or changed it through another hard link, a repeated search can
miss the latest change. `--no-index` asks each file instead; `rg`, `grep`, `find`, `ls`, `du` and `tree` accept it. Output
order is unchanged.

## v0.15.11

Tagged, but never published: a test on Windows found the `\\*` fault described under v0.15.12, which contains all of its changes.

## v0.15.10

**Path completion for embedding hosts.** `PsBash.Core.BashPathCompletion` completes the word under the caret as a path,
the way readline's filename completion does, so a terminal that embeds ps-bash completes a bash line the same way bash
would: every argument, a redirect target (`> out`, `2>/tmp/x`, `<in`), an assignment or `--opt=` value, and a command word
that names a file (`./run`). `~` and `~/x` mean home and a relative path the session's directory; a name with a space is
written `my\ file` (or inside the quote the word was started with); a directory gets a trailing `/` and a file a following
space; dot-files are offered when the name typed starts with `.`; `cd`, `pushd`, `rmdir` and `z` are offered directories
only.

**`which` searches the shell's PATH.** It resolved programs through PowerShell's command lookup, which searches the
process's PATH. Where the shell's PATH is not the process's (a host whose sessions keep their own environment,
`env PATH=dir which x`, a background job), it named the program the host started with: after a venv's `activate`,
`which python` still named the old python. It now searches the shell's own PATH.

## v0.15.9

**Up and Down search the history for what you typed.** With text on the line, Up finds the newest history entry that
starts with it and each further Up an older one (readline's `history-search-backward`); Down walks back and, past the
newest match, puts the typed text back. With an empty line they recall the history one entry at a time, as before. An
entry equal to the one already shown is skipped, and matching is smart-case.

**History search for embedding hosts.** `PsBash.Core.HistorySearch` (the prefix search above and a reverse incremental
search for Ctrl+R) and `PsBash.Core.BashHistoryList` (the variable the `history` builtin, `fc` and `history -p` read) are
public, so a terminal that embeds ps-bash can give `history` its own command history and search it exactly as the
ps-bash line editor does.

## v0.15.8

**A refused `cd` no longer half-moves.** When the system refused a directory that exists (no permission, or on Windows a path
over 258 characters), `cd` reported success and `pwd` showed the new directory, but relative names still meant the old one:
`cd locked 2>/dev/null; rm f` removed the old directory's `f`. `cd`, `pushd`, `popd` and `env -C` now fail, as in bash, and
stay where they were. On Windows the `windows-path-limit` warning explains the limit; a program whose own path is too long
now fails with 126 instead of an unrelated message and status 0.

**Warnings about system settings.** ps-bash now says when a system setting makes it work around something or fail:
`long-temp-path` (shown once per user, and listed by `ps-bash host status`) and `symlink-privilege` (`ln -s`, `cp`, `mv`
and `tar` on Windows without Developer Mode). `PSBASH_NO_WARN=1` hides all of them, `PSBASH_NO_WARN=<id>` one.

**Long temp directories.** With a long `TMPDIR` (macOS's default can be), a ps-bash started from a command on an executor
slot did not find its session and started extra hosts. Automatic session names now always leave room for the slot suffix.
With a still longer one, every command failed with "cannot place its control socket"; the sockets now go to a short per-user
directory (`/tmp/ps-bash-<uid>`, `%LOCALAPPDATA%\ps-bash` on Windows).

**A killed host is reported as such.** When a host was killed mid-command, the error could say it was "still running".

**Faster cold start.** The first command when no ps-bash host is running took about 2.1 s on Windows on one core or four;
it now takes 1.3 s on one core and 0.9 s on four. The host ships precompiled (ReadyToRun), builds the two halves of its
session state in parallel, and starts PowerShell's engine on a side thread while it does. `PSBASH_TRACE_STARTUP=1` logs
each start phase to the host log.

**Nested shells run in the host.** `bash -c`, `bash script.sh` and a `#!` script now run inside the host that runs
their caller, instead of in a new launcher process that needed a host of its own. Eight scripts started at once from one
script took 15-22 s on Windows since v0.14.2, queued for slot hosts; they no longer start any. A nested shell is still a
separate program: it sees only exported variables, none of its caller's functions, arrays, options or readonly names, has
its own `$$` (its `$PPID` is the caller's `$$`), and nothing it sets comes back. Scripts that use `trap`, `kill`, `exec`,
`umask` or `ulimit`, interactive and login shells, and options other than `-e -u -x -v -f -o` still run in a launcher;
`PSBASH_NESTED=process` restores the old behavior for all of them.

**Windows text in the line tools.** A line reader now drops the CR of a CRLF line ending wherever the line comes from, not
only from a file operand: `grep -c 'x$' < f` counted 0 on a Windows file, `while read -r l; do …; done < f` and `mapfile -t a < f`
kept a CR at the end of every line, `sed 's/$/!/' < f` printed `ab x\r!`, and `cut -d' ' -f2 < f` printed `x\r`. Byte tools (`cat`,
`cat -v`, `tr`, `od`, `wc -c`, checksums) and a program's stdin still get every byte. On Windows, `cat f | grep -c x` also printed its
count with a CRLF; a pipeline of ps-bash commands now ends its lines with LF, as every other command does.

**du.** Every option of GNU du 9.4. `-B`/`--block-size`, `--si`, `-D -H -L -P`, `-S`, `-t`, `-X`, `-0`, `--inodes`, `--time`, `--time-style`
and `--files0-from` were refused with status 2, so `du -sBM d 2>/dev/null` printed nothing. `-l` and `-x` now take effect. A symbolic link
named as an operand is no longer followed without `-D` or `-L`, `du d d/sub` counts each file once, `--exclude` matches paths as well as
names, and a directory that cannot be read is reported with status 1. Sizes are still apparent sizes.

**Styled output.** Strata 0.1.0-alpha.6. A problem in a stylesheet is now a warning, not an error: `Format-Styled` and `Show-Styled`
name each problem by sheet, line and column on stderr (`Format-Styled: warning: stylesheet (inline):1:5: Unknown property
'colour'`) and render with the rest of the sheet, status 0. A sheet file that does not exist is still an error. Every CSS named colour and `rgb()` in CSS Color 4 syntax are accepted. Strata's own fixes come with it:
selectors match as browsers do (combinators backtrack, `:has()` is anchored at its element), `#1234` selects by a numeric
id, and control and bidi characters in data never reach the terminal.

## v0.15.7

**Speed.** ls, find, stat, ps and the same-file check of cp, mv, ln and tar no longer start a process per entry. Owner, group, link count, blocks and times come from `lstat(2)` in-process, and user and group names from a cache filled by `getpwuid_r`/`getgrgid_r`. ls over 10,000 entries went from about 11 s to 0.25 s on Linux; stat over 2,000 files from about 30 s to 0.44 s; the same-file check over 1,000 pairs from 17.7 s to 35 ms; `ps aux` from 1.9 s to 54 ms. On Windows, ls enumerates a directory in batches and opens a file only when `-l` shows its link count. Custom ls providers and `Get-BashFileInfo` read owners in-process too.

**stat.** One engine following GNU coreutils 9.4 for every conversion, with printf flags, width and precision. `stat -t` prints GNU's 16 fields (it printed 14); a script that reads its fields by position sees `%W` and `%o` at the end. An unknown conversion prints `?`, and a malformed one (`%5`) is `invalid directive` with status 1.

**Styled output.** `Format-Styled`, `Show-Styled`, `gtui` and `avtui` are built in, with Strata 0.1.0-alpha.3 from nuget.org. Records reach a ps-bash cmdlet unchanged, text reaches other cmdlets, and bytes reach programs. Colour settings read exported variables only, and the colour depth follows `TERM`, `COLORTERM` and `WT_SESSION`. A capture in avtui never replaces an existing file.

**Files.** On Linux and macOS a file whose name holds a backslash works: `cat 'a\b'`, `stat`, `ls`, `cp`, `mv`, `rm`, `touch`, `test -e`, `[ -f ]`, `[ a -nt b ]` and `< 'a\b'` resolved it as `a/b` and reported "No such file or directory". The prompt's `\W` shows such a directory's whole name. Windows is unchanged, since `\` is a separator there. On Windows, `mv` and `cp` of a file another process holds say "Device or resource busy" and name the holder over ssh too, where they said "Permission denied"; a holder that cannot be identified is reported as such, never invented.

**Shell.** Ctrl+C at the prompt and during a foreground wait behaves as in bash. An awk program with only a BEGIN block no longer reads stdin. On macOS a plain `cp` keeps extended attributes, as macOS's own `cp` does.

**Docs.** The README, docs/ and the site are rewritten: install, shell configuration, a reference section, agents, comparison, internals, and guides for gtui and styled output, each example with real output.

## v0.15.6

Security and Windows fixes. A Windows batch file run by command word in the ps-bash shell (npm, npx) runs once with its status; v0.15.5 started it over until "call depth overflow" and reported 0. Importing the PsBash module in plain PowerShell (Invoke-BashSource, a sourced function running npm) starts a batch file with each argument literal too, without loading the transpiler before it is needed. An embedding session that holds secrets runs its background jobs in its own process, so a secret value never leaves the process that holds it.

## v0.15.5

Security fixes. A Windows batch file (.cmd/.bat: npm, npx, yarn, mvn) gets each argument as its literal text on every path that starts one (scripts, the interactive shell, less, command assist): & | < > ^ %NAME% and an empty argument no longer act as cmd.exe syntax (CVE-2024-24576, BatBadBut); it runs through the system cmd.exe, never %ComSpec%, and an argument with a line break is refused. A bare command name never runs a program from the working directory (interactive shell, nohup), as in bash. On Linux and macOS ~/.psbash is 0700 and the history and frecency databases, the history file and the host log are 0600, as bash keeps ~/.bash_history. nohup no longer overwrites the OUT and ERR variables of the command it runs.

## v0.15.4

Embedding and fixes. An embedding host that runs several sessions in one process can lend a credential to ONE session (ShellSecrets.Register): $NAME, $env:NAME and printenv read it in that session only, a child program gets exactly the granted secrets (export grants nothing, NAME=v cmd grants it to that command, env -i gives it to nobody), and env, printenv, set, declare -p and Get-ChildItem Env: list it as NAME=‹secret›. ${a[@]:o:n} copies only the selected elements, parsed arithmetic is cached, the 100k loop-pass limit is gone (bash has none), and the host gives memory back after a command (400 small commands end at about 253 MB instead of 410 MB). A leading | (| cat, ! | cat) is a syntax error, as in bash. A socket-path override longer than sun_path is a clear error instead of a launcher crash.

## v0.15.3

Performance and embedding. A bash array that a script grows (a+=(x)) or writes by element (a[i]=v) is a persistent vector: append and element-write loops are linear instead of quadratic (40k appends: 14.5 s -> 1.0 s; 40k element writes: 91 s -> 1.9 s), ${#a[@]} no longer copies the array, and a subshell, function scope or background job still never sees another copy's writes. An embedding host can lend its terminal to the full-screen programs a session runs (vim, htop, less) instead of piping them.

## v0.15.2

Bash-compatibility fixes. On Windows a lowercase spelling of a reserved name (path, tmp, temp, home, os) is its own variable, as in bash; Windows spellings (windir, SystemRoot) list upper-cased as in Git Bash, and set -x prints the bash name. unset -n drops a nameref, unset reads clustered options (-vn, -nf) and --, a nameref or attribute declared in a subshell ends with it, and a nameref declared with no target is listed, takes its target from the first write (assignment, for, read, printf -v), is unbound under set -u, and becomes an array when one is assigned to it. fc -l ranges, fc -s and fc -e - re-run as bash 5.2 does, in the caller (return, break, local), and history takes -d ranges, -p expansion and -anrw; history modifiers chain (:s, :gs, :&). A quoted builtin name (local, export, eval, return) runs the builtin and skips any alias, and a quoted declaration builtin splits its words as bash does. A return inside a redirected group, loop, if or case leaves the function; a run-time local is always local. Bash text built at run time (eval, trap, a nested bash -c) never runs as PowerShell. Under set -e a redirect that cannot open its file ends the shell. bash FILE exits 127 when FILE is missing and 126 when it is a directory. Array writes in a pipe stage or command substitution are several times faster. Container setups for Windows (Nano Server, Server Core) and Linux in docker/, with a CI smoke test. sed, grep, expr and find share one GNU regex translator (sed: last-regex reuse, N line numbers, -f error lines, s/y escapes). $SECONDS counts from the shell start and honours assignment; && / || operands record PIPESTATUS. Hosts: on Linux a session's warm host no longer exits seconds after each command; nested and overflow commands run on warm slots, not fresh hosts; install drains old hosts once idle instead of killing a running command (host drain).

## v0.15.1

Bash-compatibility fixes. A pipe stage is a subshell: cd, source, set, umask and the other state builtins in it change nothing in the caller. Refused assignments (readonly, a[]=, circular nameref) drop the rest of the line as bash does, and end the shell under set -e or posix. local -a/-A and declare in a function make a local array; a callee's array write reaches the caller's local; a local's attributes and nameref are its frame's. Diagnostics name the script and line (t.sh: line N:) for refusals, bad subscripts, failglob, ambiguous redirects and arithmetic errors; an arithmetic error discards the line. A builtin given too many arguments drops the line; exec reads the stdin it inherits; a piped script (cat f | bash) is read from stdin; env -i no longer clears the host environment; time and timeout pass their pipe byte for byte; every command rejects an option it does not have; on Windows the output of a redirected nohup command run by the Git ls/sh reaches its file, and 2> truncates.

## v0.15.0

Bash-compatibility release, with behavior checked against bash 5.2 and GNU coreutils. Expected-failure (XFAIL) marks in the bash spec suite (`spec/`) drop from 140 to 79: the Oils suite goes from 127 to 78 and the differential cases from 13 to 1. Of the 79 that remain, 58 are Windows platform limits (drive-letter paths, no `/usr/bin`, case-insensitive names). Open items are in `docs/known-issues.md`.

**Breaking changes.** (1) Paths a script sees use forward slashes on Windows: `$PWD`, `$OLDPWD`, `~`, `$HOME`, `pwd`, `mktemp`, `realpath`, `readlink`, `type`/`which`/`command -v`, `$0`, `BASH_SOURCE` and the `<(cmd)` word print `C:/Users/x` (was `C:\Users\x`). `${PWD##*/}`, `IFS=/ read` and `for f in $dir/*` now work; a script that matched or split on `\` must use `/`. Input still accepts `C:\x`, `C:/x`, `/c/x` and `/mnt/c/x`; `PATH` keeps its `;` form; a native program's own output is not rewritten. (2) A bash script no longer resolves PowerShell's built-in aliases (about 135). `gci`, `iex`, `r` and `write` behave as in bash: a function or PATH program of that name runs, otherwise "command not found" (127). `where` runs `where.exe`. Use the full cmdlet name (`Get-ChildItem`). Importing the module into your own pwsh leaves its aliases alone. (3) A nested shell, and a program started with `2>&1`, `&>` or `|&`, sees exported variables only: `x=1; sh -c 'echo $x'` prints an empty line, and `env`, `printenv` and `compgen -e` list exported names. Add `export`. A program started plainly (`prog args`, also through `env`, `command`, `xargs` or `time`) still inherits every shell variable. (4) Background job output streams as the job runs instead of appearing at `wait`, and an in-process job reads its own copy of the shell's variables, taken at the `&` (`x=a; { sleep .3; echo $x; } & x=b; wait` prints `a`). (5) `set -e` ends a pipe stage at its failing command (`{ echo one; false; echo two; } | cat` prints `one`), and `exit` in a function called from a pipe stage, `( )` or `$( )` ends only that subshell. (6) Stopping a command (Ctrl+C, `timeout`, a pipeline stop) ends its whole process tree, including a child a script left running with `&`; a `setsid` child survives. A program started plainly (`prog args`) is still stopped alone, without its children. (7) `readlink FILE` on a non-link prints nothing with status 1 and `realpath nosuch/x` fails, as GNU does; both printed a path before. (8) Commands no longer re-glob an operand the shell already expanded: `head 'two-*'` names a file called `two-*`.

**Signals and background jobs.** A signal sent to a ps-bash shell's pid reaches the script: `kill -USR1 $$` from a nested shell runs the enclosing script's trap at its next statement, or ends it with 128+N when there is no trap. It was refused before. Jobs print in launch order (`echo a & echo b &` prints `a` first), start in runspaces that are already open (the first statement runs about 13 ms after the `&`; a private pool cost 437-687 ms), hold bounded memory, and a job's `sleep` counts from its `&`. `kill -l` prints bash's table including the real-time signals 34-64, and `kill -34 pid` sends 34 (it sent TERM). A loop variable no longer shadows an assignment inside a job (`{ i=9; echo $i; } &` in a loop printed the loop value), a job that reads stdin alongside the foreground no longer fails at end of input, and a trap set only through `eval` text runs when its signal arrives.

**Pipelines and stdin.** Line tools join a piece without its newline into the next line: `{ printf a; printf 'b\n'; } | sed s/x/y/` prints `ab`; it printed `a` and `b` on two lines. This affected 25 commands, among them sed, awk, grep, sort, head, cut and xargs. A record keeps its trailing empty lines (`printf 'a\n\n' | grep -c ''` prints 2). `producer | while read l` reads each line as the producer writes it, so `yes | while read l; do break; done` ends. A `read`, `cat` or `head` in a read loop's body sees the pipe, as does a reader behind a function, `source` or `eval`; a redirected loop (`| while read l; ...; done > f`) no longer writes an empty file. Under `pipefail`, a pipeline after `&&` or `||` parses (`a && b | c` was a PowerShell parse error for the whole script). An assignment statement sets `PIPESTATUS`.

**Control flow and variables.** `break` and `continue` stop at subshell boundaries; `! f` honors a `set -e` turned on inside `f`; `shopt -s inherit_errexit` works; a bad substitution discards only the rest of its input line. A callee's `local q` is no longer hidden by the caller's `for q` loop variable. New or fixed: `BASH_LINENO`, a per-subshell `$BASHPID`, `hash` with bash's table (`-t -d -r -p -l`), `export SHELLOPTS` reaching a child shell, `let` with the full arithmetic grammar, `${PS1@P}`, `printf -v 'm[$k]'`, namerefs forwarded through `"$@"`, `{a,}` as one word, `{fd}>file` on a simple command, `set -o posix` special-builtin rules, `--rcfile`, and `-e -u -x -v -o -O` on a script file. A positional index too large for an integer (`${99999999999999999999}`) is unset, as in bash, instead of failing the transpile. "command not found" carries bash's `NAME: line N:` prefix, and a slash path that cannot run reports the exec error (126 "Is a directory", 127 "No such file or directory").

**Processes.** A nested `bash -c`, `sh -c` or `bash script.sh` streams its output and input and is no longer killed after `PSBASH_TIMEOUT`. awk `system()` and pipes, `rg`, `sed e` and `git` run with no time limit and stop on Ctrl+C. A child under `2>&1`, `|&` or `&>` gets one pipe for both streams, so its write order is kept. `command FILE` and `nohup FILE` run a `#!` script through its interpreter (on Windows `command ./script` opened the "Open with" dialog). A function, a `#!` script and a job's program get their arguments as typed (`--`, `-x:y`, `perl -e '...' &`). A `#!` line naming a missing interpreter is 127. A child that closes its stdout and stderr and keeps running reports its own exit status (it was reported as 124 and killed after 2 s), and a fast child's unread output is capped at about one pipe buffer, which holds the child back as a full pipe does. A stop also ends a command that awk's `close()` is waiting for.

**Files and devices.** A `/dev/*` name is never opened as a file (`echo {v}>/dev/stdout` wrote `C:\dev\stdout`). `> file` writes as output is produced, so `tail -f log` follows a running script. `readlink` and `realpath` canonicalize through one port of gnulib's walk and gain `-n`, `-z`, `-s`, `-L`, `-q` and a real `-m`. A file named twice keeps both spellings (`wc ./f f`), diagnostics name the operand as typed, `wc - f` counts the pipeline, and usage errors print the tool's `Try 'cmd --help'` line. `cd` keeps the logical path and `pwd -P` resolves every link. `base64` and `od` stream, so `base64 /dev/urandom | head -c 32` and `od -v /dev/zero | head -1` end. Writes to an `exec 3>f` descriptor reach the file when each command ends, so a program run next (`stat -c %s f`) sees all of them.

**Builtins and shell variables.** A builtin named at run time runs: `c=eval; $c 'echo x'`, `run() { "$@"; }; run eval ...` and `command NAME` gave 127 for `eval`, `.`, `set`, `exec`, `local`, `break` and `continue`. New builtins: `enable`, `caller`, `disown`, `bind`, `suspend`, `logout` and `help` (bash's synopsis and one-line description for 61 builtins; it ran PowerShell's `Get-Help`). The quoted word `pipefail` in a script no longer breaks the parse. `PPID`, `SHLVL`, `GROUPS`, `DIRSTACK`, `BASH_ALIASES`, `SRANDOM` and `BASH_SUBSHELL` are set, and `$IFS` has its default before it is assigned. An ERR trap set in a subshell or function fires, and a subshell, function or `$( )` starts without the caller's ERR trap unless `set -E`. `trap 'echo D' DEBUG; echo a` on one line runs the trap. A pipe stage stopped by a later stage keeps its own status (`nosuchcmd 2>&1 | head -1` leaves 127 in `PIPESTATUS[0]`), and in a script that reads `PIPESTATUS` or sets `pipefail` the stages after `head` run to their end (`printf 'ab\0' | head -c 3 | od -c` printed nothing). An unquoted `${@:2:2}` or `${*: -1}` splits into words, operators work on the special parameters (`${!:+x}`, `${?:-q}`), and an associative key may hold blanks or quotes (`declare -A m=([x y]=1)`). `exec 5<>file` opens a read-write descriptor. `select` and `coproc` print `not supported by ps-bash` with status 2 and the script goes on; `select` was dropped silently. Number-shaped words keep their text: `f 1e5` passes `1e5` (it passed 100000), and `08` and `{-0,1}` are unchanged. A background job that signals itself (`{ kill -USR1 $BASHPID; } & wait $!`) ends with 128+N and the script goes on; the signal ended the whole script.

**Commands.** Two changes can break a script: `env NAME` runs NAME as a command, as GNU does (it printed the variable; use `printenv NAME`), and `mktemp app.XXXXXX` creates the file in the current directory (it went to the temp folder). `mktemp` follows GNU's rules: the X run is replaced in place, `$TMPDIR` is honored, and `-t`, `--tmpdir`, `--suffix`, `-u` and `-q` work. A signal that does not exist is refused: `kill -FOO`, `kill -99` and `kill --signal=FOO` print `invalid signal specification` (they sent TERM), and `timeout -s FOO` and `timeout --kill-after=x` exit 125. GNU long-option spellings work in `awk` (`--file=`, `--field-separator=`, `--assign=`) and `xargs` (`--max-procs=`, `--max-args=`, `--max-lines=`, `--delimiter=`, `--replace=`). `date` gains `-I[FMT]`/`--iso-8601`, `-R`/`--rfc-email`, `--rfc-3339` and `%:z`; these options were ignored before. `expr` follows GNU's precedence and chains, with `|`, `&` and parentheses: `expr 1 + 2 + 3` prints 6 (it printed 3). A `printf` conversion with no argument left keeps its width and prints 0 for a number. `tr -t` truncates SET1, and `-d` with `-s` runs in GNU's order. `env` exits 125, 126 and 127 as GNU does and takes `-0` and `-C DIR`; `env X=1 printenv X` prints `1`, and `xargs false` exits 123. `gzip -l` prints GNU's table, `-v` writes to stderr, a warning exits 2, files are named as typed, and `gunzip FILE` finds `FILE.gz`. `tee` exits 1 when a file cannot be opened. `shuf` reports a missing file. `nl` pads a line it does not number. `tac -s` keeps each separator attached. `mkdir -pv`, `rmdir -pv` and `install -v` name each directory as typed, and `rmdir -p a/b` no longer removes empty directories above `a`. `uname` reports the host kernel on Linux and macOS (`Linux`, `Darwin`); Windows keeps `MINGW64_NT`. `id` for an unknown user fails. `ping` exits 1 when no probe is answered and 2 for a host that does not resolve. `tput` with an unknown capability exits 4. The coreutils commands share one `missing operand` error, and `dirname` with no operand exits 1. `rg` prints `/` in the paths it finds on Windows. `wc` pads its columns as GNU does: `echo hi | wc` prints `      1       1       3`. `ping -W`, `uname -o -p -i -v`, `shuf -o` and `id -un` parse as GNU does (the first three died in PowerShell's parameter binder), and `shuf` takes `-r` and options after `-e`. `env -C DIR pwd` prints DIR, `mkdir dir/` works, `tee -i` and `tee -p` are accepted, `kill -RTMIN+1` and `trap ... RTMIN+1` take real-time signal names, and `date MMDDhhmm[[CC]YY]` prints the time it names. `seq`, `tr`, `touch` and `install` report a missing or extra operand as GNU does.

**Unicode quote and dash marks.** PowerShell ends a string at U+2018-U+201E and reads a word starting with U+2013-U+2015 as a parameter. `echo it’s` was a parse error that failed the whole script, and `echo –n x` ran `echo -n`. All emitted PowerShell quoting now goes through one builder that escapes these marks.

**macOS and Linux arm64.** Scripts on macOS no longer die with exit 138 and no output: the .NET runtime uses SIGUSR1 there, so ps-bash leaves it alone. Signal numbers, wait statuses, `struct stat`, process info and the terminal `ioctl` come from one platform layer; on arm64 the runtime-directory owner check had read the uid as the mode. Setuid programs (`ps`, `sudo`, `ping`) start on macOS, and system tools are found in `/bin` as well as `/usr/bin` (Alpine).

**Host.** A launcher that finds every executor slot busy for 2 s runs its command on a private host instead of waiting (`PSBASH_EXEC_OVERFLOW_MS`, `PSBASH_EXEC_OVERFLOW_MAX`; at most 2 such hosts per session by default, after which it waits); six long builds used to make every further `bash -c` wait minutes. A launcher killed mid-spawn no longer leaves a second shared host behind. A socket file is removed only when nothing listens on it. Module re-extraction never rewrites a file a running host may have mapped (the rewrite crashed that host with SIGBUS on macOS and Linux). A host start that is slow but alive gets more time instead of failing with exit 125.

**Performance.** 100 subshells in a busy directory on Linux: 10.6 s to 0.3 s. 10,000 `a+=(x)` appends: 10.7 s to 1.4 s. A nested `bash -c` connects to its host in about 120 ms (was about 360 ms); the whole nested shell still takes about 1 s. Cold host start: 1,090 ms to 1,000 ms.

## v0.14.5

Bash-parity pass: 189 oils spec cases fixed (XFAIL 316 -> 127). Fix: "$@" inside a function reached a command as one joined word (cat "$@" with two files failed) and dash options passed to a function (f -i x) broke grep/head "$@". Fix: a stopped command no longer kills the shared host; a nested ps-bash joins its enclosing session instead of starting a second daemon; ps-bash host list, and host gc removes only orphaned hosts. New: fc, piped bash -i runs as an interactive session, history -a/-w/-r, PROMPT_COMMAND, \D{fmt} in prompts, compgen -X/-A user/-A command, set -v/-n, BASHOPTS, umask -p, mapfile -O, printf %(fmt)T honors TZ, LC_ALL=C counts bytes, kill/wait jobspecs, ulimit soft/hard limits, redirect target globs. Also: GLOBIGNORE, POSIX ERE in =~, octal and invalid arithmetic values, NUL bytes in $( ) and read, printf %q of invalid UTF-8, sed \xHH, cat /dev/zero, a script with a NUL byte is refused as binary, unterminated quotes are syntax errors, failglob and bad substitutions drop the rest of the line, aliases with here-docs, tilde and globstar inside braces.

## v0.14.4

Resource-leak pass. Fix: a mktemp file a long script still needed was deleted once any shell ran a process substitution five minutes later. Now removed instead of piling up: socket files left by killed hosts, old module extraction directories (about 5 MB per build, kept while any process uses them), and empty mktemp -d directories older than 10 days. A background-job spare host that failed to start is replaced at once. Fix: aliases in plain PowerShell with Import-Module PsBash ("Unable to find type"); $_ in and after a pipeline; exec {fd}>file allocates a descriptor and >&$fd writes to it; bash -i -c sets HISTFILE; a quoted ] does not close a glob bracket.

## v0.14.3

Bash-compatibility batch (about 140 fixes, checked against bash 5.2). New: chmod (octal and symbolic modes, -R -v -c -f), od, nohup for background processes that outlive the shell, symbolic umask modes, set -a / allexport, $SHELLOPTS, history in scripts; launcher -e, -u, -o and -O apply to the -c string. Fix: unquoted expansions glued to text split as bash splits them, in arguments, $(...), [ ] and extglob patterns; arrays (sparse slices, element initializers in declare/local, subscripts as words, associative key order); namerefs, unset and local scoping; exit and return statuses, errexit, the ERR trap and errtrace; return inside eval text, source searches PATH; exec on stdin/stdout/stderr and numbered descriptors on a simple command; [ ] and [[ ]] operand rules; redirects to /dev/stdout and /dev/stderr; pushd, popd and dirs; trap DEBUG, CDPATH, the time keyword. Fix: bash -c and bash script.sh run the host bash when no ps-bash launcher is installed beside an embedded module (Linux), and start in the shell directory, not the process directory.

## v0.14.2

New ExecutableLookup (PsBash.Core): one execvp-style PATH search shared by the interactive shell, test -x, traceroute, tab completion and embedders - directories and files without an execute bit are skipped, so a non-executable file earlier on PATH no longer shadows the real binary (was exit 13 permission denied). find no longer forks stat per entry on Linux/macOS (Owner/Group resolve lazily). 10 more Oils spec cases now pass.

## v0.14.1

Bash-compatibility batch (about 250 fixes, oracle-verified). New: set -x trace, wait -n, timeout command, local -n namerefs write through, typeset -n/+n, aliases expand at transpile time under expand_aliases, compgen -F/-C/-W/-A, ${v@a/K/k/A}, readonly arrays, terminal tab title follows the running command. Fix: dirs -c/-v/-p, ERR trap LINENO and errtrace. Fix: read (heredoc, -d, -N/-n/-t, REPLY, backslash-newline); parameter expansion (indirect ${!ref}, ${#a[i]}, case-modifying `${v^}`/`${v,,}` with patterns, ${@-w}, negative slices); arrays written in functions reach the caller, per-element operators, unset a[-1]; declare/typeset/readonly/local attributes and declare -p output; `[` / `[[` operand and grouping rules, integer-expression errors; arithmetic edge cases and failing (( )) status; trap signal specs and EXIT traps in subshells; set -e with missing commands (127) and set option handling; alias bodies run as bash, egrep/fgrep; brace and tilde expansion corners; printf 64-bit integers; PIPESTATUS, BASH_VERSINFO, FUNCNAME, LINENO; background jobs see loop variables; rm -rf of the current directory; scripts piped into bash/sh. Release: NuGet publish uses trusted publishing (OIDC).

## v0.14.0

Remote sessions. New: ps-bash session attach NAME gives a reattachable terminal (tmux-style) - a detached broker owns a PTY and the interactive shell, so the shell and its screen outlive the client; Ctrl-] d detaches, a new client gets the last 1 MiB of output replayed, several clients can attach (--read-only to watch), and session stop ends it. Remote use is ssh -t host ps-bash session attach NAME. Works on Linux, macOS and Windows (ConPTY); the wire protocol is documented in docs/sessions.md. Named sessions (PSBASH_SESSION=NAME) are now stateful by default: variables, cd and functions persist between commands in one pinned runspace (--stateless restores a fresh runspace per command); session list shows each mode. Changed: the Windows named-pipe transport is removed; AF_UNIX sockets are the only transport (a socket path over the OS limit now fails with a message naming TMPDIR). Fix: a shell started under a Windows pseudoconsole no longer inherits the parent redirected stdio (it read EOF and exited with no prompt), so PSBASH_PTY=1 works when ps-bash is launched from a pipe-driven parent.

## v0.13.0

Release integrity and safety. SECURITY: tar extraction refuses to write through an existing symlink or junction below the destination (it could escape the directory and still report success). New: named durable sessions - ps-bash session start|list|status|stop NAME plus PSBASH_SESSION=NAME give a host that outlives its launchers and runs concurrently with other sessions (docs/sessions.md). New: history lists entries, history -d ID deletes one, history -c erases all (secure delete, WAL truncate, VACUUM); a line starting with a space, or any line while PSBASH_HISTORY_PRIVATE=1, is never recorded; an unopenable history DB degrades to in-memory with a warning. Fix: install.sh and install.ps1 install the complete package (host and runtime files), smoke-test a real command before switching, keep the previous version for rollback, and name an unsupported platform. Release pipeline: binaries are built from one pinned commit, smoke-tested, and published only after the tests pass; dry-run mode rehearses a branch. Test harness: deadlines are checkpoints that extend while the machine is starved.

## v0.12.0

Native commands now get their piped stdin as raw bytes (no more added \r\n per record, binary input intact) through the new ConvertTo-BashNativeStdin step the transpiler emits ahead of a native command; cat feeds natives the same way. Fix: mv/cp replacing an in-use destination never deletes its own source when the source is named like a leftover (.name.psbash-replaced-*), and a copy that fails part-way restores the original destination instead of losing it. Fix: a pattern with thousands of nested extglob groups ([[ x == @(@(@(...)))]]) is a clean error, not a host-killing stack overflow. Fix: source of a file named Invoke-BashSource.sh works; sourcing an empty file sets $? to 0 as bash does.

## v0.11.6

Fix (#7): ps-bash -c no longer piles up idle ps-bash-host processes under an AI agent. The warm background host now exits about 5 seconds after the shell or agent session that started it ends, instead of idling for 10 minutes; an agent that ran each command in a fresh shell used to leave one ~65 MB host per command. Warm reuse inside a live session is unchanged. New docs page The Host Daemon explains sessions, when the host exits, and PSBASH_SESSION / PSBASH_PER_INVOCATION / PSBASH_HOST_IDLE_SECS. Fix: a command that stops reading piped stdin early (yes | ps-bash -c 'head -n 1') no longer exits 125 with "host dropped the connection" on Linux/macOS. Fix: cd ~/dir works on Linux/macOS (the path after ~ was joined with a backslash). Fix: $HOME and ~ follow the calling shell's HOME when commands share a background host. Fix: release zips report the right version in ps-bash --version (a v0.11.5 zip said 0.10.19). New: on WSL, the first unknown command warns when Windows /mnt directories on PATH make command lookups slow, and says how to turn them off.

## v0.11.5

Fixes: mv and cp on Windows replace a destination that is read-only or in use - including a running program (mv new.exe app.exe) - as Linux does, instead of "Access to the path is denied"; a file another process truly holds open is reported at once, naming the process ("Device or resource busy (open in app.exe, pid N)"), with nothing changed; a directory moves across drives. A sourced file's output now streams in order. [[ $a == $b ]] treats an unquoted $b as a pattern, and [[ $PWD == /tmp* ]] matches after cd /tmp.

## v0.11.4

Fixes: unquoted $f.txt, $f:x and ${f}x, and quoted "${f}x" / "${f}_bak", now expand f and keep the suffix (they printed empty or named another variable); break N / continue N leave the right loop, and a break inside while read ... done < file no longer exits the whole script; case, [[ == ]] and [ = ] match case-sensitively like bash (shopt -s nocasematch supported) and case arms are tried in order; a sourced file's output reaches stdout, and source keeps the caller's $1.. (restoring them after source f args).

## v0.11.3

SAFETY: rm -rf "$unset" (an empty operand) no longer deletes the current directory's contents (data loss in 0.11.2); every command treats an empty path as missing. The host now survives hostile input (deep nesting, huge chains, brace bombs, catastrophic regexes, runaway recursion and memory, kill -9 $$): only that command fails, and every host exit is logged with a reason. Fixes: heredocs and parens inside "$(...)" (git commit -m "$(cat <<'EOF' ...)" with it's or :) failed to parse); set -e stops on any failing command; if/while conditions keep their output; || and && see return N; subshells no longer leak set -e, variables or shopt; >&2 obeys 2>/dev/null and 2>&1; 2> files are byte-exact; repeated redirects; a failed redirect never runs its command; grep/sed BRE \| \( \{ \+ \?; expr :; extglob in case and [[ ]]; literal and expanded /tmp paths agree; date +%N; concurrent commands in the codex sandbox; locked files report Permission denied.

## v0.11.2

Fixes a v0.11.0 regression where every native command (git, wsl, tman...) hung under an agent shell tool whose stdin is open but never written: natives now get the shell stdin as a real OS pipe, and what they do not read stays for the next command. Also: cmd < /dev/null means empty input; cd/eval/source/read/set keep their redirects; declare/typeset -f/-F/-p implemented (no more type: -f: not found); command -v, type and which print bash names instead of Invoke-Bash* and follow bash exit codes; BASH_VERSION and --version report the real version instead of 0.8.0.

## v0.11.1

Maintenance — zero compiler warnings in PsBash.Core.Tests (nullability, xUnit analyzers, platform attributes, a duplicate test case removed) and a much smaller agent instruction context.

## v0.11.0

GNU-parity release. One shared ordered argument parser now drives ~50 commands (bundles, --, unique-prefix long options, GNU usage errors; a real option ps-bash does not implement is refused with exit 2, never silently ignored). Shell semantics: pathname expansion is a shell step (echo *, for f in *, arrays), $(...) word-splits, : > f creates the file, env prefixes reach pipe stages, compound commands share stdin, the launcher forwards its stdin into -c. Binary-safe bytes end to end (cat of a binary file is byte-exact; printf '\351' | wc -c is 1). Commands: find (-printf, -perm, -user, -newerXY, -L ...), grep/rg/sed option sets, ls layouts and sorting, cut -c in bytes, split -n, sort -R/-z/-V suffixes, join -o/-e, uniq --group, cat -A, head/tail -v/-z/-F, wc --total, cp/mv -i/-t/-T/-b/--update, ln -r, tar member filters, GNU diff options, a new jq engine with --arg/-n/-e, awk getline/print redirection/functions. Streaming and memory: grep/sed/find/tail/awk/seq/redirect stream with bounded memory; the host frees output as it is sent. Host: warm nested daemons per depth, cached command-not-found index (missing command 9s -> 1s). Linux/macOS fixes. Intentional differences: docs/specs/intentional-differences.md.

## v0.10.23

Daemon stall fix, release-archive fix, and a transpiler correctness batch from a real-world .sh corpus sweep. Host: a command whose launcher died mid-flight kept running in the daemon while holding the process-wide execution gate, so every later command in that session queued behind work nobody would ever read — a launcher killed 2s into sleep 30 made the next command wait 30.9s; now 0.2s. Connections now detect client disconnect (EOF, on live duplex transports only) and cancel the abandoned command, and WorkerPool.DisposeAsync awaits in-flight warmers so no runspace outlives its pool. Packaging: every release archive since v0.9.1 shipped without System.Management.Automation.dll and failed every command with "ps-bash-host did not accept connections within 20s" — PrivateAssets=all on the Microsoft.PowerShell.SDK reference excluded the SDK runtime assets from publish. Fixed, and build.yml plus publish.yml now RUN the packaged archive (scripts/smoke-archive.ps1) before uploading, which no workflow previously did. Transpiler, every fix oracle-verified against bash: command substitution as an arithmetic operand, $(( $(date +%s) + 60 )); empty case-arm bodies no longer swallow their own terminator; [[ x =~ ^(a|b)$ ]] keeps its regex; array literals spanning newlines, and declare/readonly/local initializers, survive; here-strings on compound commands; single-item for-in; while read a b binds every name; [[ ( … ) ]] grouping; quoted test operands keep expansions live; compound commands as &&/|| operands; braced ${name} before a colon; nested quotes inside "$( … )"; $(<file). Runtime: POSIX bracket classes such as [[:digit:]] and [[:space:]] never worked in grep/sed/awk/rg and silently matched nothing — they are now translated for .NET; binder-swallowed-flag recovery no longer reads a different pipeline stage.

## v0.10.22

Arithmetic, compact-output, and host reliability fixes. Arithmetic substitution (`$((...))`), arithmetic commands (`((...))`), and C-style `for ((...))` clauses now use one typed parser and runtime evaluator, preserving Bash precedence and side effects across all three forms. This also fixes nested parentheses and positional/special parameters such as `$0`, `$1`, `${10}`, `$#`, and `$?` (including Bash's `$10` versus `${10}` distinction), while malformed arithmetic consistently reports a parse error. In compact-output mode, a successful `git add ... && git commit ... && git push` chain is summarized once as a combined operation; failures retain their diagnostic output. Host worker acquisition/startup failures now return a complete stderr response and nonzero exit instead of silently closing the connection.

## v0.10.21

Robustness & security batch from a four-subsystem code review (37 findings). Transpiler: expanding-heredoc command substitutions $(...) and backticks are now transpiled instead of executed as raw PowerShell (a quoting-seam code-execution leak), with backslash escapes honoured; quote-aware ${...} boundary scanning; brace-expansion items escaped via PsBuild; subshell input redirects (cmd) < file; and a class of parser crashes now emits a clean positioned error instead (lone here-string quote, out-of-range fd, for $i, empty redirect target, ${10000000000}, oversized brace tuples). BashArith hex/octal literals wrap at 64 bits instead of throwing. Cmdlets: the entire PowerShell common-parameter binder-collision cluster is resolved — every colliding short flag (cp/mv/rm -i, cat -A/-v, column -o/-c, tee -p, tree -p/-C, split -e/-C, strings -a/-e, grep -d/-D, sort -i, head/tail -v, du -P, uniq -w, readlink -e/-v, mktemp -p) now binds a decoy parameter so it no longer crashes the binder or silently drops, with the collision guard extended to catch the class mechanically; column -s with an empty separator no longer splits per character; tail -f withholds a partial final line until its newline arrives. Host/shell: Ctrl-C no longer races the prompt-loop token dispose into a process crash; Tab completion is deadline-bounded so it never hangs; the alias table is concurrency-safe; completion columns use display width; POSIX cwd tracking, scrollback preservation on a clean non-zero exit, and frecency-store disposal on the connection-lost path are fixed; ps-bash -c cmd --version now runs the command instead of printing the banner. Core/IPC: the stale-artifact reaper unlink race and a ModuleExtractor winner mis-handling are closed; the post-EXIT read is deadline-bounded; a persistent spawn-lock permission error degrades to an unguarded spawn instead of a 20s stall; compact output flushes a partial digest on a transport reset; a CommandNameCache lost-wakeup is fixed.

## v0.10.20

Robustness, correctness & security batch (issues #5-#17). Emitter: guard empty-Words so malformed <( / $( no longer crashes; bind while-read loop vars by assignment not text-rewrite; drop leading/trailing empty fields from unquoted word-split; expand ${x:-fallback} inside expanding heredocs; escape single quotes at the bash/PS seam; var-in-command-position and array/subscript expansion; bare Windows drive paths (C:\...) resolve in cd. Runtime: escape jq/yq JSON object keys and resolve jq negative index per item; correct Test-BashCondition -a/-o precedence and binary primaries; ps entries report the real PID and leaked process-sub temp files are swept; align __BashLastCwd init so chpwd does not fire on first prompt. Cmdlets: correct sed BRE escape translation; fix traceroute deadlock, dangling-symlink ls crash, read-only install/rmdir, grep -o multi-match; clamp joined-flag numeric parses to stop int.Parse overflow; mktemp exclusive-create 0600. IPC/host: serialize requests so the OutputCallback swap is race-free; stop orphaning slow hosts and retire the daemon under the spawn lock; cap the compact-output intake buffer with streaming degrade; cancel-stop runaway ExecuteAsync and guard a disposed pool. Shell: wait for runspace readiness before alias expansion; unfreeze the prompt on a dead/stalled frecency path; new gtui interactive git-status TUI. Security: redact value-flag/URL secrets, make AI command assist opt-in and broaden redaction, stop cp -r/find/tar -c following directory junctions; CI gates the build on security probes.

## v0.10.19

psgit + styled filesystem view. New Invoke-BashGit (alias psgit) renders git as structured PowerShell objects — status/log/branch/remote/tag/stash list/diff parse into typed PsBash.Git* objects you can filter, sort, and pipe; other subcommands pass through to native git, which stays untouched and fully interactive (psgit is deliberately NOT aliased to git). psgit reuses your configured git auth (SSH agent + cached/stored credential helpers) non-interactively; GIT_TERMINAL_PROMPT=0 makes terminal-prompt auth fail fast instead of hanging. The structured objects ship everywhere; piping to Show-Styled / Format-Styled git colours them by state (Strata-gated). Get-ChildItem | Format-Styled fs now renders a curated, human-oriented table — a file-type emoji + name, a human size with a visual size meter, and a relative modified time — coloured by type, instead of dumping every property. Format-Styled now honours an object's DefaultDisplayPropertySet (the same curated columns Format-Table uses), so any typed object shows sensible columns.

## v0.10.18

Interactive shell + transpiler fixes. The type-ahead command panel now lists live PowerShell commands (cmdlets/functions/aliases from loaded modules), background-preloaded once the runspace is ready and refreshed after each command so a just-defined function/alias shows up without a Tab round-trip. Path-like .sh/.bash scripts (./build.sh, dir/x.sh, /abs/x.sh) now run through bash — they execute correctly AND compose in a pipeline instead of failing with "Cannot run a document in the middle of a pipeline". Format-Styled/Show-Styled stylesheets use the .pcss extension (the ps-bash CSS-like dialect with Strata Kind selectors and command: bindings); user overrides prefer <name>.pcss with a .css fallback. SQLitePCLRaw bundle bumped to 3.0.3 to clear the NU1903 advisory (GHSA-2m69-gcr7-jv3q, now covering the whole 2.1.x line) that broke the AOT /warnaserror build.

## v0.10.17

Transpiler parseability hardening — the transpiler now never emits broken PowerShell, crashes, or hangs on a command. Fixes: $(case/for/if/while …) command-substitution of a compound body (was "empty pipe element"), nested ${x:-${y:-z}} default words, POSIX [ … -a/-o … ] combinators, declare -i n=5 initializers, single-quote escaping in ${VAR##pattern}, [ -f "$file" ] quoted file-test operands, mixed $'…'/{a,b} for-in lists, true/false as a redirected pipe target, plus three parser infinite-loops / EOF crashes on truncated input (trailing backslash, unterminated "$, bare for/function/2>&). Backed by a new generative grammar + garbage fuzz layer (docs/specs/transpile-fuzz-grammar.md).

## v0.10.16

Transpiler & host robustness. (1) ${VAR:-WORD} now recursively transpiles its WORD argument, so a default value containing further expansions or command substitutions is emitted correctly instead of being passed through raw — this unbroke the Bash-tool shell snapshot. (2) The Claude Code rg-shim startup snapshot now parses to valid PowerShell (a greedy $_ variable scan and missing [[ ]] unary file-test operators -x/-r/-w/-s/-L/-h were the cause). (3) UnaryFileTestOps.Contains is null-guarded so the AOT /warnaserror release build passes. (4) The host no longer crashes on a sidecar (.host.json) write race. (5) The IPC connect->command->exit path is streamlined to cut per-invocation overhead under heavy concurrent load. (6) New Register-BrowseAdapter, additional feature guides and examples, and a fix for ps aux error spam.

## v0.10.15

bash-semantics parity batch. Arithmetic: $(( )) and (( )) now evaluate with faithful bash integer C-operator semantics (real Int64 evaluator) — **, integer /, bitwise/shift, 1/0 comparisons, ternary, and number bases — replacing the verbatim-PowerShell approximation. printf: %c prints the first char of its arg, %f honors width/zero-pad, and printf no longer drops its own trailing newline (printf "%s\n" b; echo c now prints b/c on two lines, was "bc"). Arrays/expansion: ${!arr[@]} yields indices for indexed arrays and keys for associative ones (and no longer crashes on an EMPTY array — the bare-arg form emits @(...) which unrolls empty to zero args instead of binding a spurious $null), quoted "${arr[@]}" iterates per-element in for-in, ${var%pat} uses shortest-suffix removal, and negative/space slice offsets are handled. read -ra and IFS are honored; a NAME=VAL env prefix now applies to mapped commands. test / [ ]: bare string-literal operands are quoted so they compare correctly. xargs splits default input on any whitespace like GNU. The launcher<->host connection flow is hardened against mid-command failures.

## v0.10.14

coreutils flag-coverage expansion + review fixes. Full gzip/tar flag support within .NET limits: gzip implements -r/-q/-S SUF/--fast/--best and accept-ignores -n/-N/-a/--rsyncable/--synchronous/-L (no GZipStream header mapping); tar implements -k/--keep-old-files and -a/--auto-compress (gzip-by-extension) and refuses bzip2/xz/zstd/compress (no managed .NET codec) even inside a bundle (-cjf no longer silently writes an uncompressed tar). The unsupported-flag classifier now also covers find (an unknown predicate errors instead of being read as a search path) and the file movers cp/mv/rm/mkdir/rmdir (valid-but-unsupported flags get a clear refusal; -- ends flag parsing). tee --append now appends (was wrongly refused). Low-hanging-fruit flags: long-form aliases of already-working short flags wired for cat (--number/--number-nonblank/--squeeze-blank/--show-ends/--show-tabs), wc (--lines/--words/--bytes), cut (--fields/--delimiter/--characters), head/tail (--lines/--bytes), and sort (--reverse/--numeric-sort/--unique/--ignore-case/--key/--field-separator/--human-numeric-sort/--version-sort/--month-sort/--check/--dictionary-order/--ignore-leading-blanks/--stable/--sort=WORD); plus sort -g/--general-numeric-sort, du --exclude=GLOB, base64 -i/--ignore-garbage, comm --total, expand -i/--first-only, and head/tail -q. Review fixes: gzip now refuses to re-compress a file already ending in the suffix (gzip -r over a tree with *.gz no longer creates *.gz.gz and deletes the original); the mover classifier no longer skips a bad flag placed before --.

## v0.10.13

tar / gzip / sed / jq engine hardening (GNU/jq audit, all with regression tests). Security: tar extract refuses path-traversal (tar-slip / Zip-Slip) — escaping members (../x, absolute, drive/UNC) and escaping symlink/hardlink targets are no longer written outside the destination. tar --exclude is now an fnmatch glob (was a substring test; an empty --exclude= no longer drops everything); tar extract handles symlink/hardlink/directory entries; gzip -l size is 64-bit (no >2GB overflow); gzip force-deletes a read-only source. sed gains the numeric occurrence flag (s/x/y/2, /2g), the = and Q commands, address negation (2!d, /re/!cmd), step addresses (1~2), N,/re/ ranges (incl. 0,/re/), and the s///p flag; \n \t \r expand in replacements and \& is a literal ampersand (bare & is the whole match). jq: the // alternative streams every truthy value (was first-only); arithmetic needs no surrounding spaces (1+2, .foo-1, "a"+"b"); object construction is a Cartesian product over multi-valued fields ({a:(1,2)} streams two objects); computed keys {(expr):v} are evaluated; from_entries preserves insertion order.

## v0.10.12

Per-session host daemon (multi-agent contention fix) + a Tab-completion fix. The ps-bash-host daemon is now keyed per (user, session) instead of one shared daemon per user. Independent shells / agents each get their own warm daemon — the session token is the PSBASH_SESSION env var, or when unset the launcher's parent process id — so N concurrent callers no longer pile onto a single host and starve its warm runspace pool. That contention was the cause of multi-second-to-multi-minute stalls when many ps-bash -c invocations ran at once (e.g. several Claude Code agents sharing one machine, each command discarding its runspace and forcing the shared pool to cold-warm under CPU saturation). Repeated invocations from one shell still share a hot daemon (warm reuse ~0.2s); only independent sessions diverge, and each session's daemon is reaped by idle-shutdown. When no session token is available the historical per-user endpoint is used (back-compat). Tab completion: a command-position token containing a slash or ~ (./script, ../bin/x, dir/x, ~/x) now does filename completion over directories AND files — so ./sc<Tab> offers ./scripts/ — matching bash, instead of returning nothing (it previously scanned only files in the cwd and never directories).

## v0.10.11

jq operators and the v0.10.10 publish fix. jq gains the non-arithmetic operator set — sort, unique, reverse, min, max, first, last, flatten, sort_by(e), unique_by(e), group_by(e), to_entries, from_entries, has(k), @csv/@tsv/@base64/@base64d/@json, and string builtins join/split/startswith/endswith/ltrimstr/rtrimstr — plus binary arithmetic (+ - * / %) with jq type overloads and boolean and/or. v0.10.10 binaries failed to publish because a Pester test still asserted printf %s "first arg only"; printf now correctly recycles its format over multiple args (bash semantics), and the test was corrected.

## v0.10.10

Command flag-coverage sweep (prioritized by utility and complexity). Correctness fixes for wrong/destructive behavior: kill -0 was killing the process (now an existence probe); cut open ranges (-f2-) threw; env NAME=VAL cmd (run-a-command-with-modified-environment) was unimplemented; cp -p leaked as a filename operand; paste -d emitted a literal backslash-n; md5sum -b was treated as a filename; realpath -e was a no-op. New flag support across ~25 commands: cut -s/--output-delimiter; cp -a/-u; wc -m/-L; stat --format; touch -r; du --max-depth; tree --noreport/-f; sort -o; nl -w/-s/-v/-i/-n/-b; uniq -D; grep -f/--exclude-from; find -type l/-print; date format codes (%I %R %D %z %u ...) and -d @EPOCH; printf format recycling and %i/%u/%e/%g; ls --group-directories-first; rg -S/-s/-x (smart-case/line-regexp); jq add/tostring/tonumber/ascii_downcase/ascii_upcase; tar --strip-components/-O; gzip -t; md5sum/sha* -c (verify); join -a/-v/-j/-i; split -b/--additional-suffix; xargs -d. Each comes with regression tests. Still pending: jq operators (group_by, @csv, arithmetic) and awk control flow (if/for/while) are engine-level projects.

## v0.10.9

Interactive shell features and runtime bug fixes. (1) cd - returns to the previous directory ($OLDPWD) and echoes it like bash; every successful cd now records $OLDPWD, and cd - with no prior directory reports "cd: OLDPWD not set" instead of failing on an empty path. (2) Bash history expansion in the interactive shell: !! (previous command), !n / !-n (by session index), !str / !?str? (prefix / substring search), the !$ / !^ / !* word designators and :n suffixes, and ^old^new quick substitution; expansion is suppressed inside single quotes and after a backslash, leaving the ! negation operator untouched. (3) ln -sf no longer destroys a populated directory tree: when the link name is a real directory the link is created inside it (basename of the target) and -f only removes a file or symlink, matching GNU ln (the old code ran a recursive delete). (4) awk file-operand mode: awk '{...}' file.txt now reads the named file(s) instead of silently dropping the operand and reading nothing. (5) kill fixes: named-signal short forms (kill -KILL / -TERM / -SIGTERM pid) are honored, and the pid loop no longer collides with the read-only $PID automatic variable, which silently broke every kill. (6) Stale-host fix: the daemon build identity now folds the host binary file stamp, so a recompiled host (same version, new code) replaces a running daemon instead of being silently reused. (7) Docs: new Interactive Shell guide and a Windows coreutils (uutils) comparison.

## v0.10.8

Robustness and interactive performance. (1) Interactive typing latency: keystrokes echo before the history/flag prediction runs, and prediction is fully async/debounced so a busy or IO-bound system never stalls input (set PSBASH_NO_PREDICT to disable it); the prompt is now drawn before the runspace finishes starting (startup type-ahead). (2) Hash-based transpile cache: startup .sh scripts transpile once and are cached on disk by content hash, with an in-memory LRU for repeated longer commands. (3) Bash-tool dogfood fixes: if/while/until conditions now test the command EXIT CODE rather than its output, so "if grep -q ..." and "if ! cmd" branch correctly; [ ... ] / test are silent (no stray True/False on stdout); every command resets the exit code on success (a trailing pwd no longer reports a stale 127); piping into "while read" now feeds the loop body; /dev/null as a file operand is an empty file instead of a crash; "cp -rf" bundled short flags are honored; and rm -rf / cp / mv / find -delete clear the read-only attribute so they no longer fail partway on Windows .git and node_modules trees. (4) grep gained --include / --exclude / --exclude-dir, -L/--files-without-match, -x/--line-regexp, -s/--no-messages, and -P/--perl-regexp. (5) "<cmd> --version" now identifies ps-bash across all commands. (6) Internals: emitted PowerShell is built through one shared builder and destructive filesystem operations through shared OS helpers, eliminating a class of one-off seam bugs (e.g. a negated-condition that took the wrong branch).

