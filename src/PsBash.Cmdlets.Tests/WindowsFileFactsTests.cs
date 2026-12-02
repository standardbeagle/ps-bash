using System.Buffers.Binary;
using System.Diagnostics;
using System.Globalization;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using PsBash.Core.Platform;
using Xunit;

namespace PsBash.Cmdlets.Tests;

/// <summary>
/// <see cref="WindowsFileFacts"/>: a directory's file ids, attributes and change times from one listing, and an entry's
/// link count and owner from one handle — instead of a <c>CreateFile</c> per fact per entry (four for every row of
/// <c>find -ls</c>, one or two for <c>ls -c</c> / <c>ls -n</c>). Oracle on Windows: the per-entry reads they replace
/// (<see cref="FileIdentity.TryGetInode"/>, <see cref="FileIdentity.TryGetLinkCount"/>, <c>GetAccessControl</c>).
/// REGRESSION (Windows, 10,000 entries): <c>ls -n</c> 7.8-11.4 s, <c>ls -lc</c> 8.8-11.1 s, <c>find -ls</c> 6.0-8.5 s.
/// The 2,000-entry guard COUNTS the handles opened (<see cref="FileFactOpens"/>), not the time taken: beside the parallel
/// classes <c>ls -n</c> measured 2.97 s for 0.82 s of its own work, so a time bound judged the box, not the opens.
/// </summary>
public class WindowsFileFactsTests : IDisposable, IClassFixture<SharedPwshFixture>
{
    private readonly string _dir;
    private readonly SharedPwshFixture _fixture;

    public WindowsFileFactsTests(SharedPwshFixture fixture)
    {
        _fixture = fixture;
        _dir = Path.Combine(Path.GetTempPath(), "psbash-winfacts-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_dir);
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { /* best effort */ }
    }

    /// <summary>Two FILE_ID_BOTH_DIR_INFO records, laid out as the documented structure (any OS).</summary>
    [Fact]
    public void Decode_ReadsEachRecord_AtItsDocumentedOffsets()
    {
        static byte[] Record(string name, ulong id, uint attrs, long change, bool last)
        {
            var nameBytes = Encoding.Unicode.GetBytes(name);
            var size = (104 + nameBytes.Length + 7) & ~7;
            var r = new byte[size];
            BinaryPrimitives.WriteUInt32LittleEndian(r, last ? 0u : (uint)size);
            BinaryPrimitives.WriteInt64LittleEndian(r.AsSpan(24), change - 10);      // LastWriteTime: not ctime
            BinaryPrimitives.WriteInt64LittleEndian(r.AsSpan(32), change);
            BinaryPrimitives.WriteUInt32LittleEndian(r.AsSpan(56), attrs);
            BinaryPrimitives.WriteUInt32LittleEndian(r.AsSpan(60), (uint)nameBytes.Length);
            BinaryPrimitives.WriteUInt64LittleEndian(r.AsSpan(96), id);
            nameBytes.CopyTo(r, 104);
            return r;
        }

        var t = new DateTime(2026, 11, 30, 10, 0, 0, DateTimeKind.Utc).ToFileTimeUtc();
        var buffer = Record("a.txt", 0x0001_0000_0000_002A, 0x20, t, last: false)
            .Concat(Record("Ünïcode dir", 7, 0x10 | 0x400, t + TimeSpan.TicksPerSecond, last: true))
            .Concat(new byte[64]) // the rest of the call's buffer: never read past the last record
            .ToArray();
        var into = new Dictionary<string, WindowsDirEntry>(StringComparer.Ordinal);
        WindowsFileFacts.Decode(buffer, into);

        Assert.Equal(2, into.Count);
        Assert.Equal(new WindowsDirEntry(0x0001_0000_0000_002A, 0x20, DateTime.FromFileTimeUtc(t)), into["a.txt"]);
        Assert.Equal(new WindowsDirEntry(7, 0x410, DateTime.FromFileTimeUtc(t + TimeSpan.TicksPerSecond)), into["Ünïcode dir"]);
    }

    [Fact]
    public void Decode_StopsAtARecordThatRunsPastTheBuffer()
    {
        var r = new byte[110];
        BinaryPrimitives.WriteUInt32LittleEndian(r.AsSpan(60), 400); // a name longer than what was returned
        var into = new Dictionary<string, WindowsDirEntry>();
        WindowsFileFacts.Decode(r, into);
        Assert.Empty(into);
    }

    [Fact]
    public void NotWindows_AnswersNothing()
    {
        if (OperatingSystem.IsWindows()) return;
        Assert.Null(WindowsFileFacts.TryReadDirectory(_dir));
        Assert.False(WindowsFileFacts.TryReadHandleFacts(_dir, true, true, out _, out _, out _));
        Assert.Null(new WindowsDirCache().Lookup(Path.Combine(_dir, "x")));
    }

    [Fact]
    public void TheListing_AndTheHandle_SayWhatThePerEntryReadsSaid()
    {
        if (!OperatingSystem.IsWindows()) return;
        var file = Path.Combine(_dir, "plain.txt");
        File.WriteAllText(file, "x");
        Directory.CreateDirectory(Path.Combine(_dir, "sub"));
        var hard = Path.Combine(_dir, "hard.txt");
        Assert.True(CreateHardLinkW(hard, file, IntPtr.Zero));

        var listing = WindowsFileFacts.TryReadDirectory(_dir);
        Assert.NotNull(listing);
        Assert.Contains(".", listing!.Keys);
        foreach (var name in new[] { "plain.txt", "sub", "hard.txt" })
        {
            var path = Path.Combine(_dir, name);
            var e = listing[name];
            Assert.True(FileIdentity.TryGetInode(path, out var inode), name);
            Assert.Equal(inode, e.FileId);
            Assert.Equal(name == "sub", (e.Attributes & 0x10) != 0);

            // ctime through a handle of its own (FindStat with no listings): the very same NTFS field.
            FileSystemInfo fsi = name == "sub" ? new DirectoryInfo(path) : new FileInfo(path);
            Assert.Equal(e.ChangeTime.ToLocalTime(), FindStat.Read(fsi, fsi, following: false).Ctime);

            Assert.True(WindowsFileFacts.TryReadHandleFacts(path, wantOwner: true, followLink: true,
                out var links, out var owner, out var group), name);
            if (name != "sub")
            {
                Assert.True(FileIdentity.TryGetLinkCount(path, out var expectLinks));
                Assert.Equal(expectLinks, links);
                Assert.Equal(2u, links);
            }
            FileSystemSecurity acl = name == "sub"
                ? new DirectoryInfo(path).GetAccessControl(AccessControlSections.Owner | AccessControlSections.Group)
                : new FileInfo(path).GetAccessControl(AccessControlSections.Owner | AccessControlSections.Group);
            Assert.Equal(acl.GetOwner(typeof(SecurityIdentifier))?.Value, owner);
            Assert.Equal(acl.GetGroup(typeof(SecurityIdentifier))?.Value, group);
        }

        // The cache answers from that listing, and nothing for a name the directory does not hold.
        var cache = new WindowsDirCache();
        Assert.Equal(listing["plain.txt"], cache.Lookup(file));
        Assert.Null(cache.Lookup(Path.Combine(_dir, "absent")));
    }

    [Fact]
    public void FindStat_WithListings_IsFindStat_WithoutThem()
    {
        if (!OperatingSystem.IsWindows()) return;
        File.WriteAllText(Path.Combine(_dir, "a.exe"), "x");
        File.WriteAllText(Path.Combine(_dir, "b.txt"), "xy");
        Directory.CreateDirectory(Path.Combine(_dir, "d"));
        var cache = new WindowsDirCache();
        foreach (var fsi in new DirectoryInfo(_dir).EnumerateFileSystemInfos())
        {
            var a = FindStat.Read(fsi, fsi, following: false);
            var b = FindStat.Read(fsi, fsi, following: false, cache);
            Assert.Equal((a.Mode, a.TypeChar, a.Size, a.Uid, a.Gid, a.User, a.Group, a.OwnerSid, a.GroupSid, a.Inode, a.Nlink, a.Ctime, a.Device),
                (b.Mode, b.TypeChar, b.Size, b.Uid, b.Gid, b.User, b.Group, b.OwnerSid, b.GroupSid, b.Inode, b.Nlink, b.Ctime, b.Device));
        }
    }

    /// <summary>ls -c / ls -n / find -ls over 2,000 Windows entries. Each used to open every entry two to four times;
    /// now it is one listing plus at most one handle an entry. Counted (every fact open under the directory goes through
    /// <see cref="FileFactOpens"/>), so the verdict is the number of opens, whatever the box's load.</summary>
    [Theory]
    [InlineData("Invoke-BashLs -c '{0}'")]
    [InlineData("Invoke-BashLs -lc '{0}'")]
    [InlineData("Invoke-BashLs -n '{0}'")]
    [InlineData("Invoke-BashFind '{0}' -ls")]
    public void TwoThousandEntries_AreNotOpenedOverAndOver(string script)
    {
        if (!OperatingSystem.IsWindows()) return;
        const int Entries = 2000;
        for (int i = 0; i < Entries; i++) File.WriteAllText(Path.Combine(_dir, $"f{i:D4}"), "");
        var pwsh = _fixture.AcquireFresh();
        var text = string.Format(CultureInfo.InvariantCulture, script, _dir.Replace("'", "''"));
        var opens = new System.Runtime.CompilerServices.StrongBox<long>();
        System.Collections.ObjectModel.Collection<System.Management.Automation.PSObject> n;
        using (FileFactOpens.Watch(_dir, opens))
        {
            n = pwsh.AddScript($"@({text}).Count").Invoke();
            pwsh.Commands.Clear();
        }
        Assert.True((int)n[0].BaseObject >= Entries);
        Assert.True(opens.Value >= 1, $"{text}: no fact open was counted, so the probe is not on this command's path");
        // One handle an entry, plus the directory's own listings and the directory entry itself.
        Assert.True(opens.Value <= Entries + 16,
            $"{text} opened {opens.Value} handles for {Entries} entries: per-entry opens are back");
    }

    [System.Runtime.InteropServices.DllImport("kernel32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode, SetLastError = true)]
    private static extern bool CreateHardLinkW(string link, string existing, IntPtr sec);
}
