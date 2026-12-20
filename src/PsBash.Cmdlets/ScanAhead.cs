namespace PsBash.Cmdlets;

/// <summary>
/// Lists the directories a tree walk is about to enter ahead of time, on pool threads. The walk keeps its own order: it
/// asks for each directory when it reaches it. Only the next <see cref="Width"/> directories are ever started at once,
/// so a walk that stops early (<c>rg --files / | head -1</c>) leaves little running.
/// </summary>
/// <typeparam name="T">What listing one directory yields.</typeparam>
internal sealed class DirLookahead<T>(Func<string, T> list)
{
    private const int Width = 32;

    private readonly Dictionary<string, Task<T>> _started = new(StringComparer.Ordinal);

    /// <summary>Start listing the directories the walk enters next, nearest first.</summary>
    internal void Start(IEnumerable<string> upcoming)
    {
        int seen = 0;
        foreach (var dir in upcoming)
        {
            if (++seen > Width) break;
            if (!_started.ContainsKey(dir)) _started[dir] = Task.Run(() => list(dir));
        }
    }

    /// <summary>The listing of <paramref name="dir"/>; a failure throws here, as listing it directly would.</summary>
    internal T Take(string dir) =>
        _started.Remove(dir, out var task) ? task.GetAwaiter().GetResult() : list(dir);
}

/// <summary>Runs a read-only step over a sequence on several threads and hands the results back in the original order.</summary>
internal static class OrderedParallel
{
    private const int BatchSize = 8;

    private static readonly int Degree = Math.Clamp(Environment.ProcessorCount, 1, 8);

    /// <summary>One item and what became of it: exactly one of a value or an error.</summary>
    internal readonly record struct Outcome<TIn, TOut>(TIn Item, TOut? Value, Exception? Error);

    /// <summary>
    /// <paramref name="work"/> over <paramref name="items"/>, in order. The first batch runs on the caller's thread, so a
    /// small search pays for no threads. At most <see cref="Degree"/> batches are read ahead; leaving the loop early
    /// stops the rest.
    /// </summary>
    internal static IEnumerable<Outcome<TIn, TOut>> Select<TIn, TOut>(IEnumerable<TIn> items, Func<TIn, TOut> work)
    {
        using var source = items.GetEnumerator();
        for (int i = 0; i < BatchSize; i++)
        {
            if (!source.MoveNext()) yield break;
            yield return Run(source.Current, work);
        }

        using var stop = new CancellationTokenSource();
        var token = stop.Token;
        var ahead = new Queue<Task<List<Outcome<TIn, TOut>>>>();
        try
        {
            bool more = true;
            while (true)
            {
                while (more && ahead.Count < Degree)
                {
                    var batch = new List<TIn>(BatchSize);
                    while (batch.Count < BatchSize && (more = source.MoveNext())) batch.Add(source.Current);
                    if (batch.Count > 0) ahead.Enqueue(Task.Run(() => RunBatch(batch, work, token)));
                }
                if (ahead.Count == 0) yield break;
                foreach (var outcome in ahead.Dequeue().GetAwaiter().GetResult()) yield return outcome;
            }
        }
        finally { stop.Cancel(); }
    }

    private static List<Outcome<TIn, TOut>> RunBatch<TIn, TOut>(List<TIn> batch, Func<TIn, TOut> work, CancellationToken token)
    {
        var done = new List<Outcome<TIn, TOut>>(batch.Count);
        foreach (var item in batch)
        {
            if (token.IsCancellationRequested) break;   // nobody reads the results any more
            done.Add(Run(item, work));
        }
        return done;
    }

    private static Outcome<TIn, TOut> Run<TIn, TOut>(TIn item, Func<TIn, TOut> work)
    {
        try { return new(item, work(item), null); }
        catch (Exception ex) { return new(item, default, ex); }
    }
}
