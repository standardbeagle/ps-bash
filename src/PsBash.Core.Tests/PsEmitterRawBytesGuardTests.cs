using System;
using System.Buffers;
using System.IO;
using System.Text;
using Xunit;

namespace PsBash.Core.Tests;

/// <summary>
/// <c>PsEmitter.cs</c> holds three raw 0x85 bytes, in two comment lines: they are not UTF-8, so an editor or script that
/// reads the file as text and writes it back turns each into U+FFFD (or, reading it as Latin-1 or Windows-1252, into
/// another character) in lines nobody meant to change. Edit the file as bytes (CONTRIBUTING.md, "Editing PsEmitter.cs").
/// Oracle note (qa-rubric Directive 1): a repo-structure invariant with no bash equivalent.
/// </summary>
public class PsEmitterRawBytesGuardTests
{
    private const int Expected = 3;

    [Fact]
    public void PsEmitter_KeepsItsRawBytes()
    {
        var found = CountLone0x85(File.ReadAllBytes(
            Path.Combine(RepoRoot(), "src", "PsBash.Transpiler", "Parser", "PsEmitter.cs")));
        Assert.True(found == Expected,
            $"PsEmitter.cs holds {found} raw 0x85 bytes, not {Expected}: the file was rewritten as text. Restore those "
            + "comment lines and edit the file as bytes. If you removed the bytes on purpose, delete this test and the "
            + "section \"Editing PsEmitter.cs\" in CONTRIBUTING.md.");
    }

    [Theory]
    [InlineData(new byte[] { (byte)'a', 0x85, (byte)'b', 0x85 }, 2)]
    [InlineData(new byte[] { 0xE2, 0x80, 0x85 }, 0)]       // U+2005: 0x85 as its last byte
    [InlineData(new byte[] { 0xC2, 0x85 }, 0)]             // U+0085 encoded
    [InlineData(new byte[] { 0xEF, 0xBF, 0xBD }, 0)]       // U+FFFD, what a text rewrite leaves
    [InlineData(new byte[] { 0xE2, 0x80, 0x85, 0x85 }, 1)] // a raw one straight after a valid character
    public void CountLone0x85_SkipsValidUtf8(byte[] bytes, int expected) => Assert.Equal(expected, CountLone0x85(bytes));

    private static int CountLone0x85(ReadOnlySpan<byte> bytes)
    {
        var count = 0;
        while (!bytes.IsEmpty)
        {
            if (Rune.DecodeFromUtf8(bytes, out _, out var length) != OperationStatus.Done && bytes[0] == 0x85) count++;
            bytes = bytes[length..];
        }
        return count;
    }

    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        for (var i = 0; i < 12 && dir is not null; i++)
        {
            if (File.Exists(Path.Combine(dir.FullName, "CLAUDE.md")))
                return dir.FullName;
            dir = dir.Parent;
        }
        throw new InvalidOperationException("Repo root (the dir with CLAUDE.md) not found.");
    }
}
