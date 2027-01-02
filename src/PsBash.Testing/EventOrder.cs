using System.Text.RegularExpressions;

namespace PsBash.Testing;

/// <summary>
/// A bash script whose jobs and foreground take their order from events, not from sleeps. In the text, <c>mark X;</c>
/// makes the event X happen and <c>await X;</c> holds its shell or job until X has happened. An event is a file in a
/// temporary directory of the script's own.
/// <para>
/// To prove that output is live, mark a line after it is printed, print the next line of the other side only after that
/// mark, and hold the first side back from its next line until then. Output collected until <c>wait</c> then comes out
/// in another order. With sleeps (<c>sleep 3</c> against <c>sleep 2.5</c>), a job that started 0.5 s late changed the
/// order that was really produced.
/// </para>
/// <para>
/// Each <c>await</c> is written out as a loop. A function of the script would move the job into a host process of its
/// own (<c>PsEmitter.JobNeedsOwnProcess</c>), which is another path than the one tested. The loop gives up after 300
/// polls, so an event that never happens gives a wrong order and not a script that hangs.
/// </para>
/// </summary>
public static partial class EventOrder
{
    /// <summary>The plain bash for <paramref name="script"/>. The script can keep files of its own in <c>$d</c>.</summary>
    public static string Script(string script)
    {
        script = Await().Replace(script,
            "polls=0; while [ ! -e \"$$d/${event}\" ] && [ $$polls -lt 300 ]; do sleep 0.1; polls=$$((polls+1)); done;");
        script = Mark().Replace(script, "touch \"$$d/${event}\";");
        return "d=\"$(mktemp -d)\"; " + script;
    }

    [GeneratedRegex(@"\bawait (?<event>[\w$]+);")]
    private static partial Regex Await();

    [GeneratedRegex(@"\bmark (?<event>[\w$]+);")]
    private static partial Regex Mark();
}
