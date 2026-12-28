using System.Text;
using System.Text.RegularExpressions;
using static PsBash.Cmdlets.InvokeBashSedCommand;

namespace PsBash.Cmdlets.Tests;

/// <summary>
/// VERBATIM copy of the whole-input sed cycle engine (<c>InvokeBashSedCommand.ProcessLines</c> + its address helpers)
/// as it stood before the streaming rewrite. It is the reference oracle for <see cref="SedEngineEquivalenceTests"/>:
/// the push state machine must produce byte-identical output records for every script and input.
/// </summary>
internal static class LegacySedEngine
{
    /// <summary>
    /// EDITED from the verbatim copy: ranges are GNU's state machine (<see cref="SedRange"/>), shared with the engine under
    /// test. The old copy worked a range out from the raw input lines, which GNU does not
    /// (<c>s/a/X/;/a/,/b/d</c> never starts its range); the ranges themselves are checked against real sed in
    /// <c>SedRangeDifferentialTests</c>.
    /// </summary>
    private static bool TestAddress(
        SedCommand cmd, string patternSpace, int lineNum, string[] allLines, Dictionary<SedCommand, SedRange> ranges)
    {
        if (cmd.Address is not { } address) return true;
        bool Plain(SedAddress a, SedCommand _) => a.Kind switch
        {
            SedAddressKind.Regex => a.Rx!.IsMatch(patternSpace),
            SedAddressKind.Last => lineNum == allLines.Length,
            SedAddressKind.Step => a.Step <= 0 ? lineNum == a.Number
                : lineNum >= a.Number && (lineNum - a.Number) % a.Step == 0,
            _ => lineNum == a.Number,
        };
        if (address.End is null) return Plain(address, cmd);
        if (!ranges.TryGetValue(cmd, out var range)) ranges[cmd] = range = new SedRange(address);
        return range.Selects(lineNum, cmd, Plain);
    }

    /// <summary>A ranged <c>c</c> prints its text only on the line that ends the range.</summary>
    private static bool RangeContinuesPast(
        SedCommand cmd, int lineNum, string[] allLines, Dictionary<SedCommand, SedRange> ranges) =>
        cmd.Address is { End: { } end } && ranges[cmd].IsOpen
        && !(end.Kind == SedAddressKind.Last && lineNum == allLines.Length);

    /// <summary>
    /// Reproduces the psm1 <c>$processLines</c> closure: the sed cycle engine.
    /// </summary>
    public static List<string> ProcessLines(
        string[] inputLines, List<SedCommand> commands)
    {
        var outputLines = new List<string>();
        var ranges = new Dictionary<SedCommand, SedRange>();
        int totalLines = inputLines.Length;
        int li = 0;

        while (li < totalLines)
        {
            string patternSpace = inputLines[li];
            int lineNum = li + 1;
            bool quit = false;

            bool restartCycle = true;
            // EDITED from the verbatim copy (oracle: `printf 'a\nb\n' | sed '1{N;a X' -e '};P;D'` is a b X): a D restart
            // writes the aborted pass's inserts and printed lines and keeps its appends for the cycle's end; the old engine
            // discarded all three (`sed 'N;P;D'` lost every P).
            var appendTexts = new List<string>();
            while (restartCycle)
            {
                restartCycle = false;
                // EDITED: output appears when the command runs (`sed 'p;i\X'` is 1 X 1), as GNU writes it; the old copy
                // wrote a cycle's inserts before its printed lines.
                bool deleted = false;

                foreach (var cmd in commands)
                {
                    if (deleted)
                    {
                        break;
                    }
                    // EDITED to match GNU: nothing runs after q, Q or an N without a next line (`echo a | sed 'N;Q'` is a).
                    if (quit)
                    {
                        break;
                    }

                    // Edited to match GNU (and SedEngine): a regex address sees the whole pattern space.
                    bool matched = TestAddress(cmd, patternSpace, lineNum, inputLines, ranges);
                    if (cmd.Negate) { matched = !matched; }
                    if (!matched)
                    {
                        continue;
                    }

                    switch (cmd.Type)
                    {
                        case 's':
                        {
                            // Walk every match and decide per-occurrence whether to
                            // substitute, so the four GNU forms all fall out of one
                            // path: first-only (count == 1), g (count >= 1), Nth
                            // (count == N), and Ng (count >= N).
                            int target = cmd.Nth > 0 ? cmd.Nth : 1;
                            int count = 0;
                            bool subbed = false;
                            patternSpace = cmd.Regex!.Replace(patternSpace, m =>
                            {
                                count++;
                                bool hit = cmd.Global ? count >= target : count == target;
                                if (hit) { subbed = true; }
                                return hit ? m.Result(cmd.Replacement!) : m.Value;
                            });
                            // s///p: print the pattern space only if a sub happened.
                            if (cmd.PrintOnSub && subbed) { outputLines.Add(patternSpace); }
                            break;
                        }
                        case 'd':
                            deleted = true;
                            break;
                        case 'D':
                        {
                            int nlIdx = patternSpace.IndexOf('\n');
                            if (nlIdx >= 0)
                            {
                                patternSpace = patternSpace.Substring(nlIdx + 1);
                            }
                            else
                            {
                                deleted = true;
                                patternSpace = string.Empty;
                            }
                            // EDITED to match GNU: the cycle starts again on an empty pattern space too.
                            if (!deleted)
                            {
                                restartCycle = true;
                            }
                            break;
                        }
                        case 'p':
                            outputLines.Add(patternSpace);
                            break;
                        case 'P':
                        {
                            int nlIdx = patternSpace.IndexOf('\n');
                            outputLines.Add(nlIdx >= 0
                                ? patternSpace.Substring(0, nlIdx)
                                : patternSpace);
                            break;
                        }
                        case 'N':
                            li++;
                            if (li < totalLines)
                            {
                                // EDITED to match GNU: reading a line writes the queued text (`sed -e '1a X' -e N`).
                                outputLines.AddRange(appendTexts);
                                appendTexts.Clear();
                                patternSpace += "\n" + inputLines[li];
                                lineNum = li + 1;   // EDITED to match GNU (and SedEngine): the line number follows N
                            }
                            else
                            {
                                // No next line: GNU sed ends the run here without
                                // executing later commands. Auto-print still
                                // applies (so `N;s…` emits the final line), but
                                // -n suppresses it (so `-n 'N;p'` emits nothing
                                // more). Later commands are skipped via `quit`.
                                quit = true;
                            }
                            break;
                        case 'q':
                            quit = true;
                            break;
                        case 'Q':
                            // Quit immediately WITHOUT auto-printing this line.
                            quit = true;
                            deleted = true;
                            break;
                        case '=':
                            // Print the current line number (before the line text).
                            outputLines.Add(lineNum.ToString());
                            break;
                        case 'a':
                            appendTexts.Add(cmd.Text!);
                            break;
                        case 'i':
                            outputLines.Add(cmd.Text!);
                            break;
                        case 'c':
                            deleted = true;
                            // A range `c` prints its text ONCE for the whole range,
                            // at the range's final line (GNU); a per-line `c` prints
                            // it on every matching line. TestAddress matched this
                            // line, so emit unless a LATER line is still in range.
                            if (!RangeContinuesPast(cmd, lineNum, inputLines, ranges))
                            {
                                outputLines.Add(cmd.Text!);
                            }
                            break;
                        case 'y':
                        {
                            var sb = new StringBuilder(patternSpace.Length);
                            foreach (char ch in patternSpace)
                            {
                                int idx = cmd.Source!.IndexOf(ch);
                                sb.Append(idx >= 0 ? cmd.Dest![idx] : ch);
                            }
                            patternSpace = sb.ToString();
                            break;
                        }
                    }

                    if (restartCycle)
                    {
                        break;
                    }
                }

                if (restartCycle)
                {
                    continue;
                }

                if (!deleted)
                {
                    // Suppression: -n was modeled by the psm1 oracle's
                    // $suppressDefault. ProcessLines receives that decision
                    // through the caller; emulate by checking the sentinel
                    // below. (See EndProcessing — suppressDefault is folded in
                    // via the SuppressDefault field on the first call.)
                    if (!SuppressDefault)
                    {
                        if (patternSpace.Contains('\n'))
                        {
                            foreach (var psLine in patternSpace.Split('\n'))
                            {
                                outputLines.Add(psLine);
                            }
                        }
                        else
                        {
                            outputLines.Add(patternSpace);
                        }
                    }
                }
                foreach (var appText in appendTexts)
                {
                    outputLines.Add(appText);
                }
            }

            li++;

            if (quit)
            {
                break;
            }
        }

        return outputLines;
    }

    /// <summary>
    /// The <c>-n</c> suppress-default-output flag. <see cref="ProcessLines"/> is
    /// static (it is a pure transform); this instance-set, statically-read field
    /// threads the flag in without changing the method signature. It is set once
    /// per cmdlet invocation in <see cref="EndProcessing"/> before any
    /// <see cref="ProcessLines"/> call. Cmdlet instances do not run concurrently
    /// in a single runspace, so a static carrier is safe here.
    /// </summary>
    [ThreadStatic]
    internal static bool SuppressDefault;


}

