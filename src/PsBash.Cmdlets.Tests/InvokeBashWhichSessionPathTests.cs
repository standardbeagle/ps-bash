using System.Collections;
using System.Collections.ObjectModel;
using System.Management.Automation;
using System.Management.Automation.Provider;
using System.Management.Automation.Runspaces;
using Xunit;

namespace PsBash.Cmdlets.Tests;

/// <summary>
/// <c>which</c> searches the shell's <c>$PATH</c>, not the process's. Oracle (bash): after
/// <c>PATH="$VIRTUAL_ENV/bin:$PATH"</c> (what a venv's <c>activate</c> does), <c>which python</c> names the venv's
/// python; <c>env PATH=dir which x</c> finds <c>dir/x</c>. REGRESSION: <c>which</c> resolved through Get-Command,
/// which searches the PROCESS environment, so in a host whose session environment is its own (an embedding host's
/// <c>Env:</c> provider, an <c>env</c>-modified command, a background job) it named the program the host started with.
/// Neither test writes the process environment.
/// </summary>
public sealed class InvokeBashWhichSessionPathTests : IDisposable
{
    private const string Probe = "psbwhichsessionprobe";
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "psb-which-" + Guid.NewGuid().ToString("N"));

    public InvokeBashWhichSessionPathTests()
    {
        Directory.CreateDirectory(_dir);
        var file = Path.Combine(_dir, Probe);
        File.WriteAllText(file, "#!/bin/sh\n");
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(file, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private string Expected => PsBash.Core.BashPath.ToShell(Path.Combine(_dir, Probe));

    [Fact]
    public void Which_UnderEnvPath_FindsTheProgramInThatPath()
    {
        using var pwsh = PwshTestFixture.CreateForeground();
        var lines = pwsh.AddScript($"Invoke-BashEnv 'PATH={_dir}' which {Probe} | ForEach-Object {{ $_.BashText }}")
            .Invoke().Select(o => o?.ToString() ?? "").ToArray();
        Assert.Equal([Expected], lines);
    }

    [Fact]
    public void Which_WithASessionEnvDrive_SearchesTheSessionPath()
    {
        // The embedding shape: the host replaces the Environment provider with its own session store, whose PATH the
        // process has never seen (the process PATH here does not contain _dir).
        SessionEnvTestProvider.Values = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["PATH"] = _dir + Path.PathSeparator + (Environment.GetEnvironmentVariable("PATH") ?? ""),
        };
        using var pwsh = PwshTestFixture.Create(iss =>
        {
            for (int i = iss.Providers.Count - 1; i >= 0; i--)
                if (iss.Providers[i].Name == "Environment") iss.Providers.RemoveItem(i);
            iss.Providers.Add(new SessionStateProviderEntry(SessionEnvTestProvider.ProviderName, typeof(SessionEnvTestProvider), null));
        });
        Assert.DoesNotContain(_dir, Environment.GetEnvironmentVariable("PATH") ?? "", StringComparison.Ordinal);

        var found = pwsh.AddScript($"Invoke-BashWhich {Probe} | ForEach-Object {{ $_.BashText }}")
            .Invoke().Select(o => o?.ToString() ?? "").ToArray();
        Assert.Equal([Expected], found);

        // A miss is still a miss (status 1), and a ps-bash command is still named by its bash name.
        pwsh.Commands.Clear();
        var ls = pwsh.AddScript("Invoke-BashWhich ls | ForEach-Object { $_.BashText }")
            .Invoke().Select(o => o?.ToString() ?? "").ToArray();
        Assert.Equal(["ls"], ls);
    }

    /// <summary>A minimal <c>Env:</c> drive over a dictionary, standing in for an embedding host's session store.</summary>
    [CmdletProvider(ProviderName, ProviderCapabilities.None)]
    public sealed class SessionEnvTestProvider : ContainerCmdletProvider, IContentCmdletProvider
    {
        // The name PowerShell's own provider had, as an embedding host registers its replacement (PsBash.Cmdlets'
        // JobEnvironmentProvider then adds no second Env: drive).
        public const string ProviderName = "Environment";
        public static Dictionary<string, string> Values { get; set; } = new();

        protected override Collection<PSDriveInfo> InitializeDefaultDrives()
            => [new PSDriveInfo("Env", ProviderInfo, "", "test session environment", null)];

        private static string Name(string path) => path.TrimStart('\\', '/');
        protected override bool IsValidPath(string path) => true;
        protected override bool ItemExists(string path) => Name(path).Length == 0 || Values.ContainsKey(Name(path));
        protected override void GetItem(string path)
        {
            var name = Name(path);
            if (name.Length == 0) { WriteItemObject(PSDriveInfo, path, true); return; }
            if (Values.TryGetValue(name, out var v)) WriteItemObject(new DictionaryEntry(name, v), name, false);
        }
        protected override void GetChildItems(string path, bool recurse)
        {
            foreach (var (k, v) in Values) WriteItemObject(new DictionaryEntry(k, v), k, false);
        }
        protected override void GetChildNames(string path, ReturnContainers returnContainers)
        {
            foreach (var k in Values.Keys) WriteItemObject(k, k, false);
        }
        protected override bool HasChildItems(string path) => Name(path).Length == 0;
        protected override void SetItem(string path, object value) => Values[Name(path)] = value?.ToString() ?? "";
        protected override void RemoveItem(string path, bool recurse) => Values.Remove(Name(path));

        public IContentReader GetContentReader(string path) => new Reader(Name(path));
        public object? GetContentReaderDynamicParameters(string path) => null;
        public IContentWriter GetContentWriter(string path) => new Writer(Name(path));
        public object? GetContentWriterDynamicParameters(string path) => null;
        public void ClearContent(string path) => Values.Remove(Name(path));
        public object? ClearContentDynamicParameters(string path) => null;

        private sealed class Reader(string name) : IContentReader
        {
            private bool _done;
            public IList Read(long readCount)
            {
                if (_done || !Values.TryGetValue(name, out var v)) return Array.Empty<object>();
                _done = true;
                return new object[] { v };
            }
            public void Seek(long offset, SeekOrigin origin) { }
            public void Close() { }
            public void Dispose() { }
        }

        private sealed class Writer(string name) : IContentWriter
        {
            public IList Write(IList content)
            {
                Values[name] = string.Concat(content.Cast<object?>().Select(o => o?.ToString()));
                return content;
            }
            public void Seek(long offset, SeekOrigin origin) { }
            public void Close() { }
            public void Dispose() { }
        }
    }
}
