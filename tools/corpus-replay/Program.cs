using PsBash.CorpusReplay;

// read    <set> <out>          layer 1: transpile, parse the PowerShell, compare with bash -n
// compact <set> <out>          layer 2: compact output on the recorded output
// pick    <set> <out> <repo>   layer 3: choose and rewrite the commands that may run (live.py runs them)
// show    <set> <id>...        print recorded commands (for the person who looks into a fault)
// one                          judge the bash text on stdin as layer 1 does, and print its PowerShell
if (args is ["one"])
{
    Console.WriteLine(ReadLayer.Explain(Console.In.ReadToEnd()));
    return 0;
}
if (args.Length < 3)
{
    Console.Error.WriteLine("usage: corpus-replay read|compact|pick|show|one <extracted set> <output folder> [repository copy]");
    return 2;
}
var events = Path.Combine(args[1], "events.jsonl.gz");
if (args[0] != "show") Directory.CreateDirectory(args[2]);
switch (args[0])
{
    case "read": ReadLayer.Run(events, args[2]); return 0;
    case "compact": CompactLayer.Run(events, args[2]); return 0;
    case "pick" when args.Length > 3: PickLayer.Run(events, args[2], args[3]); return 0;
    case "show":
        var ids = args[2..].ToHashSet();
        foreach (var e in Event.Read(events).Where(e => e.Kind == "call" && ids.Contains(e.Id)))
            Console.WriteLine($"## {e.Id} {e.Model}\n{e.Text}\n");
        return 0;
    default: Console.Error.WriteLine($"unknown layer '{args[0]}'"); return 2;
}
