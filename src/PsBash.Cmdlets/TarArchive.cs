using System.Formats.Tar;
using System.IO.Compression;
using System.Management.Automation;
using PsBash.Core;

namespace PsBash.Cmdlets;

/// <summary>
/// An archive <c>tar</c> reads (<c>-x</c>, <c>-t</c>): a file, or the pipeline's bytes for <c>-f -</c>. It opens and
/// decompresses, hands over the members the filter selects, and reports what is wrong with the archive as GNU does.
/// </summary>
internal sealed class TarArchive
{
    /// <summary>GNU's closing line when errors were reported but the run went on (a missing member, an unreadable source).</summary>
    internal const string FailureStatusLine = "tar: Exiting with failure status due to previous errors";

    /// <summary>GNU's closing line when it cannot go on at all (archive or list file cannot be opened, bad compression).</summary>
    internal const string NotRecoverableLine = "tar: Error is not recoverable: exiting now";

    private readonly PSCmdlet _cmdlet;
    private readonly string? _file;
    private readonly bool _stdio, _gzip;
    private readonly List<PSObject> _stdin;

    /// <param name="cmdlet">The running command.</param>
    /// <param name="file">The archive's path; not read under <paramref name="stdio"/>.</param>
    /// <param name="stdio">The archive is <paramref name="stdin"/>.</param>
    /// <param name="gzip"><c>-z</c>.</param>
    /// <param name="stdin">The pipeline records.</param>
    public TarArchive(PSCmdlet cmdlet, string? file, bool stdio, bool gzip, List<PSObject> stdin)
    {
        _cmdlet = cmdlet;
        _file = file;
        _stdio = stdio;
        _gzip = gzip;
        _stdin = stdin;
    }

    /// <summary>Calls <paramref name="member"/> for every selected member, in archive order; reports a bad archive and names not found.</summary>
    public void ReadMembers(TarMemberFilter filter, bool copyData, Action<TarEntry> member)
    {
        var owned = new List<IDisposable>();
        TarReader? reader = null;
        try
        {
            var tarStream = Open(owned);
            if (tarStream is null) return;
            reader = new TarReader(tarStream);

            TarEntry? entry;
            while ((entry = reader.GetNextEntry(copyData)) != null)
            {
                if (filter.Selects(entry.Name)) member(entry);
            }
            if (!DrainCompressed(tarStream)) { return; }
            ReportUnmatched(filter);
        }
        catch (Exception ex) when (ex is InvalidDataException or EndOfStreamException)
        {
            NotATarArchive();
        }
        catch (Exception ex)
        {
            if (FileSystemHelpers.IsPipelineStop(ex)) throw;
            FileSystemHelpers.WriteBashError(_cmdlet, $"tar: {ex.Message}");
            FileSystemHelpers.SetLastExitCode(_cmdlet, 1);
        }
        finally
        {
            reader?.Dispose();
            for (int i = owned.Count - 1; i >= 0; i--) owned[i].Dispose();
        }
    }

    /// <summary>
    /// Opens the archive for reading: a file, or the pipeline's bytes for <c>-f -</c>. A gzip stream is recognised by
    /// its magic bytes — silently for a file (GNU decompresses without <c>-z</c>), an error for stdin without <c>-z</c>
    /// (<c>Archive is compressed. Use -z option</c>); <c>-z</c> on data that is not gzip is GNU's gzip error. An empty
    /// archive is <c>This does not look like a tar archive</c>. Returns null after reporting (exit 2).
    /// </summary>
    private Stream? Open(List<IDisposable> owned)
    {
        Stream raw;
        if (_stdio)
        {
            var ms = new MemoryStream();
            var encoder = new RecordByteEncoder();
            foreach (var item in _stdin) encoder.Encode(item, bytes => ms.Write(bytes));
            encoder.Finish(bytes => ms.Write(bytes));
            ms.Position = 0;
            raw = ms;
        }
        else
        {
            if (!File.Exists(_file))
            {
                FileSystemHelpers.WriteBashError(_cmdlet, $"tar: {_file}: Cannot open: No such file or directory");
                FileSystemHelpers.WriteStderr(_cmdlet, NotRecoverableLine);
                FileSystemHelpers.SetLastExitCode(_cmdlet, 2);
                return null;
            }
            raw = BashFileSystem.OpenRead(_file!);
        }
        owned.Add(raw);

        Span<byte> magic = stackalloc byte[2];
        int got = raw.Read(magic);
        raw.Position = 0;
        bool isGzip = got == 2 && magic[0] == 0x1f && magic[1] == 0x8b;

        if (_gzip && !isGzip)
        {
            FileSystemHelpers.WriteBashError(_cmdlet, "gzip: stdin: not in gzip format");
            FileSystemHelpers.WriteStderr(_cmdlet, "tar: Child returned status 1");
            FileSystemHelpers.WriteStderr(_cmdlet, NotRecoverableLine);
            FileSystemHelpers.SetLastExitCode(_cmdlet, 2);
            return null;
        }
        if (isGzip && !_gzip && _stdio)
        {
            FileSystemHelpers.WriteBashError(_cmdlet, "tar: Archive is compressed. Use -z option");
            FileSystemHelpers.WriteStderr(_cmdlet, NotRecoverableLine);
            FileSystemHelpers.SetLastExitCode(_cmdlet, 2);
            return null;
        }
        if (!isGzip && raw.Length == 0)
        {
            NotATarArchive();
            return null;
        }
        if (!isGzip) return raw;
        var gz = GzipIntegrity.OpenDecoder(raw);
        owned.Add(gz);
        return gz;
    }

    private void NotATarArchive()
    {
        FileSystemHelpers.WriteBashError(_cmdlet, "tar: This does not look like a tar archive");
        FileSystemHelpers.WriteStderr(_cmdlet, FailureStatusLine);
        FileSystemHelpers.SetLastExitCode(_cmdlet, 2);
    }

    /// <summary>After list/extract: every member name that selected nothing is <c>tar: X: Not found in archive</c>, and the run fails (exit 2).</summary>
    private void ReportUnmatched(TarMemberFilter filter)
    {
        bool any = false;
        foreach (var name in filter.Unmatched())
        {
            FileSystemHelpers.WriteStderr(_cmdlet, $"tar: {name}: Not found in archive");
            any = true;
        }
        if (!any) return;
        FileSystemHelpers.WriteStderr(_cmdlet, FailureStatusLine);
        FileSystemHelpers.SetLastExitCode(_cmdlet, 2);
    }

    /// <summary>
    /// After the last member, read the rest of a compressed archive so the decoder validates its trailer
    /// (CRC32/ISIZE). The tar reader stops at the end marker, so a truncated or corrupt gzip would otherwise
    /// be accepted. Returns false (exit 2 reported) when the stream is bad.
    /// </summary>
    private bool DrainCompressed(Stream tarStream)
    {
        if (tarStream.CanSeek) { return true; }
        try
        {
            tarStream.CopyTo(Stream.Null);
            return true;
        }
        catch (Exception ex) when (ex is InvalidDataException or EndOfStreamException)
        {
            bool truncated = ex is EndOfStreamException || ex.Message.Contains("end of file", StringComparison.OrdinalIgnoreCase);
            FileSystemHelpers.WriteBashError(_cmdlet, truncated
                ? "gzip: stdin: unexpected end of file"
                : "gzip: stdin: invalid compressed data--crc error");
            FileSystemHelpers.WriteStderr(_cmdlet, "tar: Child returned status 1");
            FileSystemHelpers.WriteStderr(_cmdlet, NotRecoverableLine);
            FileSystemHelpers.SetLastExitCode(_cmdlet, 2);
            return false;
        }
    }

    /// <summary>
    /// GNU's fatal <c>-C DIR</c> check: DIR must be an existing directory (tar chdirs, it never creates it).
    /// Reports <c>tar: DIR: Cannot open: No such file or directory</c> (or <c>Not a directory</c>) and the
    /// not-recoverable line, exit 2, and returns true.
    /// </summary>
    internal static bool ChangeDirFails(PSCmdlet cmdlet, string typed, string resolved)
    {
        if (Directory.Exists(resolved)) return false;
        string why = File.Exists(resolved) ? "Not a directory" : "No such file or directory";
        FileSystemHelpers.WriteBashError(cmdlet, $"tar: {typed}: Cannot open: {why}");
        FileSystemHelpers.WriteStderr(cmdlet, NotRecoverableLine);
        FileSystemHelpers.SetLastExitCode(cmdlet, 2);
        return true;
    }
}
