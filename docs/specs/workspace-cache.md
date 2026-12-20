# Workspace Cache

Status: implemented in `PsBash.Cmdlets/WorkspaceCache.cs`, used by `BashFileSystem.OpenRead`.

The cache keeps small files' bytes in the host process, so back-to-back `ps-bash -c` calls in a warm daemon that read
the same files (`rg`, `grep -r`, `cat`) skip opening them again. It is an LRU keyed by absolute path.

| Setting | Default |
|---|---|
| `PSBASH_WORKSPACE_CACHE_BYTES`: total size | 64 MB |
| `PSBASH_WORKSPACE_CACHE_FILE_BYTES`: largest file kept | 512 KB |
| `PSBASH_NO_CACHE=1` or `PSBASH_WORKSPACE_CACHE_DISABLED=1` | off |

## When a hit counts

A hit needs the same length, last-write time, attributes and (off Windows) permission bits as when the bytes were read.
Anything else is read again. Where those details come from depends on who asks:

| Reader | Windows | Linux, macOS |
|---|---|---|
| `rg`, `grep -r` (files found by the walk) | The directory listing | The file (listings hold names only) |
| The same with `--no-index` | The file | The file |
| A file named on the command line, `cat`, everything else | The file | The file |

### The listing can lag (Windows)

NTFS keeps a copy of each file's size and time in its directory, and can update it late. Measured on Windows 11 (NTFS,
Defender on, 40 files per case):

| Case | Listings out of date |
|---|---|
| A program keeps a log open and appends to it again | 40 of 40, still so 5 s later |
| The same, after anything asked for the file's size, read it, or closed it | 0 of 40 |
| A file changed through another of its hard links | 40 of 40 at once, 0 of 40 after 5 s |

Taking the listing's word saves a request per file, so a tree search accepts that a cached file may be missing its latest
change in those cases. Use `--no-index` when the search must see a file another program is still writing; asking the file
also brings its listing up to date. The direct check does notice a same-size overwrite in a file that is still open.

What the cache stores is the opened file's own details, never the listing's. A listing that already lags therefore differs
from them, and the file is read again each time. The gap is a file that was cached while the listing was right and is
written afterwards by a program that keeps it open.

- **No watcher.** `FileSystemWatcher` events arrive some time after the write. A hit that trusted the watcher instead of
  a stat could return bytes another process had already replaced.
- **A file written in the last 2 seconds is read but not kept.** A second write of the same length inside one timestamp
  tick would not change the stat.
- **Zero-length files take the normal open.** `/proc` files, devices and FIFOs report length 0 whatever they hold.
- **Symlinks take the normal open.** The target can change while the link does not.
- **A file that changes while it is read is not returned from the cache.** The caller opens it normally.

On any failure the cache returns nothing and the caller's own open produces the error.

## ps-bash's own writes

Commands that write, move or delete call `WorkspaceCache.NotifyWrite`, `NotifyEntryChange` or `NotifyTree`. The stat
already catches ordinary writes; these calls cover the ones that put the old time back (`cp -p`, `touch -r`, `tar -x`).
Another process that rewrites a file at the same length and then restores its old time is not noticed.

## Directory listings

`BashFileSystem.GetDirectoryEntries` lists a directory once for the tree walkers (`grep -r`, `rg`) and is not cached, so a
new or deleted file is always seen by the next search.

## Scanning in parallel

`Cmdlets/ScanAhead.cs`. Output order never depends on the threads.

- **Directories:** `rg`, `grep -r`, `find`, `du` and `tree` list the next directories (at most 32) ahead of the walk.
  `find` does not under `-delete`, `-exec`, `-ok`, `-prune` or `-xdev`, nor `du` under `-x` or `--exclude`: there the walk
  may change the tree, or must not touch part of it.
- **Files:** `rg` and `grep -r` read files up to 256 KB ahead, at most 64 at a time after the first eight. Larger files,
  pipes and devices are read when their turn comes. Each file is opened once, for the binary probe, the size and the text.

## `--no-index`

A ps-bash extension of `rg`, `grep`, `find`, `ls`, `du` and `tree`: size and time come from each file instead of the
directory listing. It costs one request per file on Windows and changes nothing elsewhere. `tree` accepts it and prints
the same, as it shows names only. It has no abbreviation, so `grep --no-i` is still `--no-ignore-case`.

## Measurements: parallel scan (2026-12-20)

Median ms in a warm session; same machine and method as below. Windows 8 rounds, Linux 5.

| | `rg`, 2,000 files | `rg`, 12,000 | `grep -r`, 12,000 | `rg`, 8,000 in one folder | `find -size`, 12,000 | `du`, 12,000 |
|---|---|---|---|---|---|---|
| Windows, v0.15.10 | 309 | 1535 | 1244 | 1044 | 305 | 908 |
| Windows, parallel | 174 | 497 | 580 | 364 | 301 | 961 |
| Windows, parallel, `--no-index` | 165 | 620 | 695 | 458 | 861 | 1306 |
| Linux, v0.15.10 | 386 | 1228 | 904 | 725 | 577 | 246 |
| Linux, parallel | 337 | 806 | 935 | 794 | 595 | 209 |
| Linux, ripgrep itself | 18 | 51 | | 47 | | |

The first search of 1,000 files nothing had opened yet took 6 to 7 s on Windows, against 12 to 13 s with v0.15.10.
Reading in parallel and opening each file once gives most of the gain; trusting the listing adds about 0.12 s per 12,000
files for `rg` and `grep -r`. Against ripgrep, file access cannot explain the gap; matching and output run on one thread (not profiled).

## Measurements: first version (2026-12-19)

Median ms for a repeated command in a warm session. One 6-core machine, Windows with Defender on and WSL2; versions
interleaved, 15 rounds on Linux, 8 on Windows. Files are about 2 KB. "Watcher" is the first version of the cache, which
also cached listings and trusted `FileSystemWatcher` instead of a stat.

| | `rg`, 2,000 files | `rg`, 12,000 files | `grep -r`, 12,000 files | `rg`, 8,000 files in one folder |
|---|---|---|---|---|
| Windows, v0.15.8 | 877 | 4557 | 3525 | 2897 |
| Windows, this cache | 507 | 2343 | 1922 | 1381 |
| Windows, watcher | 400 | 1269 | 883 | 1042 |
| Linux, v0.15.8 | 211 | 589 | 647 | 465 |
| Linux, this cache | 183 | 499 | 535 | 350 |
| Linux, watcher | 193 | 675 | 607 | 455 |

- The watcher version was faster on Windows and could return stale results. It was no faster than v0.15.8 on Linux
  beyond the noise.
- Larger listing buffers (`EnumerationOptions.BufferSize` 16 KB and 64 KB, against the default 4 KB) made no clear difference.

Tests: `WorkspaceCacheTests`, `WorkspaceCacheCommandTests`.
