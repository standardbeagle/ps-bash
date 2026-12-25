using System.Collections;
using System.Runtime.CompilerServices;

namespace PsBash.Core;

/// <summary>
/// The scalar variables of one in-process background job: its own copy of the shell's variables and their export
/// attribute, taken at the job's <c>&amp;</c>.
/// <para>
/// <b>Invariant</b> (bash forks a job): a job sees the values its parent had at the <c>&amp;</c>; nothing the parent
/// writes afterwards reaches it, and nothing it writes reaches the parent or another job. The foreground keeps its
/// scalars in the process environment (<c>docs/specs/environment-model.md</c>). An in-process job runs in the same
/// process, so its scalars live here instead, and every reader and writer of a scalar resolves the store through
/// <see cref="Current"/>:
/// <c>$env:NAME</c> in the job's runspace (its <c>Env</c> drive is <c>PsBash.Cmdlets.JobEnvironmentProvider</c>),
/// <c>BashVariableStore</c> for the cmdlets, and <see cref="ShellExports"/> for the export attribute and a child's
/// environment. See <c>docs/specs/background-jobs.md</c> section 3.
/// </para>
/// <para>
/// Keyed by the job's runspace (<see cref="Attach"/>), never by variable name. This assembly does not reference
/// PowerShell, so the cmdlets install <see cref="CurrentOwner"/> (the thread's default runspace).
/// </para>
/// <para>
/// A host that runs several sessions in one process can attach a store of its own to each (<see cref="ForHost"/>,
/// <see cref="IShellVariables"/>). Such an overlay copies nothing: every read and write goes to the host's store. It is a
/// SESSION's store, not a job's: code that treats a job specially asks <see cref="CurrentJob"/>.
/// </para>
/// </summary>
public sealed class ScalarOverlay
{
    private static readonly ConditionalWeakTable<object, ScalarOverlay> ByOwner = new();
    private static int s_attached;

    /// <summary>The owner of the code running on this thread (the cmdlets set it to <c>Runspace.DefaultRunspace</c>).</summary>
    public static Func<object?>? CurrentOwner { get; set; }

    /// <summary>
    /// The store of the job running on this thread; null in the foreground, where the process environment is the store.
    /// While no job holds one this is a single read.
    /// </summary>
    public static ScalarOverlay? Current
    {
        get
        {
            if (Volatile.Read(ref s_attached) == 0) return null;
            return CurrentOwner?.Invoke() is { } owner && ByOwner.TryGetValue(owner, out var overlay) ? overlay : null;
        }
    }

    /// <summary><see cref="Current"/> when it is a job's, a command's or a nested shell's own; null in the foreground, also
    /// where the host gave the session its store.</summary>
    public static ScalarOverlay? CurrentJob => Current is { IsHost: false } job ? job : null;

    /// <summary>
    /// A variable that code outside the shell's own expansions looks up (<c>PATH</c>, <c>TEMP</c>): the calling code's in a
    /// session with a host's store and in what it starts, else the process environment's.
    /// </summary>
    internal static string? SessionValue(string name)
        => Current is { InHostSession: true } store ? store.Get(name) : Environment.GetEnvironmentVariable(name);

    internal readonly object Gate = new();
    private readonly Dictionary<string, string> _values;
    private readonly IShellVariables? _host;

    /// <summary>Whether this is a host's store for a session (<see cref="ForHost"/>).</summary>
    internal bool IsHost => _host is not null;

    /// <summary>Whether this is a host's store, or the store of a job, command or nested shell started in such a session.</summary>
    internal bool InHostSession { get; private init; }
    internal ShellExports.Table Exports { get; }

    /// <summary>The session's secrets as this store's code sees them (<see cref="ShellSecrets"/>): a job's copy taken at
    /// its <c>&amp;</c>, a command's own environment's passed-on ones; null for none.</summary>
    public ShellSecrets? Secrets { get; private init; }

    private ScalarOverlay(Dictionary<string, string> values, ShellExports.Table exports, IShellVariables? host = null)
    {
        _values = values;
        Exports = exports;
        _host = host;
    }

    /// <summary>The store of a session whose host keeps its variables: <paramref name="variables"/>, read and written in place.</summary>
    public static ScalarOverlay ForHost(IShellVariables variables)
    {
        ArgumentNullException.ThrowIfNull(variables);
        return new ScalarOverlay([], new ShellExports.Table(), variables) { InHostSession = true };
    }

    /// <summary>
    /// The store a job launched now starts with: a copy of the launching code's view (the process environment in the
    /// foreground, the launching job's own store in a job) and of its export attribute.
    /// </summary>
    public static ScalarOverlay Capture()
    {
        var from = Current;
        Dictionary<string, string> values;
        if (from is null)
        {
            values = new Dictionary<string, string>(ShellExports.NameComparer);
            foreach (DictionaryEntry e in Environment.GetEnvironmentVariables())
                if (e.Key is string name) values[name] = e.Value as string ?? "";
        }
        else
        {
            values = new Dictionary<string, string>(ShellExports.NameComparer);
            foreach (var (name, value) in from.Entries()) values[name] = value;
        }
        return new ScalarOverlay(values, ShellExports.CopyTable(from)) { InHostSession = from is { InHostSession: true }, Secrets = ShellSecrets.Current?.Copy(passedOnOnly: false) };
    }

    /// <summary>
    /// The environment of ONE command a wrapper runs with a modified environment (<c>env [-i] [-u NAME] [NAME=VALUE]
    /// COMMAND</c>): the calling code's EXPORTED variables (none with <paramref name="ignoreEnvironment"/>), minus
    /// <paramref name="unset"/>, plus <paramref name="assignments"/>, every one of them exported. The command is a
    /// program in bash, so it sees only what env hands it; nothing it writes reaches the shell.
    /// <para>
    /// <b>Invariant</b> (environment-model.md section 11): building a child's environment never writes the process
    /// environment. <c>env -i</c> used to clear the PROCESS environment around its command, so every other runspace
    /// of the host process (a concurrent test, a job, the host's own TEMP lookups) saw TEMP and PATH unset meanwhile.
    /// The store is attached to the wrapper's runspace for the command (<see cref="AttachScoped"/>).
    /// </para>
    /// </summary>
    public static ScalarOverlay ForCommand(bool ignoreEnvironment, IEnumerable<string> unset,
        IEnumerable<KeyValuePair<string, string>> assignments)
    {
        ArgumentNullException.ThrowIfNull(unset);
        ArgumentNullException.ThrowIfNull(assignments);
        var values = new Dictionary<string, string>(ShellExports.NameComparer);
        if (!ignoreEnvironment)
            foreach (var (name, value) in ShellExports.EnumerateStore()) values[name] = value;
        // The secrets the command gets are the ones a child would; `env -i` gives it none (ShellSecrets).
        var secrets = ignoreEnvironment ? null : ShellSecrets.Current?.Copy(passedOnOnly: true);
        // Bash names (`env -u path`, `env path=x cmd`): the store's keys are store names (BashNameCase, section 12).
        foreach (var name in unset) { values.Remove(BashNameCase.ToStore(name)); secrets?.Remove(name); }
        foreach (var (name, value) in assignments) { values[BashNameCase.ToStore(name)] = value; secrets?.Remove(name); }
        var exports = new ShellExports.Table { Exported = new HashSet<string>(values.Keys, ShellExports.NameComparer) };
        return new ScalarOverlay(values, exports) { InHostSession = Current is { InHostSession: true }, Secrets = secrets };
    }

    /// <summary>
    /// The store of a nested shell (<c>bash -c</c>, a <c>#!</c> script) run inside the host: a new program in bash, so it
    /// starts with the calling code's EXPORTED variables only (every one exported), then <paramref name="set"/> (exported
    /// or not, as each says; a null value unsets). Like <see cref="ForCommand"/>, it never writes the process environment;
    /// the secrets it gets are the ones a child would.
    /// </summary>
    public static ScalarOverlay ForShell(IEnumerable<(string Name, string? Value, bool Exported)> set)
    {
        ArgumentNullException.ThrowIfNull(set);
        var values = new Dictionary<string, string>(ShellExports.NameComparer);
        foreach (var (name, value) in ShellExports.EnumerateStore()) values[name] = value;
        var exported = new HashSet<string>(values.Keys, ShellExports.NameComparer);
        var secrets = ShellSecrets.Current?.Copy(passedOnOnly: true);
        foreach (var (bashName, value, export) in set)
        {
            string name = BashNameCase.ToStore(bashName);
            if (value is null) { values.Remove(name); exported.Remove(name); continue; }
            values[name] = value;
            if (export) exported.Add(name); else exported.Remove(name);
        }
        return new ScalarOverlay(values, new ShellExports.Table { Exported = exported }) { InHostSession = Current is { InHostSession: true }, Secrets = secrets };
    }

    /// <summary>The job running in <paramref name="owner"/> (its runspace) uses this store from now on.</summary>
    public void Attach(object owner)
    {
        ArgumentNullException.ThrowIfNull(owner);
        bool had = ByOwner.TryGetValue(owner, out _);
        ByOwner.AddOrUpdate(owner, this);
        if (!had) Interlocked.Increment(ref s_attached);
    }

    /// <summary>
    /// The code running in <paramref name="owner"/> uses this store until the result is disposed, when the store it
    /// had before (a job's, or none: the process environment) is back. For a command whose environment is its own
    /// (<see cref="ForCommand"/>), which may itself run inside a job.
    /// </summary>
    public IDisposable AttachScoped(object owner)
    {
        ArgumentNullException.ThrowIfNull(owner);
        ByOwner.TryGetValue(owner, out var previous);
        ByOwner.AddOrUpdate(owner, this);
        if (previous is null) Interlocked.Increment(ref s_attached);
        return new Restore(owner, previous);
    }

    private sealed class Restore(object owner, ScalarOverlay? previous) : IDisposable
    {
        private int _done;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _done, 1) != 0) return;
            if (previous is not null) ByOwner.AddOrUpdate(owner, previous);
            else Detach(owner);
        }
    }

    /// <summary>The store attached to <paramref name="owner"/>, or null (test seam).</summary>
    internal static ScalarOverlay? Of(object owner) => ByOwner.TryGetValue(owner, out var overlay) ? overlay : null;

    /// <summary>The job in <paramref name="owner"/> ended: its runspace goes back to the process environment.</summary>
    public static void Detach(object owner)
    {
        ArgumentNullException.ThrowIfNull(owner);
        if (ByOwner.Remove(owner)) Interlocked.Decrement(ref s_attached);
    }

    /// <summary>The value of <paramref name="name"/>; null when unset.</summary>
    public string? Get(string name)
    {
        if (_host is not null) return string.IsNullOrEmpty(name) ? null : _host.Get(name);
        lock (Gate) return _values.TryGetValue(name, out var v) ? v : null;
    }

    /// <summary>Assign <paramref name="name"/>; null unsets it. An empty value is a set variable, as in the environment.</summary>
    public void Set(string name, string? value)
    {
        if (string.IsNullOrEmpty(name)) return;
        if (_host is not null) { _host.Set(name, value); return; }
        lock (Gate)
        {
            if (value is null) _values.Remove(name);
            else _values[name] = value;
        }
    }

    /// <summary>Every set variable, copied under the lock (the caller may write while it walks the result).</summary>
    public List<KeyValuePair<string, string>> Entries()
    {
        if (_host is not null) return [.. _host.Entries()];
        lock (Gate) return new List<KeyValuePair<string, string>>(_values);
    }

    /// <summary>Test seam: the number of runspaces holding a store.</summary>
    internal static int AttachedCount => Volatile.Read(ref s_attached);
}
