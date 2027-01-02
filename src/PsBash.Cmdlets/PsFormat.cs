using System.Globalization;
using System.Management.Automation;

namespace PsBash.Cmdlets;

/// <summary>The order and the layout of <c>ps</c>'s rows.</summary>
internal static class PsFormat
{
    /// <summary>Sort phase: maps the <c>--sort</c> key to a <see cref="PsEntry"/>
    /// property and orders (ascending, or descending for a <c>-key</c> spec).
    /// A null key is a no-op; passes entries through unchanged.</summary>
    public static List<PsEntry> Sort(List<PsEntry> entries, string? sortKey, bool sortDescending)
    {
        if (sortKey == null) return entries;

        string propName = sortKey.ToLowerInvariant() switch
        {
            "pid" => "PID",
            "ppid" => "PPID",
            "cpu" or "%cpu" => "CPU",
            "mem" or "%mem" => "Memory",
            "rss" => "RSS",
            "vsz" => "VSZ",
            "user" => "User",
            "comm" => "ProcessName",
            "time" => "Time",
            _ => "PID",
        };
        IEnumerable<PsEntry> sorted = propName switch
        {
            "PID" => sortDescending ? entries.OrderByDescending(e => e.PID) : entries.OrderBy(e => e.PID),
            "PPID" => sortDescending ? entries.OrderByDescending(e => e.PPID) : entries.OrderBy(e => e.PPID),
            "CPU" => sortDescending ? entries.OrderByDescending(e => e.CPU) : entries.OrderBy(e => e.CPU),
            "Memory" => sortDescending ? entries.OrderByDescending(e => e.Memory) : entries.OrderBy(e => e.Memory),
            "RSS" => sortDescending ? entries.OrderByDescending(e => e.RSS) : entries.OrderBy(e => e.RSS),
            "VSZ" => sortDescending ? entries.OrderByDescending(e => e.VSZ) : entries.OrderBy(e => e.VSZ),
            "User" => sortDescending ? entries.OrderByDescending(e => e.User, StringComparer.Ordinal) : entries.OrderBy(e => e.User, StringComparer.Ordinal),
            "ProcessName" => sortDescending ? entries.OrderByDescending(e => e.ProcessName, StringComparer.Ordinal) : entries.OrderBy(e => e.ProcessName, StringComparer.Ordinal),
            "Time" => sortDescending ? entries.OrderByDescending(e => e.Time, StringComparer.Ordinal) : entries.OrderBy(e => e.Time, StringComparer.Ordinal),
            _ => entries,
        };
        return sorted.ToList();
    }

    /// <summary>Format/output phase: renders each entry's BashText (custom
    /// <c>-o</c> columns, BSD aux, or the terse default) as the typed
    /// <c>PsBash.PsEntry</c> PSObject.</summary>
    public static IEnumerable<PSObject> Rows(List<PsEntry> entries, PsOptions options)
    {
        string[]? columns = options.CustomFormat != null ? options.CustomFormat.Split(',') : null;

        foreach (var entry in entries)
        {
            // A process command line can carry embedded newlines (e.g. pwsh
            // -Command with a multi-line script reaches /proc/PID/cmdline with
            // real \n bytes). ps is line-oriented — one process per line — so
            // collapse any \r/\n into spaces before rendering. Otherwise the
            // single-line PsEntry's BashText becomes multi-line and downstream
            // line consumers (grep/sort/head) defensively split it into several
            // rows, fragmenting one process and dropping the typed PsEntry.
            // Real ps likewise never emits a multi-line entry.
            entry.Command = CollapseNewlines(entry.Command);
            entry.CommandLine = CollapseNewlines(entry.CommandLine);

            string bashText;
            if (columns != null)
            {
                bashText = FormatPsCustomLine(entry, columns);
            }
            else if (options.BsdAux || options.FullFormat)
            {
                bashText = FormatPsAuxLine(entry);
            }
            else
            {
                bashText = string.Format(CultureInfo.InvariantCulture,
                    "{0,7} {1,-7} {2,8} {3}", entry.PID, entry.TTY, entry.Time, entry.Command);
            }

            var pso = new PSObject();
            pso.TypeNames.Insert(0, "PsBash.PsEntry");
            pso.Properties.Add(new PSNoteProperty("PID", entry.PID));
            pso.Properties.Add(new PSNoteProperty("PPID", entry.PPID));
            pso.Properties.Add(new PSNoteProperty("User", entry.User));
            pso.Properties.Add(new PSNoteProperty("CPU", entry.CPU));
            pso.Properties.Add(new PSNoteProperty("Memory", entry.Memory));
            pso.Properties.Add(new PSNoteProperty("MemoryMB", entry.MemoryMB));
            pso.Properties.Add(new PSNoteProperty("VSZ", entry.VSZ));
            pso.Properties.Add(new PSNoteProperty("RSS", entry.RSS));
            pso.Properties.Add(new PSNoteProperty("TTY", entry.TTY));
            pso.Properties.Add(new PSNoteProperty("Stat", entry.Stat));
            pso.Properties.Add(new PSNoteProperty("Start", entry.Start));
            pso.Properties.Add(new PSNoteProperty("Time", entry.Time));
            pso.Properties.Add(new PSNoteProperty("Command", entry.Command));
            pso.Properties.Add(new PSNoteProperty("CommandLine", entry.CommandLine));
            pso.Properties.Add(new PSNoteProperty("ProcessName", entry.ProcessName));
            pso.Properties.Add(new PSNoteProperty("WorkingSet", entry.WorkingSet));
            pso.Properties.Add(new PSNoteProperty("BashText", bashText));
            yield return pso;
        }
    }

    /// <summary>
    /// Collapse embedded carriage returns / newlines into single spaces so a
    /// process's rendered line stays single-line (ps is one-process-per-line).
    /// </summary>
    private static string CollapseNewlines(string s)
        => string.IsNullOrEmpty(s) ? s : s.Replace('\r', ' ').Replace('\n', ' ');

    private static string FormatPsAuxLine(PsEntry e)
    {
        string startStr = e.Start.ToString("HH:mm", CultureInfo.InvariantCulture);
        return string.Format(CultureInfo.InvariantCulture,
            "{0,-8} {1,7} {2,4:F1} {3,4:F1} {4,7} {5,6} {6,-7} {7,-4} {8,5} {9,8} {10}",
            e.User, e.PID, e.CPU, e.Memory, e.VSZ, e.RSS, e.TTY, e.Stat, startStr, e.Time, e.Command);
    }

    private static string FormatPsCustomLine(PsEntry e, string[] columns)
    {
        var parts = new List<string>();
        foreach (var col in columns)
        {
            switch (col.Trim().ToLowerInvariant())
            {
                case "pid": parts.Add(string.Format(CultureInfo.InvariantCulture, "{0,7}", e.PID)); break;
                case "ppid": parts.Add(string.Format(CultureInfo.InvariantCulture, "{0,7}", e.PPID)); break;
                case "user": parts.Add(string.Format(CultureInfo.InvariantCulture, "{0,-8}", e.User)); break;
                case "%cpu":
                case "cpu": parts.Add(string.Format(CultureInfo.InvariantCulture, "{0,4:F1}", e.CPU)); break;
                case "%mem":
                case "mem": parts.Add(string.Format(CultureInfo.InvariantCulture, "{0,4:F1}", e.Memory)); break;
                case "vsz": parts.Add(string.Format(CultureInfo.InvariantCulture, "{0,7}", e.VSZ)); break;
                case "rss": parts.Add(string.Format(CultureInfo.InvariantCulture, "{0,6}", e.RSS)); break;
                case "tty": parts.Add(string.Format(CultureInfo.InvariantCulture, "{0,-7}", e.TTY)); break;
                case "stat": parts.Add(string.Format(CultureInfo.InvariantCulture, "{0,-4}", e.Stat)); break;
                case "start": parts.Add(string.Format(CultureInfo.InvariantCulture, "{0,5}",
                    e.Start.ToString("HH:mm", CultureInfo.InvariantCulture))); break;
                case "time": parts.Add(string.Format(CultureInfo.InvariantCulture, "{0,8}", e.Time)); break;
                case "command":
                case "cmd": parts.Add(e.Command); break;
                case "comm": parts.Add(e.ProcessName); break;
                case "args": parts.Add(e.CommandLine); break;
                default: parts.Add("?"); break;
            }
        }
        return string.Join(' ', parts);
    }
}
