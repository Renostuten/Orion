using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Win32.SafeHandles;
using Orion.Application;

namespace Orion.Infrastructure;

public interface ICodexProcess : IAsyncDisposable
{
    Task Write(object message, CancellationToken ct);
    Task<JsonElement?> Read(CancellationToken ct);
}

public interface ICodexProcessFactory
{
    Task<ICodexProcess> Open(Guid run, DevelopmentSpec spec, CancellationToken ct);
    void Cleanup(Guid run) { }
}

internal sealed class CodexSetupFailure(string message, bool authentication = false) : Exception(message)
{
    public bool Authentication { get; } = authentication;
}

public sealed class CodexCli(IConfiguration config) : ICodexDevelopmentConfiguration, ICodexProcessFactory
{
    // Dynamic-tool and environment routing are experimental. Revalidate before admitting a different CLI release.
    public const string Version = "0.172.0";
    internal const string LocalProvider = "orion_ollama";
    private const string VersionOutput = "codex-cli " + Version;
    private const string ApiKeyVariable = "ORION_CODEX_API_KEY";
    private const int MaxAuthBytes = 65536;
    private static readonly string[] DisabledFeatures =
    [
        "apps", "plugins", "hooks", "shell_tool", "unified_exec", "view_image", "goals", "multi_agent", "multi_agent_v2",
        "shell_snapshot", "standalone_web_search", "browser_use", "computer_use", "code_mode", "remote_plugin",
        "network_proxy", "skill_mcp_dependency_install", "unbounded_connection_retries", "system_proxy_fallback",
        "api_key_model_discovery", "api_key_cyber_access_programs"
    ];

    private IConfigurationSection Settings => config.GetSection("Developer:Codex");
    private string? Executable => Settings["Executable"] ??
        (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator)
        .Where(Path.IsPathFullyQualified).Select(path => Path.Combine(path, "codex.exe")).FirstOrDefault(File.Exists);
    private string State => Settings["StateDirectory"] ??
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ORION", "Codex");
    private string AuthHome => Path.Combine(State, "login");
    private string? HostedModel => Settings["HostedModel"] is { } name &&
        Regex.IsMatch(name, "\\A[a-zA-Z0-9][a-zA-Z0-9._:-]{0,127}\\z", RegexOptions.CultureInvariant) ? name : null;
    private string? Authentication => Settings["Authentication"] is { } method && method is ("chatgpt" or "api-key") ? method : null;
    private int? LocalContext => Settings.GetValue<int?>("LocalContextWindow");
    private static string? ApiKey => Environment.GetEnvironmentVariable(ApiKeyVariable);
    private bool LocalEnabled => Settings.GetValue<bool>("LocalEnabled");
    private bool HostedEnabled => Settings.GetValue<bool>("HostedEnabled");
    private Uri? LocalEndpoint => Uri.TryCreate(config["Ollama:BaseUrl"] ?? "http://127.0.0.1:11434/", UriKind.Absolute, out var uri) &&
        uri.IsLoopback && uri.Scheme is "http" or "https" && uri.AbsolutePath == "/" && uri.UserInfo.Length == 0 &&
        uri.Query.Length == 0 && uri.Fragment.Length == 0 ? uri : null;

    public async Task<CodexAvailability> Inspect(CancellationToken ct)
    {
        string? local = LocalEnabled ? LocalEndpoint is null || LocalContext is < 4096 or > 262144
            ? "Configure a loopback Ollama origin and a valid Codex context window." : null : "Codex Local is disabled.";
        string? hosted = HostedEnabled ? HostedModel is null || Authentication is null
            ? "Configure one hosted model and an authentication method." : null : "Codex Hosted is disabled.";
        string? observedVersion = null;
        if (local is null || hosted is null)
        {
            var blocker = !OperatingSystem.IsWindows() ? "The Codex process containment was validated on Windows only." :
                !Path.IsPathFullyQualified(State) || Settings["Executable"] is { } exe && !Path.IsPathFullyQualified(exe)
                    ? "Use absolute paths for the Codex executable override and state directory." : null;
            if (blocker is null)
            {
                var text = await Probe(["--version"], ct);
                if (text?.StartsWith("codex-cli ", StringComparison.Ordinal) == true)
                    observedVersion = text[10..];
                if (text != VersionOutput)
                    blocker = $"Install or configure the validated Codex CLI version {Version}.";
            }
            local ??= blocker;
            hosted ??= blocker;
        }
        if (hosted is null)
            hosted = await AuthBlocker(ct);
        return new(observedVersion, local, hosted, HostedModel, Authentication, LocalContext, LocalEndpoint?.AbsoluteUri);
    }

    public async Task<ICodexProcess> Open(Guid run, DevelopmentSpec spec, CancellationToken ct)
    {
        var hosted = spec.Harness == DevelopmentHarness.CodexHosted;
        if (spec.Harness is not (DevelopmentHarness.CodexLocal or DevelopmentHarness.CodexHosted) ||
            spec.Codex is not { Version: Version, Protocol: "orion-codex-app-server/1" } options ||
            hosted && (!options.HostedUsageConfirmed || !HostedEnabled || spec.Model.Name != HostedModel ||
                options.Authentication != Authentication || spec.InferenceProvider != "OpenAI") ||
            !hosted && (!LocalEnabled || LocalEndpoint is null || options.ContextWindow != LocalContext ||
                options.OllamaOrigin != LocalEndpoint.AbsoluteUri || options.Authentication != "none" ||
                spec.InferenceProvider != "Ollama"))
            throw new CodexSetupFailure("The queued Codex configuration no longer matches the approved settings.");
        var ready = await Inspect(ct);
        if ((hosted ? ready.HostedBlocker : ready.LocalBlocker) is not null || ready.Version != Version)
            throw new CodexSetupFailure((hosted ? ready.HostedBlocker : ready.LocalBlocker) ?? "The pinned Codex CLI is unavailable.",
                authentication: hosted && ready.Version == Version && await AuthBlocker(ct) is not null);

        var state = Directory.CreateDirectory(State).FullName;
        EnsureOrdinaryDirectory(state);
        var runs = Directory.CreateDirectory(Path.Combine(state, "runs")).FullName;
        EnsureOrdinaryDirectory(runs);
        var home = Path.Combine(runs, run.ToString("N"));
        if (Directory.Exists(home))
            throw new CodexSetupFailure("The Codex run directory already exists. Start a new attempt.");

        FileStream? hostedLease = null;
        try
        {
            if (hosted)
            {
                try { hostedLease = new FileStream(Path.Combine(state, "hosted.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
                catch (IOException) { throw new CodexSetupFailure("Another hosted Codex run is using this configuration."); }
            }
            Directory.CreateDirectory(home);
            var work = Directory.CreateDirectory(Path.Combine(home, "empty")).FullName;
            // A missing configuration file also disables local execution through CODEX_EXEC_SERVER_URL.
            await File.WriteAllTextAsync(Path.Combine(home, "environments.toml"), "default = \"none\"\ninclude_local = false\n", ct);
            var args = new List<string> { "--no-daemon", "app-server", "--listen", "stdio://", "--strict-config" };
            foreach (var feature in DisabledFeatures)
                args.AddRange(["--disable", feature]);
            args.AddRange(["-c", "web_search=\"disabled\"", "-c", "mcp_servers={}", "-c", "analytics.enabled=false",
                "-c", "feedback.enabled=false", "-c", "shell_environment_policy.inherit=\"none\"", "-c", "allow_login_shell=false",
                "-c", "cli_auth_credentials_store=\"file\""]);
            var start = MakeStart(Executable ?? throw new CodexSetupFailure("The pinned Codex CLI is unavailable."), work, args, home);
            AuthSnapshot? authentication = null;
            if (hosted)
            {
                start.ArgumentList.Add("-c");
                start.ArgumentList.Add("model_provider=\"openai\"");
                start.ArgumentList.Add("-c");
                start.ArgumentList.Add(options.Authentication == "chatgpt" ? "forced_login_method=\"chatgpt\"" : "forced_login_method=\"api\"");
                if (options.Authentication == "chatgpt")
                    authentication = CopyAuth(home);
                else
                    await StoreApiKey(start.FileName, home, work, ct);
            }
            else
            {
                start.ArgumentList.Add("-c");
                start.ArgumentList.Add($"model_providers.{LocalProvider}.name=\"ORION Ollama\"");
                start.ArgumentList.Add("-c");
                start.ArgumentList.Add($"model_providers.{LocalProvider}.base_url={TomlString(new Uri(LocalEndpoint!, "v1").AbsoluteUri)}");
                start.ArgumentList.Add("-c");
                start.ArgumentList.Add($"model_providers.{LocalProvider}.wire_api=\"responses\"");
                start.ArgumentList.Add("-c");
                start.ArgumentList.Add($"model_providers.{LocalProvider}.requires_openai_auth=false");
                start.ArgumentList.Add("-c");
                start.ArgumentList.Add($"model_providers.{LocalProvider}.request_max_retries=0");
                start.ArgumentList.Add("-c");
                start.ArgumentList.Add($"model_providers.{LocalProvider}.stream_max_retries=0");
                start.ArgumentList.Add("-c");
                start.ArgumentList.Add($"model_provider=\"{LocalProvider}\"");
                if (options.ContextWindow is { } window)
                {
                    start.ArgumentList.Add("-c");
                    start.ArgumentList.Add(FormattableString.Invariant($"model_context_window={window}"));
                }
            }
            ct.ThrowIfCancellationRequested();
            return new CodexProcess(start, home, hostedLease, authentication);
        }
        catch
        {
            hostedLease?.Dispose();
            if (Directory.Exists(home))
                DeleteHome(home);
            throw;
        }
    }

    private async Task<string?> AuthBlocker(CancellationToken ct)
    {
        if (Authentication == "api-key")
            return ValidApiKey(ApiKey) ? null : $"Set the {ApiKeyVariable} environment variable.";
        try
        {
            Directory.CreateDirectory(State);
            _ = ApprovedAuthFile();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or CodexSetupFailure)
        {
            return "Sign in to ChatGPT in the dedicated Codex login directory.";
        }
        var home = Path.Combine(State, "probe-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(home);
        try
        {
            _ = CopyAuth(home);
            var status = await Probe(["login", "-c", "cli_auth_credentials_store=\"file\"", "status"], ct, home);
            return status?.Split('\n').Any(line => line.Trim() == "Logged in using ChatGPT") == true
                ? null : "The approved Codex login is not signed in to ChatGPT.";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or CodexSetupFailure)
        {
            return "The approved Codex login could not be read.";
        }
        finally { DeleteHome(home); }
    }

    private static bool ValidApiKey(string? value) => value is { Length: > 0 and <= 1024 } && !value.Any(char.IsWhiteSpace) &&
        !value.Any(char.IsControl);

    private static async Task StoreApiKey(string executable, string home, string work, CancellationToken ct)
    {
        var key = ApiKey;
        if (!ValidApiKey(key))
            throw new CodexSetupFailure("The configured hosted API key is missing or malformed.", true);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(10));
        try
        {
            using var process = Process.Start(MakeStart(executable, work,
                ["login", "-c", "cli_auth_credentials_store=\"file\"", "--with-api-key"], home))
                ?? throw new CodexSetupFailure("Codex could not initialize API-key authentication.", true);
            using var owner = new CodexProcessOwner(process);
            var output = process.StandardOutput.BaseStream.CopyToAsync(Stream.Null, deadline.Token);
            var error = process.StandardError.BaseStream.CopyToAsync(Stream.Null, deadline.Token);
            await process.StandardInput.WriteLineAsync(key.AsMemory(), deadline.Token);
            process.StandardInput.Close();
            await Task.WhenAll(output, error, process.WaitForExitAsync(deadline.Token));
            if (process.ExitCode != 0)
                throw new CodexSetupFailure("Codex could not initialize API-key authentication.", true);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested && ex is OperationCanceledException or IOException)
        {
            throw new CodexSetupFailure("Codex could not initialize API-key authentication.", true);
        }
    }

    private string ApprovedAuthFile()
    {
        EnsureOrdinaryDirectory(State);
        var path = Settings["ChatGptAuthFile"] ?? Path.Combine(AuthHome, "auth.json");
        if (!Path.IsPathFullyQualified(path) || Path.GetFileName(path) != "auth.json")
            throw new CodexSetupFailure("Configure an absolute path to an approved Codex auth.json file.", true);
        EnsureOrdinaryDirectory(Path.GetDirectoryName(path)!);
        var file = new FileInfo(path);
        if (!file.Exists || file.Length is <= 0 or > MaxAuthBytes || file.Attributes.HasFlag(FileAttributes.ReparsePoint))
            throw new CodexSetupFailure("Sign in to ChatGPT in the dedicated Codex login directory.", true);
        return file.FullName;
    }

    private AuthSnapshot CopyAuth(string home)
    {
        var approved = ApprovedAuthFile();
        var copy = Path.Combine(home, "auth.json");
        File.Copy(approved, copy);
        return new(approved, HashFile(copy));
    }

    public void Cleanup(Guid run)
    {
        if (!Path.IsPathFullyQualified(State))
            return;
        var runs = Path.Combine(State, "runs");
        var home = Path.Combine(runs, run.ToString("N"));
        if (!Directory.Exists(home))
            return;
        EnsureOrdinaryDirectory(State);
        EnsureOrdinaryDirectory(runs);
        DeleteHome(home);
    }

    private static void EnsureOrdinaryDirectory(string path)
    {
        if (!Directory.Exists(path) || File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint))
            throw new CodexSetupFailure("Codex state and login directories must be ordinary local directories.");
    }

    private async Task<string?> Probe(string[] args, CancellationToken ct, string? home = null)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(5));
        try
        {
            if (Executable is not { } executable)
                return null;
            using var process = Process.Start(MakeStart(executable, Path.GetTempPath(), args, home));
            if (process is null)
                return null;
            using var owner = process.HasExited ? null : new CodexProcessOwner(process);
            process.StandardInput.Close();
            var output = process.StandardOutput.ReadToEndAsync(deadline.Token);
            var error = process.StandardError.ReadToEndAsync(deadline.Token);
            await Task.WhenAll(output, error, process.WaitForExitAsync(deadline.Token));
            if (process.ExitCode != 0)
                return null;
            // Login status is written to stderr and may follow startup warnings.
            return args[0] == "login" ? await output + "\n" + await error : (await output).Trim();
        }
        catch (Exception ex) when (!ct.IsCancellationRequested && ex is IOException or
            OperationCanceledException or System.ComponentModel.Win32Exception or CodexSetupFailure)
        {
            return null;
        }
    }

    private static ProcessStartInfo MakeStart(string executable, string cwd, IEnumerable<string> arguments, string? home)
    {
        var start = new ProcessStartInfo(executable)
        {
            WorkingDirectory = cwd, UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true,
            RedirectStandardOutput = true, RedirectStandardError = true, StandardInputEncoding = new UTF8Encoding(false),
            StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8
        };
        start.Environment.Clear();
        foreach (var key in new[] { "SYSTEMROOT", "WINDIR", "PATH", "COMSPEC", "TEMP", "TMP", "PROGRAMDATA" })
        {
            if (Environment.GetEnvironmentVariable(key) is { } value)
                start.Environment[key] = value;
        }
        if (home is not null)
        {
            start.Environment["CODEX_HOME"] = home;
            start.Environment["USERPROFILE"] = home;
            start.Environment["APPDATA"] = home;
            start.Environment["LOCALAPPDATA"] = home;
        }
        start.Environment["CODEX_EXEC_SERVER_URL"] = "none";
        start.Environment["NO_COLOR"] = "1";
        foreach (var argument in arguments)
            start.ArgumentList.Add(argument);
        return start;
    }

    private static string TomlString(string value) => JsonSerializer.Serialize(value,
        new JsonSerializerOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping });

    private static void DeleteHome(string home)
    {
        try
        {
            EnsureOrdinaryDirectory(home);
            Directory.Delete(home, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new DevelopmentFailure("The private Codex run directory could not be removed.");
        }
    }

    private static string HashFile(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(stream));
    }

    private sealed record AuthSnapshot(string Path, string Hash);

    private sealed class CodexProcess : ICodexProcess
    {
        private const int LineLimit = 1_000_000;
        private readonly Process process;
        private readonly CodexProcessOwner owner;
        private readonly Task stderr;
        private readonly string home;
        private readonly FileStream? lease;
        private readonly AuthSnapshot? authentication;
        private readonly char[] buffer = new char[4096];
        private int position;
        private int length;

        public CodexProcess(ProcessStartInfo start, string home, FileStream? lease, AuthSnapshot? authentication)
        {
            this.home = home;
            this.lease = lease;
            this.authentication = authentication;
            process = Process.Start(start) ?? throw new CodexSetupFailure("Codex CLI could not start.");
            try { owner = new(process); }
            catch { process.Dispose(); throw; }
            stderr = process.StandardError.BaseStream.CopyToAsync(Stream.Null);
        }

        public async Task Write(object message, CancellationToken ct)
        {
            await process.StandardInput.WriteLineAsync(JsonSerializer.Serialize(message, DevelopmentCatalog.Json).AsMemory(), ct);
            await process.StandardInput.FlushAsync(ct);
        }

        public async Task<JsonElement?> Read(CancellationToken ct)
        {
            var line = new StringBuilder();
            while (true)
            {
                if (position == length)
                {
                    length = await process.StandardOutput.ReadAsync(buffer.AsMemory(), ct);
                    position = 0;
                    if (length == 0)
                        return line.Length == 0 ? null : throw new DevelopmentFailure("Codex sent an incomplete protocol event.");
                }
                var newline = Array.IndexOf(buffer, '\n', position, length - position);
                var next = newline < 0 ? length : newline;
                if (line.Length + next - position > LineLimit)
                    throw new DevelopmentFailure("A Codex protocol event exceeded the size limit.");
                line.Append(buffer, position, next - position);
                position = newline < 0 ? next : next + 1;
                if (newline >= 0)
                    return JsonSerializer.Deserialize<JsonElement>(line.ToString());
            }
        }

        public async ValueTask DisposeAsync()
        {
            owner.Dispose();
            try
            {
                using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(6));
                try { await Task.WhenAll(process.WaitForExitAsync(deadline.Token), stderr.WaitAsync(deadline.Token)); }
                catch (OperationCanceledException) { throw new DevelopmentFailure("Codex CLI process termination could not be confirmed."); }
                if (authentication is { Path: var authFile, Hash: var original })
                {
                    var refreshed = new FileInfo(Path.Combine(home, "auth.json"));
                    if (refreshed.Exists && refreshed.Length is > 0 and <= MaxAuthBytes &&
                        !refreshed.Attributes.HasFlag(FileAttributes.ReparsePoint) && HashFile(refreshed.FullName) != original &&
                        File.Exists(authFile) && !File.GetAttributes(authFile).HasFlag(FileAttributes.ReparsePoint) &&
                        HashFile(authFile) == original)
                    {
                        var replacement = authFile + "." + Guid.NewGuid().ToString("N") + ".tmp";
                        try
                        {
                            File.Copy(refreshed.FullName, replacement);
                            File.Move(replacement, authFile, overwrite: true);
                        }
                        finally { File.Delete(replacement); }
                    }
                }
            }
            finally
            {
                process.Dispose();
                lease?.Dispose();
                DeleteHome(home);
            }
        }
    }
}

// The host process and any children stop when ORION exits, including during worker recovery.
internal sealed class CodexProcessOwner : IDisposable
{
    private readonly SafeFileHandle job;

    public CodexProcessOwner(Process process)
    {
        job = CreateJobObject(IntPtr.Zero, null);
        var limits = new Limits { Basic = new() { Flags = 0x2000 } }; // JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE
        if (job.IsInvalid || !SetInformationJobObject(job, 9, ref limits, (uint)Marshal.SizeOf<Limits>()) ||
            !AssignProcessToJobObject(job, process.SafeHandle))
        {
            job.Dispose();
            try { process.Kill(entireProcessTree: true); }
            catch (InvalidOperationException) { }
            throw new CodexSetupFailure("Codex could not be assigned to its Windows process containment job.");
        }
    }

    public void Dispose() => job.Dispose();

    [StructLayout(LayoutKind.Sequential)]
    private struct BasicLimits
    {
        public long ProcessTime, JobTime;
        public uint Flags;
        public nuint MinimumWorkingSet, MaximumWorkingSet;
        public uint ActiveProcesses;
        public nuint Affinity;
        public uint Priority, SchedulingClass;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Limits
    {
        public BasicLimits Basic;
        public ulong ReadOps, WriteOps, OtherOps, ReadBytes, WriteBytes, OtherBytes;
        public nuint ProcessMemory, JobMemory, PeakProcessMemory, PeakJobMemory;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateJobObject(IntPtr attributes, string? name);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetInformationJobObject(SafeFileHandle job, int kind, ref Limits information, uint size);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool AssignProcessToJobObject(SafeFileHandle job, SafeProcessHandle process);
}
