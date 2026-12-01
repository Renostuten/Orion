using System.Diagnostics;
using System.Formats.Tar;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Orion.Application;
using Orion.Domain;

namespace Orion.Infrastructure;

public interface IDevelopmentSandbox : IDevelopmentEnvironment
{
    Task<byte[]> Archive(ApprovedRepository repository, string commit, CancellationToken ct);
    Task Open(Guid id, DevelopmentSpec spec, byte[] archive, CancellationToken ct);
    Task<ProcessOutput> Shell(Guid id, string command, CancellationToken ct);
    Task<ProcessOutput> EditTool(Guid id, string name, JsonElement arguments, CancellationToken ct);
    Task<string> InspectChanges(Guid id, CancellationToken ct);
    async Task<string?> ObserveChanges(Guid id, CancellationToken ct) => await InspectChanges(id, ct);
    Task<long?> PeakMemory(Guid id, CancellationToken ct);
    Task Freeze(Guid id, CancellationToken ct);
    Task<string> Capture(Guid id, CancellationToken ct);
    Task<string> VerifyCandidate(Guid id, DevelopmentSpec spec, byte[] archive, string[] checks,
        Func<VerificationCheck, Task> report, CancellationToken ct);
    Task<ProcessOutput> Verify(Guid id, DevelopmentSpec spec, byte[] archive, string check, CancellationToken ct);
    Task<bool> Stop(Guid id, CancellationToken ct);
}

public sealed record ProcessOutput(int ExitCode, byte[] Bytes, bool Truncated, string Error, bool ErrorTruncated = false)
{
    public string Stdout => Encoding.UTF8.GetString(Bytes).Replace("\0", "\uFFFD");
    public string Output => Stdout + (Truncated ? "\n[Output truncated]" : "");
}

public sealed class DockerDevelopmentSandbox(IConfiguration config) : IDevelopmentSandbox
{
    private const int ArchiveLimit = 32 * 1024 * 1024;
    private string Context => config["Developer:DockerContext"] ?? (OperatingSystem.IsWindows() ? "desktop-linux" : "default");

    public async Task<string> ResolveCommit(ApprovedRepository repo, string revision, CancellationToken ct)
    {
        if (!Path.IsPathFullyQualified(repo.Path) || !CommitId(revision))
            throw new ValidationFailure("The approved repository path or commit is invalid.");
        var result = await Git(repo, ["rev-parse", "--verify", "--end-of-options", revision + "^{commit}"], 128, ct);
        if (result.ExitCode != 0 || !string.Equals(result.Output.Trim(), revision, StringComparison.OrdinalIgnoreCase))
            throw new ValidationFailure("The configured commit is unavailable in the approved repository.");
        return result.Output.Trim();
    }

    public async Task<SandboxImages> ResolveImages(string? baseline, CancellationToken ct)
    {
        await CheckDaemon(ct);
        return new(await InspectImage(config["Developer:Image"] ?? "orion-developer:0.3", "agent", baseline, ct),
            await InspectImage(config["Developer:EvaluatorImage"] ?? "orion-developer-evaluator:0.3", "evaluator", baseline, ct));
    }

    private async Task CheckDaemon(CancellationToken ct)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(12));
        try
        {
            var target = await Process("docker", ["context", "inspect", "--format", "{{.Endpoints.docker.Host}}", "--", Context],
                null, 350, deadline.Token);
            var host = target.Output.Trim();
            if (target.ExitCode != 0 || !(host.StartsWith("npipe:////./pipe/", StringComparison.Ordinal) ||
                                         host.StartsWith("unix:///", StringComparison.Ordinal)))
                throw new ValidationFailure("The developer runner requires a local Docker context.");
            var server = await Docker(["info", "--format", "{{.OSType}} {{json .SecurityOptions}}"], null, 2000, deadline.Token);
            if (server.ExitCode != 0 || !server.Output.StartsWith("linux ", StringComparison.Ordinal) ||
                !server.Output.Contains("seccomp,profile=builtin", StringComparison.Ordinal))
                throw new ValidationFailure("The developer runner requires Linux Docker with the builtin seccomp profile.");
        }
        catch (Exception ex) when (!ct.IsCancellationRequested &&
            ex is System.ComponentModel.Win32Exception or OperationCanceledException)
        {
            throw new ValidationFailure("The local Docker daemon or client is unavailable.");
        }
    }

    private async Task<string> InspectImage(string image, string role, string? baseline, CancellationToken ct)
    {
        if (!Regex.IsMatch(image, "\\A[a-zA-Z0-9][a-zA-Z0-9/:._@-]{0,199}\\z"))
            throw new ValidationFailure("The developer image configuration is invalid.");
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(8));
        var inspected = await Docker(["image", "inspect", "--format", "{{json .}}", image], null, 32768, deadline.Token);
        if (inspected.ExitCode == 0 && !inspected.Truncated)
        {
            using var info = JsonDocument.Parse(inspected.Bytes);
            var details = info.RootElement;
            if (OllamaDevelopment.Field(details, "Id") is { } id && ImageId(id) &&
                details.TryGetProperty("Config", out var settings) && settings.TryGetProperty("Labels", out var labels) &&
                OllamaDevelopment.Field(labels, "org.orion.developer.role") == role &&
                OllamaDevelopment.Field(labels, "org.orion.developer.protocol") == "3" &&
                (baseline is null || OllamaDevelopment.Field(labels, "org.orion.developer.baseline") == baseline) &&
                (!settings.TryGetProperty("Volumes", out var volumes) || volumes.ValueKind == JsonValueKind.Null ||
                    volumes.ValueKind == JsonValueKind.Object && !volumes.EnumerateObject().Any()))
                return id;
        }
        throw new ValidationFailure("Prepare the current local developer images for the pinned benchmark baseline.");
    }

    public async Task<byte[]> Archive(ApprovedRepository repository, string commit, CancellationToken ct)
    {
        if (!CommitId(commit) || !Path.IsPathFullyQualified(repository.Path))
            throw new DevelopmentFailure("The approved snapshot configuration is invalid.");
        var entries = await Git(repository, ["ls-tree", "-rz", "--full-tree", commit], 1024 * 1024, ct);
        if (entries.ExitCode != 0 || entries.Truncated)
            throw new DevelopmentFailure("The approved Git tree could not be read.");
        var blobs = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var entry in Encoding.UTF8.GetString(entries.Bytes).Split('\0', StringSplitOptions.RemoveEmptyEntries))
        {
            var tab = entry.IndexOf('\t');
            if (tab != 52 || !(entry.StartsWith("100644 blob ", StringComparison.Ordinal) ||
                             entry.StartsWith("100755 blob ", StringComparison.Ordinal)) || !SafePath(entry[(tab + 1)..]))
                throw new DevelopmentFailure("The pinned repository contains a prohibited path, symlink or submodule.");
            blobs.Add(entry[(tab + 1)..], entry[12..tab]);
        }
        var archive = await Git(repository, ["-c", "core.autocrlf=false", "-c", "core.eol=lf",
            "-c", "tar.umask=0002", "archive", "--format=tar", commit], ArchiveLimit, ct);
        if (archive.ExitCode != 0 || archive.Truncated)
            throw new DevelopmentFailure("The Git snapshot could not be created within the 32 MiB archive limit.");
        using var buffer = new MemoryStream(archive.Bytes);
        using var reader = new TarReader(buffer);
        while (reader.GetNextEntry() is { } entry)
        {
            if (entry is PaxGlobalExtendedAttributesTarEntry metadata && metadata.GlobalExtendedAttributes.Count == 1 &&
                metadata.GlobalExtendedAttributes.TryGetValue("comment", out var archiveCommit) && archiveCommit == commit)
                continue;
            if (!SafePath(entry.Name) || entry.EntryType is not (TarEntryType.Directory or TarEntryType.RegularFile or TarEntryType.V7RegularFile))
                throw new DevelopmentFailure("The exported Git snapshot contains an unsupported entry.");
            if (entry.EntryType == TarEntryType.Directory)
                continue;
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA1);
            hash.AppendData(Encoding.ASCII.GetBytes(FormattableString.Invariant($"blob {entry.Length}\0")));
            if (entry.DataStream is { } content)
                hash.AppendData(await ReadBlob(content, (int)entry.Length, ct));
            if (!blobs.Remove(entry.Name, out var blob) || Convert.ToHexStringLower(hash.GetHashAndReset()) != blob)
                throw new DevelopmentFailure("Git export attributes changed the contents of the pinned commit.");
        }
        if (blobs.Count != 0)
            throw new DevelopmentFailure("Git export attributes omitted files from the pinned commit.");
        return archive.Bytes;
    }

    private static async Task<byte[]> ReadBlob(Stream content, int length, CancellationToken ct)
    {
        var bytes = new byte[length];
        await content.ReadExactlyAsync(bytes, ct);
        return bytes;
    }

    public static bool SafePath(string path) => !string.IsNullOrWhiteSpace(path) && !path.Contains('\\') &&
        !path.StartsWith('/') && !path.Any(char.IsControl) && path.TrimEnd('/').Split('/').All(segment =>
            segment is not ("" or "." or "..") && !segment.Equals(".git", StringComparison.OrdinalIgnoreCase) &&
            !segment.Equals(".ssh", StringComparison.OrdinalIgnoreCase) &&
            !segment.Equals(".orion", StringComparison.OrdinalIgnoreCase) &&
            !segment.Equals(".git-credentials", StringComparison.OrdinalIgnoreCase) &&
            !segment.Equals(".npmrc", StringComparison.OrdinalIgnoreCase) &&
            !segment.Equals(".netrc", StringComparison.OrdinalIgnoreCase) &&
            (!segment.StartsWith(".env", StringComparison.OrdinalIgnoreCase) || segment == ".env.example"));

    public async Task Open(Guid id, DevelopmentSpec spec, byte[] archive, CancellationToken ct)
    {
        if (!ImageId(spec.Images.Agent) || !ImageId(spec.Images.Evaluator))
            throw new DevelopmentFailure("The sandbox image must be pinned by content ID.");
        await CheckDaemon(ct);
        await InspectImage(spec.Images.Agent, "agent", spec.Benchmark is null ? null : spec.Commit, ct);
        await InspectImage(spec.Images.Evaluator, "evaluator", spec.Benchmark is null ? null : spec.Commit, ct);
        await Require(["volume", "create", "--driver", "local", "--opt", "type=tmpfs", "--opt", "device=tmpfs",
            "--opt", $"o=size={spec.Limits.WorkspaceMiB}m,uid=10001,gid=10001,mode=0700,nosuid,nodev,exec", Volume(id)], ct);
        // The capture container keeps the tmpfs mounted when the agent container is killed.
        await Start(id, spec, "capture", ct);
        await Start(id, spec, "agent", ct);
        await Prepare(id, "capture", archive, ct);
        await Prepare(id, "agent", archive, ct);
    }

    public async Task<ProcessOutput> Shell(Guid id, string command, CancellationToken ct) =>
        AgentOutput(await Docker(["exec", "-w", "/work/repo", Name(id, "agent"), "timeout", "--kill-after=2s", "90s",
            "/bin/sh", "-c", command], null, 20000, ct));

    public async Task<ProcessOutput> EditTool(Guid id, string name, JsonElement arguments, CancellationToken ct) =>
        AgentOutput(await Docker(["exec", "-i", Name(id, "agent"), "timeout", "--kill-after=2s", "15s",
            "python3", "/opt/orion/runner.py", "workspace", name], JsonSerializer.SerializeToUtf8Bytes(arguments), 20000, ct));

    private static ProcessOutput AgentOutput(ProcessOutput output)
    {
        if (output.ExitCode != 0 && (output.Error.StartsWith("Error response from daemon:", StringComparison.Ordinal) ||
            output.Error.StartsWith("OCI runtime exec failed:", StringComparison.Ordinal)))
            throw new DevelopmentFailure("The Docker daemon could not execute a workspace operation.");
        return output;
    }

    public Task<string> InspectChanges(Guid id, CancellationToken ct) =>
        WithPausedAgent(id, () => Capture(id, "capture", ["timeout", "--kill-after=1s", "10s"], ct), ct);

    public Task<string?> ObserveChanges(Guid id, CancellationToken ct) =>
        WithPausedAgent<string?>(id, async () =>
        {
            try { return await Capture(id, "capture", ["timeout", "--kill-after=1s", "3s"], ct); }
            catch (DevelopmentFailure) { return null; }
        }, ct);

    private async Task<T> WithPausedAgent<T>(Guid id, Func<Task<T>> action, CancellationToken ct)
    {
        var agent = Name(id, "agent");
        // Compare against the capture container's own baseline while workspace writers are stopped.
        var paused = false;
        try
        {
            await Require(["pause", agent], ct);
            paused = true;
            return await action();
        }
        finally
        {
            if (paused || ct.IsCancellationRequested)
            {
                using var resume = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                try { await Require(["unpause", agent], resume.Token); }
                catch (Exception ex) when (ct.IsCancellationRequested && ex is DevelopmentFailure or OperationCanceledException) { }
                catch (OperationCanceledException) { throw new DevelopmentFailure("The agent sandbox could not be resumed."); }
            }
        }
    }

    public async Task<long?> PeakMemory(Guid id, CancellationToken ct)
    {
        var response = await Docker(["exec", Name(id, "agent"), "cat", "/sys/fs/cgroup/memory.peak"], null, 100, ct);
        return response.ExitCode == 0 && long.TryParse(response.Output.Trim(), out var bytes) ? bytes : null;
    }

    public async Task Freeze(Guid id, CancellationToken ct)
    {
        if (!await RemoveContainer(Name(id, "agent"), ct))
            throw new DevelopmentFailure("The agent sandbox could not be stopped before verification.");
    }

    public Task<string> Capture(Guid id, CancellationToken ct) => Capture(id, "capture", [], ct);

    private async Task<string> Capture(Guid id, string role, string[] deadline, CancellationToken ct)
    {
        // A cancelled Docker client may leave its exec process running. Serialize access to the scratch checkout.
        var result = await Docker(["exec", Name(id, role), "flock", "/tmp/orion-capture.lock", .. deadline,
            "python3", "/opt/orion/runner.py", "capture"], null, 8_000_000, ct);
        if (result.ExitCode != 0 || result.Truncated)
            throw new DevelopmentFailure("The isolated workspace could not be captured within artifact limits.");
        return result.Output;
    }

    public async Task<string> VerifyCandidate(Guid id, DevelopmentSpec spec, byte[] archive, string[] checks,
        Func<VerificationCheck, Task> report, CancellationToken ct)
    {
        if (checks.Length == 0 || checks.Any(check => check is not ("backend-build" or "frontend-build" or "candidate-tests")))
            throw new DevelopmentFailure("An unsupported candidate verification command was requested.");

        const string role = "candidate";
        try
        {
            // The agent image has cached dependencies and no independent tests or fixtures.
            await Start(id, spec, role, ct);
            await Prepare(id, role, archive, ct);
            var snapshot = await WithPausedAgent(id, () => Capture(id, role, [], ct), ct);
            var backendFailed = false;
            foreach (var check in checks)
            {
                if (check == "candidate-tests" && backendFailed)
                    continue;
                var output = await Docker(["exec", Name(id, role), "python3", "/opt/orion/runner.py", "candidate-check", check],
                    null, 160000, ct);
                if (output.ExitCode != 0 || output.Truncated ||
                    JsonSerializer.Deserialize<VerificationCheck>(output.Output, DevelopmentCatalog.Json) is not { } item ||
                    item.Name != check || item.ExitCode is null || item.Passed != (item.ExitCode == 0) || item.Output is null)
                    throw new DevelopmentFailure("Candidate verification could not report a result.");
                await report(item);
                backendFailed |= check == "backend-build" && !item.Passed;
            }
            return snapshot;
        }
        finally
        {
            using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(8));
            if (!await RemoveContainer(Name(id, role), cleanup.Token))
                throw new DevelopmentFailure("The candidate verification sandbox could not be removed.");
        }
    }

    public async Task<ProcessOutput> Verify(Guid id, DevelopmentSpec spec, byte[] archive, string check, CancellationToken ct)
    {
        await Start(id, spec, "verify", ct);
        try
        {
            await Prepare(id, "verify", archive, ct);
            var name = Name(id, "verify");
            await Require(["exec", name, "python3", "/opt/orion/runner.py", "capture"], ct, 8_000_000);
            var target = check == "functional" ? spec.Benchmark!.Id : check;
            return await Docker(["exec", name, "python3", "/opt/orion/runner.py",
                check == "functional" ? "functional" : "check", target], null, 160000, ct);
        }
        finally
        {
            using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(8));
            await RemoveContainer(Name(id, "verify"), cleanup.Token);
        }
    }

    public async Task<bool> Stop(Guid id, CancellationToken ct)
    {
        await CheckDaemon(ct);
        foreach (var role in new[] { "agent", "candidate", "verify", "capture" })
        {
            if (!await RemoveContainer(Name(id, role), ct))
                return false;
        }
        var volume = Volume(id);
        var remove = await Docker(["volume", "rm", volume], null, 1000, ct);
        if (remove.ExitCode == 0)
            return true;
        var list = await Docker(["volume", "ls", "-q", "--filter", $"name={volume}"], null, 1000, ct);
        return list.ExitCode == 0 && !list.Truncated && !list.Output.Split('\n', StringSplitOptions.TrimEntries).Contains(volume);
    }

    private async Task Start(Guid id, DevelopmentSpec spec, string role, CancellationToken ct)
    {
        var limits = spec.Limits;
        var mount = role == "agent" ? "dst=/work,volume-nocopy" : "dst=/submission,readonly,volume-nocopy";
        var memory = $"{limits.MemoryMiB}m";
        await Require(["run", "--detach", "--name", Name(id, role), "--pull=never", "--network=none",
            "--read-only", "--cap-drop=ALL", "--security-opt=no-new-privileges", "--user=10001:10001",
            "--ipc=none", "--init", "--log-driver=none", "--entrypoint=/bin/sleep",
            $"--pids-limit={limits.Pids}", $"--cpus={limits.Cpus}", $"--memory={memory}", $"--memory-swap={memory}",
            "--tmpfs", "/tmp:rw,nosuid,nodev,exec,mode=1777,size=1536m",
            "--mount", $"type=volume,src={Volume(id)},{mount}",
            role == "verify" ? spec.Images.Evaluator : spec.Images.Agent, "infinity"], ct);
    }

    private async Task Prepare(Guid id, string role, byte[] archive, CancellationToken ct)
    {
        var result = await Docker(["exec", "-i", Name(id, role), "python3", "/opt/orion/runner.py", "prepare", role],
            archive, 4000, ct);
        if (result.ExitCode != 0)
            throw new DevelopmentFailure("The isolated workspace could not be initialized.");
    }

    private async Task<bool> RemoveContainer(string name, CancellationToken ct)
    {
        var remove = await Docker(["rm", "-f", name], null, 1000, ct);
        if (remove.ExitCode == 0)
            return true;
        var list = await Docker(["ps", "-aq", "--filter", $"name=^/{name}$"], null, 1000, ct);
        return list.ExitCode == 0 && !list.Truncated && string.IsNullOrWhiteSpace(list.Output);
    }

    private async Task Require(string[] command, CancellationToken ct, int limit = 4000)
    {
        var result = await Docker(command, null, limit, ct);
        if (result.ExitCode != 0 || result.Truncated)
            throw new DevelopmentFailure("A required Docker sandbox operation failed.");
    }

    private Task<ProcessOutput> Docker(string[] args, byte[]? input, int limit, CancellationToken ct) =>
        Process("docker", ["--context", Context, .. args], input, limit, ct);

    private static Task<ProcessOutput> Git(ApprovedRepository repo, string[] args, int limit, CancellationToken ct) =>
        Process("git", ["-C", repo.Path, .. args], null, limit, ct);

    private static bool CommitId(string id) => Regex.IsMatch(id, "\\A[0-9a-fA-F]{40}\\z");
    private static bool ImageId(string id) => Regex.IsMatch(id, "\\Asha256:[0-9a-f]{64}\\z");
    private static string Name(Guid id, string role) => $"orion-dev-{id:N}-{role}";
    private static string Volume(Guid id) => $"orion-dev-{id:N}-workspace";

    private static async Task<ProcessOutput> Process(string executable, string[] args, byte[]? input, int limit, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var start = new ProcessStartInfo(executable)
        {
            WorkingDirectory = AppContext.BaseDirectory, UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardInput = input is not null, RedirectStandardOutput = true, RedirectStandardError = true
        };
        foreach (var variable in start.Environment.Keys.Where(k => k.StartsWith("DOCKER_", StringComparison.OrdinalIgnoreCase) ||
            k.StartsWith("GIT_", StringComparison.OrdinalIgnoreCase)).ToArray())
            start.Environment.Remove(variable);
        foreach (var credential in new[] { "ORION_CODEX_API_KEY", "OPENAI_API_KEY", "CODEX_API_KEY", "CODEX_ACCESS_TOKEN" })
            start.Environment.Remove(credential);
        start.Environment["GIT_TERMINAL_PROMPT"] = "0";
        foreach (var argument in args)
            start.ArgumentList.Add(argument);
        using var process = System.Diagnostics.Process.Start(start) ?? throw new InvalidOperationException("Process did not start.");
        using var killed = ct.Register(() =>
        {
            try { process.Kill(entireProcessTree: true); }
            catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception) { }
        });
        var stdout = Read(process.StandardOutput.BaseStream, limit, ct);
        var stderr = Read(process.StandardError.BaseStream, 4000, ct);
        if (input is not null)
        {
            try { await process.StandardInput.BaseStream.WriteAsync(input, ct); }
            catch (IOException) when (!ct.IsCancellationRequested) { }
            finally { process.StandardInput.Close(); }
        }
        await Task.WhenAll(stdout, stderr, process.WaitForExitAsync(ct));
        var (bytes, truncated) = await stdout;
        var (errorBytes, errorTruncated) = await stderr;
        return new(process.ExitCode, bytes, truncated, Encoding.UTF8.GetString(errorBytes).Replace("\0", "\uFFFD"), errorTruncated);
    }

    private static async Task<(byte[] Bytes, bool Truncated)> Read(Stream source, int limit, CancellationToken ct)
    {
        using var output = new MemoryStream();
        var buffer = new byte[8192];
        var truncated = false;
        int read;
        while ((read = await source.ReadAsync(buffer, ct)) != 0)
        {
            var keep = Math.Min(read, limit - (int)output.Length);
            output.Write(buffer, 0, keep);
            truncated |= keep < read;
        }
        return (output.ToArray(), truncated);
    }
}
