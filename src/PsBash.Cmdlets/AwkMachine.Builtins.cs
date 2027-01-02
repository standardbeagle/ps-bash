using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using PsBash.Core;

namespace PsBash.Cmdlets;

// awk's builtin functions, getline, close and system.
internal sealed partial class AwkMachine
{
    // ── builtin functions ────────────────────────────────────────────────────

    private AwkValue EvalCall(Call call)
    {
        if (call.Indirect) return CallIndirect(call);
        switch (call.Name)
        {
            case "length": return BuiltinLength(call.Args);
            case "substr": return BuiltinSubstr(call.Args);
            case "index": return BuiltinIndex(call.Args);
            case "split": return BuiltinSplit(call.Args);
            case "sub": return BuiltinSubGsub(call.Args, global: false);
            case "gsub": return BuiltinSubGsub(call.Args, global: true);
            case "match": return BuiltinMatch(call.Args);
            case "sprintf": return BuiltinSprintf(call.Args);
            case "tolower": return AwkValue.Str(Arg(call, 0).ToLowerInvariant());
            case "toupper": return AwkValue.Str(Arg(call, 0).ToUpperInvariant());
            case "sin": return AwkValue.Number(Math.Sin(ArgN(call, 0)));
            case "cos": return AwkValue.Number(Math.Cos(ArgN(call, 0)));
            case "atan2": return AwkValue.Number(Math.Atan2(ArgN(call, 0), ArgN(call, 1)));
            case "exp": return AwkValue.Number(Math.Exp(ArgN(call, 0)));
            case "log": return AwkValue.Number(Math.Log(ArgN(call, 0)));
            case "sqrt": return AwkValue.Number(Math.Sqrt(ArgN(call, 0)));
            case "int": return AwkValue.Number(Math.Truncate(ArgN(call, 0)));
            case "rand": return AwkValue.Number(_rand.NextDouble());
            case "srand": return BuiltinSrand(call.Args);
            case "systime": return AwkValue.Number(DateTimeOffset.UtcNow.ToUnixTimeSeconds());
            case "strftime": return BuiltinStrftime(call.Args);
            case "system": return BuiltinSystem(Arg(call, 0));
            case "close": return BuiltinClose(Arg(call, 0));
            case "fflush": return BuiltinFflush(call.Args);
            default:
                if (_prog.Functions.TryGetValue(call.Name, out var fn)) return CallUser(fn, call.Args);
                throw new AwkInterpreter.AwkSyntaxException($"awk: fatal: function `{call.Name}' not defined");
        }
    }

    // ── getline / close / system ─────────────────────────────────────────────

    /// <summary>
    /// Effects per form (gawk 5.2.1 and mawk agree; POSIX's text also lists NR for <c>cmd | getline</c>,
    /// neither implementation does it):
    /// <c>getline</c> = $0 NF NR FNR · <c>getline v</c> = v NR FNR ·
    /// <c>getline &lt; f</c> = $0 NF · <c>getline v &lt; f</c> = v ·
    /// <c>cmd | getline</c> = $0 NF · <c>cmd | getline v</c> = v.
    /// Returns 1 (a record was read), 0 (end of input), -1 (cannot open / start).
    /// </summary>
    private AwkValue EvalGetline(GetlineExpr g)
    {
        string? record;
        switch (g.Source)
        {
            case GetlineSource.Main:
                record = MainInput?.Next(RecordSeparator, out _rt);
                if (record is null) return AwkValue.Number(0);
                _nr++;
                _fnr++;
                break;

            case GetlineSource.File:
            {
                var stream = OpenFileStream(Eval(g.Operand!).ToStr(Convfmt));
                if (stream is null) return AwkValue.Number(-1);
                record = stream.Next(RecordSeparator, out _rt);
                if (record is null) return AwkValue.Number(0);
                break;
            }

            default: // Command
            {
                var stream = OpenCommandStream(Eval(g.Operand!).ToStr(Convfmt));
                if (stream is null) return AwkValue.Number(-1);
                record = stream.Next(RecordSeparator, out _rt);
                if (record is null) return AwkValue.Number(0);
                break;
            }
        }

        if (g.Target is null) SetRecord(record);
        else SetLvalue(g.Target, AwkValue.StrNum(record));
        return AwkValue.Number(1);
    }

    private IAwkLineStream? OpenFileStream(string name)
    {
        if (Sandbox) throw new AwkInterpreter.AwkRuntimeException(SandboxRedirection);
        if (_fileStreams.TryGetValue(name, out var open)) return open;

        IAwkLineStream? stream;
        if (FileSystemHelpers.IsStdinOperand(name))
            stream = StdinInput is null ? null : new AwkSourceStream(StdinInput);
        else
            stream = AwkFileStream.TryOpen(ResolvePath(name));

        if (stream is not null) _fileStreams[name] = stream;
        return stream;
    }

    private IAwkLineStream? OpenCommandStream(string command)
    {
        if (Sandbox) throw new AwkInterpreter.AwkRuntimeException(SandboxRedirection);
        if (_cmdStreams.TryGetValue(command, out var open)) return open;
        FlushAllOutputs(); // the command may read what this program just wrote
        var stream = Shell?.Start(command);
        if (stream is not null) { stream.WriteStderr = WriteStderr; _cmdStreams[command] = stream; }
        return stream;
    }

    /// <summary>
    /// <c>close(name)</c>: ends the file or command stream of that name so the next getline starts over.
    /// Returns 0 for a file, a command's exit status, -1 when nothing by that name is open.
    /// </summary>
    private AwkValue BuiltinClose(string name)
    {
        bool any = false;
        int status = 0;
        if (_outputs.Remove(name, out var o))
        {
            _outputOrder.Remove(name);
            status = o.Close();
            any = true;
        }
        if (_fileStreams.Remove(name, out var f)) { status = f.Close(); any = true; }
        if (_cmdStreams.Remove(name, out var c)) { status = c.Close(); any = true; }
        return AwkValue.Number(any ? status : -1);
    }

    /// <summary>
    /// <c>fflush()</c> publishes every output; <c>fflush(name)</c> the one open output called
    /// <paramref name="args"/>[0] — 0, or -1 when no such output is open.
    /// </summary>
    private AwkValue BuiltinFflush(List<AwkExpr> args)
    {
        if (args.Count == 0) { FlushAllOutputs(); return AwkValue.Number(0); }
        string name = Eval(args[0]).ToStr(Convfmt);
        if (!_outputs.TryGetValue(name, out var sink)) return AwkValue.Number(-1);
        if (sink is AwkStdoutSink) _stdout.FlushHeld();
        sink.Flush();
        return AwkValue.Number(0);
    }

    /// <summary>
    /// <c>system(cmd)</c>: runs <paramref name="command"/> to completion through ps-bash and returns its
    /// exit status; its stdout joins awk's own output at this point (stderr goes to the error stream).
    /// </summary>
    private AwkValue BuiltinSystem(string command)
    {
        if (Sandbox) throw new AwkInterpreter.AwkRuntimeException("fatal: 'system' function not allowed in sandbox mode");
        if (Shell is null) return AwkValue.Number(-1);
        FlushAllOutputs(); // gawk flushes every output before it runs the command
        BashRuntime.ChildProcessResult r;
        try { r = Shell.Run(command); }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            return AwkValue.Number(-1);
        }
        if (r.Stdout.Length > 0) _stdout.WriteThrough(r.Stdout.Replace("\r\n", "\n"));
        if (r.Stderr.Length > 0) WriteStderr(r.Stderr.Replace("\r\n", "\n"));
        return AwkValue.Number(r.TimedOut ? 124 : r.ExitCode);
    }

    private string Arg(Call c, int i) => i < c.Args.Count ? Eval(c.Args[i]).ToStr(Convfmt) : "";
    private double ArgN(Call c, int i) => i < c.Args.Count ? Eval(c.Args[i]).ToNumber() : 0;

    private AwkValue BuiltinLength(List<AwkExpr> args)
    {
        if (args.Count == 0) return AwkValue.Number(_fields[0].Length);
        if (args[0] is VarRef vr && IsArrayName(vr.Name))
            return AwkValue.Number(GetArray(vr.Name).Count);
        return AwkValue.Number(Eval(args[0]).ToStr(Convfmt).Length);
    }

    private AwkValue BuiltinSubstr(List<AwkExpr> args)
    {
        if (args.Count < 2) return AwkValue.Str("");
        string str = Eval(args[0]).ToStr(Convfmt);
        double mD = Math.Truncate(Eval(args[1]).ToNumber());
        double start1 = mD;
        double end1;
        if (args.Count >= 3)
        {
            double lenD = Math.Truncate(Eval(args[2]).ToNumber());
            end1 = start1 + lenD;
        }
        else
        {
            end1 = str.Length + 1;
        }
        double lo = Math.Max(1, start1);
        double hi = Math.Min(str.Length + 1, end1);
        if (hi <= lo) return AwkValue.Str("");
        int from = (int)lo - 1;
        int count = (int)(hi - lo);
        return AwkValue.Str(str.Substring(from, count));
    }

    private AwkValue BuiltinIndex(List<AwkExpr> args)
    {
        if (args.Count < 2) return AwkValue.Number(0);
        string s = Eval(args[0]).ToStr(Convfmt);
        string t = Eval(args[1]).ToStr(Convfmt);
        return AwkValue.Number(s.IndexOf(t, StringComparison.Ordinal) + 1);
    }

    private AwkValue BuiltinSplit(List<AwkExpr> args)
    {
        if (args.Count < 2 || args[1] is not VarRef arrRef) return AwkValue.Number(0);
        string s = Eval(args[0]).ToStr(Convfmt);
        var arr = GetArray(arrRef.Name);
        arr.Clear();

        List<string> parts;
        if (args.Count >= 3)
        {
            if (args[2] is RegexLit rl) parts = SplitWithFS(s, rl.Pattern, true);
            else parts = SplitWithFS(s, Eval(args[2]).ToStr(Convfmt), false);
        }
        else
        {
            parts = SplitWithFS(s, _vars["FS"].ToStr(Convfmt), false);
        }

        for (int i = 0; i < parts.Count; i++)
            arr[(i + 1).ToString(CultureInfo.InvariantCulture)] = AwkValue.StrNum(parts[i]);
        return AwkValue.Number(parts.Count);
    }

    private AwkValue BuiltinSubGsub(List<AwkExpr> args, bool global)
    {
        if (args.Count < 2) return AwkValue.Number(0);
        string pattern = args[0] is RegexLit rl ? rl.Pattern : Eval(args[0]).ToStr(Convfmt);
        string repl = Eval(args[1]).ToStr(Convfmt);
        AwkExpr targetExpr = args.Count >= 3 ? args[2] : DollarZero;
        string input = GetLvalue(targetExpr).ToStr(Convfmt);

        var regex = GetRegex(pattern);
        int count = 0;
        string result;
        if (global)
        {
            result = regex.Replace(input, m => { count++; return BuildReplacement(repl, m.Value); });
        }
        else
        {
            result = regex.Replace(input, m => { count++; return BuildReplacement(repl, m.Value); }, 1);
        }

        if (count > 0 && IsAssignable(targetExpr))
            SetLvalue(targetExpr, AwkValue.Str(result));
        return AwkValue.Number(count);
    }

    private static readonly FieldRef DollarZero = new() { Index = new NumLit { Value = 0 } };

    private static bool IsAssignable(AwkExpr e) => e is VarRef or FieldRef or ArrayRef
        || (e is Grouping g && IsAssignable(g.Inner));

    /// <summary>Resolve awk replacement specials: <c>&amp;</c> = whole match, <c>\&amp;</c> = literal &amp;.</summary>
    private static string BuildReplacement(string repl, string matched)
    {
        var sb = new StringBuilder();
        for (int i = 0; i < repl.Length; i++)
        {
            char c = repl[i];
            if (c == '\\' && i + 1 < repl.Length)
            {
                char nx = repl[i + 1];
                if (nx == '&') { sb.Append('&'); i++; continue; }
                if (nx == '\\') { sb.Append('\\'); i++; continue; }
                sb.Append('\\');
                continue;
            }
            if (c == '&') { sb.Append(matched); continue; }
            sb.Append(c);
        }
        return sb.ToString();
    }

    private AwkValue BuiltinMatch(List<AwkExpr> args)
    {
        if (args.Count < 2) return AwkValue.Number(0);
        string s = Eval(args[0]).ToStr(Convfmt);
        string pattern = args[1] is RegexLit rl ? rl.Pattern : Eval(args[1]).ToStr(Convfmt);
        var m = GetRegex(pattern).Match(s);
        if (m.Success)
        {
            _rstart = m.Index + 1;
            _rlength = m.Length;
        }
        else
        {
            _rstart = 0;
            _rlength = -1;
        }
        _vars["RSTART"] = AwkValue.Number(_rstart);
        _vars["RLENGTH"] = AwkValue.Number(_rlength);
        if (args.Count >= 3 && args[2] is VarRef arrRef) FillMatchArray(GetArray(arrRef.Name), m);
        return AwkValue.Number(_rstart);
    }

    /// <summary>
    /// gawk's <c>match(s, re, arr)</c>: arr[n] is group n's text (0 = the whole match), with arr[n,"start"] and
    /// arr[n,"length"]; a group that took no part in the match gets no entries, and a failed match leaves arr empty.
    /// </summary>
    private void FillMatchArray(Dictionary<string, AwkValue> arr, System.Text.RegularExpressions.Match m)
    {
        arr.Clear();
        if (!m.Success) return;
        string sep = Subsep;
        for (int i = 0; i < m.Groups.Count; i++)
        {
            var g = m.Groups[i];
            if (!g.Success) continue;
            string n = i.ToString(CultureInfo.InvariantCulture);
            arr[n] = AwkValue.StrNum(g.Value);
            arr[n + sep + "start"] = AwkValue.Number(g.Index + 1);
            arr[n + sep + "length"] = AwkValue.Number(g.Length);
        }
    }

    private AwkValue BuiltinSprintf(List<AwkExpr> args)
    {
        if (args.Count == 0) return AwkValue.Str("");
        string fmt = Eval(args[0]).ToStr(Convfmt);
        var vals = new List<AwkValue>(args.Count - 1);
        for (int i = 1; i < args.Count; i++) vals.Add(Eval(args[i]));
        return AwkValue.Str(AwkPrintf.Format(fmt, vals, Convfmt));
    }

    private AwkValue BuiltinSrand(List<AwkExpr> args)
    {
        double prev = _prevSeed;
        double seed = args.Count >= 1 ? Eval(args[0]).ToNumber() : DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        _prevSeed = seed;
        _rand = new Random(unchecked((int)(long)seed));
        return AwkValue.Number(prev);
    }

    private AwkValue BuiltinStrftime(List<AwkExpr> args)
    {
        string fmt = args.Count >= 1 ? Eval(args[0]).ToStr(Convfmt) : "%a %b %e %H:%M:%S %Z %Y";
        DateTime dt;
        if (args.Count >= 2)
            dt = DateTimeOffset.FromUnixTimeSeconds((long)Eval(args[1]).ToNumber()).UtcDateTime;
        else
            dt = DateTimeOffset.UtcNow.UtcDateTime;

        fmt = fmt.Replace("%%", "\x01");
        fmt = fmt.Replace("%Y", dt.ToString("yyyy", CultureInfo.InvariantCulture));
        fmt = fmt.Replace("%m", dt.ToString("MM", CultureInfo.InvariantCulture));
        fmt = fmt.Replace("%d", dt.ToString("dd", CultureInfo.InvariantCulture));
        fmt = fmt.Replace("%H", dt.ToString("HH", CultureInfo.InvariantCulture));
        fmt = fmt.Replace("%M", dt.ToString("mm", CultureInfo.InvariantCulture));
        fmt = fmt.Replace("%S", dt.ToString("ss", CultureInfo.InvariantCulture));
        fmt = fmt.Replace("%j", dt.DayOfYear.ToString("000", CultureInfo.InvariantCulture));
        fmt = fmt.Replace("%a", dt.ToString("ddd", CultureInfo.InvariantCulture));
        fmt = fmt.Replace("%A", dt.ToString("dddd", CultureInfo.InvariantCulture));
        fmt = fmt.Replace("%b", dt.ToString("MMM", CultureInfo.InvariantCulture));
        fmt = fmt.Replace("%B", dt.ToString("MMMM", CultureInfo.InvariantCulture));
        fmt = fmt.Replace("%p", dt.ToString("tt", CultureInfo.InvariantCulture));
        fmt = fmt.Replace("%I", dt.ToString("hh", CultureInfo.InvariantCulture));
        fmt = fmt.Replace("\x01", "%");
        return AwkValue.Str(fmt);
    }
}
