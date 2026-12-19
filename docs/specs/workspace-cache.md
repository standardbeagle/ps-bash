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

Every read stats the file. A hit needs the same length, last-write time, attributes and (off Windows) permission bits as
when the bytes were read. Anything else is read again.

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

## Measurements (2026-12-19)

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
