# Workspace Cache

Status: implemented in `PsBash.Cmdlets` (`WorkspaceCache.cs`, `BashFileSystem.cs`, tree walkers).

## 1. Workspace cache

The cache lives in the host process (static `WorkspaceCache.Default`), so it survives across commands in a warm
daemon (back-to-back `ps-bash -c` calls). It has two bounded LRUs:

| Tier | Key | Value | Bound |
|---|---|---|---|
| Content | absolute normalized path | raw bytes + length + last-write ticks | default 64 MB total (`PSBASH_WORKSPACE_CACHE_BYTES`), 512 KB per file (`PSBASH_WORKSPACE_CACHE_FILE_BYTES`) |
| Directory listing | absolute normalized directory | `(Name, FullName, IsDirectory, IsSymlink)` entries | 4096 directories |

Configuration: `PSBASH_NO_CACHE=1` or `PSBASH_WORKSPACE_CACHE_DISABLED=1` disables both tiers; `PSBASH_WORKSPACE_CACHE_BYTES`
and `PSBASH_WORKSPACE_CACHE_FILE_BYTES` override the size bounds.

### Content tier

`BashFileSystem.OpenRead` consults `WorkspaceCache.TryOpenRead` after `RedirectFileWriter.FlushPending()`. Only small
regular files are cached (a file over the per-file limit streams from disk as before); reparse points/symlinks bypass
the cache so a target swap cannot serve stale bytes. Without a covering watcher a hit is validated against the
file's current length and last-write time, so changes made by another process are observed. When a Windows watcher
covers the path, the watcher's proactive eviction is authoritative and hits skip the per-file stat (zero-syscall
fast path). A miss falls through to the original `FileStream` so exceptions, streaming memory bounds
and exact error text are unchanged.
The same choke point feeds `cat`, `head`, `tail`, `wc`, `grep`, `rg`, `sed`, `awk`, `sort`, `sha*sum`, etc.

### Directory/tree tier

`BashFileSystem.GetDirectoryEntries` feeds the recursive walkers (`BashFileSystem.EnumerateSearchFiles` for
`grep -r`, `RgWalker` for `rg`). On Windows a `FileSystemWatcher` on the searched root uses
`ReadDirectoryChangesW`; directory listings are only cached while a covering watcher is active. Other platforms (or a
watcher that cannot start) degrade gracefully to always walking the directory, while content hits still validate by
stat. At most 8 watched roots are kept (LRU); evicting a watcher drops its cached listings.

Watcher events invalidate proactively: `Changed` drops the file's content and any cached listing for that path;
`Created`/`Deleted`/`Renamed` drop content and listings under the path and the parent directory's listing; a watcher
`Error` (buffer overflow) clears both tiers. Content metadata validation remains the final consistency check when no
watcher covers the path.

### Explicit invalidation from write paths

The cache is synchronous with every command's own mutations through `WorkspaceCache.NotifyWrite` /
`NotifyEntryChange` / `NotifyTree`:

- redirects, `tee`, `sort -o`, `awk print >`, `find -fprint*`, `uniq OUTPUT` and `sed w` via
  `RedirectFileWriter.OpenFile` / `BashRuntime.WriteRawText` / direct writers;
- `rm`, `rmdir`, `mkdir`, `find -delete`, `cp`, `mv`, `ln`, `touch`, `chmod`/ACL changes that affect metadata,
  `install`, `sed -i`, `split`, `gzip`/`gunzip`, `tar -x`, `mktemp` and backup renames via the shared helpers
  (`FileSystemHelpers.DeleteFileForce`/`DeleteDirectoryForce`, `FileTransfer`, `FileLinks`, `BackupControl`) and the
  individual cmdlets' write sites;
- external process writes (e.g. `git`, `ffmpeg`, another shell) are covered by content metadata validation and, for
  directory listings on Windows, by the watcher. On non-Windows directory listings are not cached, so a new/deleted
  entry is always seen by the next walk.

Keys are absolute paths, so different cwd/root values never share an entry. Tests: `WorkspaceCacheTests`
(content hit, external rewrite, per-file cap, total-byte LRU eviction, path isolation, explicit invalidation, Windows
watcher invalidation) and `WorkspaceCacheCommandTests` (write→read visibility in one host).
