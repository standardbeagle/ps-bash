using System.IO.Compression;
using System.Text.Json;

namespace PsBash.CorpusReplay;

/// <summary>One record of the extracted set; extract.py describes the kinds.</summary>
internal sealed record Event(string Kind, int Session, int Turn, string Id, string Model, string Text, int Code, bool Cut)
{
    public static IEnumerable<Event> Read(string path)
    {
        using var reader = new StreamReader(new GZipStream(File.OpenRead(path), CompressionMode.Decompress));
        while (reader.ReadLine() is { } line)
        {
            using var doc = JsonDocument.Parse(line);
            var o = doc.RootElement;
            string Str(string name) => o.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? Lenient(v) : "";
            var kind = Str("k");
            yield return new Event(kind, o.GetProperty("s").GetInt32(), o.GetProperty("n").GetInt32(), Str("id"), Str("m"),
                kind == "call" ? Str("cmd") : Str("text"),
                o.TryGetProperty("code", out var c) ? c.GetInt32() : 0,
                o.TryGetProperty("cut", out var t) && t.GetBoolean());
        }
    }

    // A transcript can hold half a surrogate pair, which GetString refuses.
    private static string Lenient(JsonElement v)
    {
        try { return v.GetString()!; }
        catch (InvalidOperationException) { return ""; }
    }
}
