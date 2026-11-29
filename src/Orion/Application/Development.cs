using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Orion.Domain;
using Orion.Infrastructure;

namespace Orion.Application;

public sealed record DevelopmentLimits(int Cpus, int MemoryMiB, int WorkspaceMiB, int Pids, int Turns, int OutputTokens)
{
    public static DevelopmentLimits Default => new(4, 6144, 512, 256, 48, 4096);
}

public sealed record BenchmarkTask(string Id, string Name, string Difficulty, int TimeoutSeconds,
    string Description, string Instructions, string[] Acceptance, string Expected);
public sealed record BenchmarkSuite(string Version, string Repository, string Commit, int ContextLength,
    DevelopmentLimits Resources, string[] Verification, BenchmarkTask[] Tasks)
{
    public BenchmarkProfile[] Profiles =>
    [
        new("standard", "Standard", ContextLength, Resources),
        new("extended", "Extended", ContextLength, Resources with { Turns = 100, OutputTokens = 8192 })
    ];
}
public sealed record BenchmarkProfile(string Id, string Name, int ContextLength, DevelopmentLimits Limits);
public sealed record ApprovedRepository(string Id, string Name, string Path, string[]? Verification = null);
public sealed record LocalModel(string Name, string? Digest, string? Quantization);
public sealed record SandboxImages(string Agent, string Evaluator);
public sealed record InferenceOptions(int ContextLength, int OutputTokens, double Temperature, int Seed, bool Think,
    int TopK = 20, double TopP = 0.95, double PresencePenalty = 0, bool? Truncate = null, bool? Shift = null);
public sealed record DevelopmentSpec(string Repository, string Commit, LocalModel Model, SandboxImages Images,
    string Agent, InferenceOptions? Inference, DevelopmentLimits Limits, BenchmarkTask? Benchmark,
    string? DefinitionVersion, string? DefinitionDigest, string[] Verification, Guid? BatchId, string InferenceProvider = "Ollama",
    bool ReadOnly = false, string? Profile = null, string? Harness = null, CodexRunSettings? Codex = null);
public sealed record DevelopmentRequest(string? Repository, string? Commit, string? Instructions, string? Model,
    int? TimeoutSeconds, string? Benchmark, bool ReadOnly = false, string? Profile = null,
    string? Harness = null, bool HostedUsageConfirmed = false);
public sealed record ReviewRequest(DevelopmentOutcome Outcome, string? Notes);

public static class DevelopmentHarness
{
    public const string Native = "orion-native";
    public const string CodexLocal = "codex-local";
    public const string CodexHosted = "codex-hosted";
    public const string CodexProfile = "codex-runtime";
}

public sealed record CodexRunSettings(string Version, string Protocol, string Authentication, bool HostedUsageConfirmed,
    int? ContextWindow, string? OllamaOrigin = null);
public sealed record CodexAvailability(string? Version, string? LocalBlocker, string? HostedBlocker,
    string? HostedModel, string? HostedAuthentication, int? LocalContextWindow, string? OllamaOrigin = null);

public interface ICodexDevelopmentConfiguration
{
    Task<CodexAvailability> Inspect(CancellationToken ct);
}

public interface IDevelopmentEnvironment
{
    Task<string> ResolveCommit(ApprovedRepository repo, string revision, CancellationToken ct);
    Task<SandboxImages> ResolveImages(string? baseline, CancellationToken ct);
}

public interface ILocalModels
{
    Task<IReadOnlyList<LocalModel>> List(CancellationToken ct);
    Task<bool> SupportsTools(string model, CancellationToken ct) => Task.FromResult(true);
}

public sealed class DevelopmentCatalog(IConfiguration config)
{
    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    public const string Agent = "ORION Ollama tools/4";
    public bool Enabled => config.GetValue<bool>("Developer:Enabled");
    public DevelopmentLimits CustomLimits => config.GetSection("Developer:Limits").Get<DevelopmentLimits>() ?? DevelopmentLimits.Default;
    public int ContextLength => config.GetValue("Developer:ContextLength", 65536);
    public IReadOnlyList<ApprovedRepository> Repositories => config.GetSection("Developer:Repositories")
        .Get<ApprovedRepository[]>() ?? [];
    public ApprovedRepository Repository(string? id) => Repositories.SingleOrDefault(r => r.Id == id)
        ?? throw new ValidationFailure("Select an approved local repository.");

    public (BenchmarkSuite Suite, string Digest) Load()
    {
        var path = config["Developer:Catalog"] ?? Path.Combine(AppContext.BaseDirectory, "developer", "benchmarks.json");
        var data = File.ReadAllBytes(path);
        return (JsonSerializer.Deserialize<BenchmarkSuite>(data, Json)!, Convert.ToHexStringLower(SHA256.HashData(data)));
    }
}

public sealed class DevelopmentService(OrionDb db, AutomationService queue, DevelopmentCatalog catalog,
    IDevelopmentEnvironment environment, ILocalModels models, IUpdates updates, TimeProvider clock,
    ICodexDevelopmentConfiguration? codex = null)
{
    public async Task<Guid[]> Enqueue(DevelopmentRequest request, CancellationToken ct)
    {
        if (!catalog.Enabled)
            throw new ValidationFailure("Local development is disabled. Configure the isolated runner before starting a task.");
        var (suite, digest) = catalog.Load();
        var tasks = request.Benchmark switch
        {
            null => new BenchmarkTask?[] { null },
            "suite" => suite.Tasks.Cast<BenchmarkTask?>().ToArray(),
            var id => new BenchmarkTask?[] { suite.Tasks.SingleOrDefault(t => t.Id == id) ?? throw new ValidationFailure("Unknown benchmark.") }
        };
        var benchmark = request.Benchmark is not null;
        var harness = request.Harness ?? DevelopmentHarness.Native;
        if (harness is not (DevelopmentHarness.Native or DevelopmentHarness.CodexLocal or DevelopmentHarness.CodexHosted))
            throw new ValidationFailure("Choose a supported coding harness.");
        var native = harness == DevelopmentHarness.Native;
        var hosted = harness == DevelopmentHarness.CodexHosted;
        if (hosted && !request.HostedUsageConfirmed)
            throw new ValidationFailure("Confirm hosted usage for this execution or suite.");
        if (!benchmark && request.Profile is not null)
            throw new ValidationFailure("Resource profiles apply to benchmark runs.");
        if (benchmark && !native && request.Profile is not (null or DevelopmentHarness.CodexProfile))
            throw new ValidationFailure("Choose the Codex CLI resource profile.");
        var profile = benchmark && native ? suite.Profiles.SingleOrDefault(p => p.Id == (request.Profile ?? "standard"))
            ?? throw new ValidationFailure("Unknown benchmark resource profile.") : null;
        var repo = catalog.Repository(benchmark ? suite.Repository : request.Repository);
        CodexRunSettings? codexSettings = null;
        if (!native)
        {
            var status = await (codex ?? throw new ValidationFailure("Codex CLI is unavailable.")).Inspect(ct);
            var blocker = hosted ? status.HostedBlocker : status.LocalBlocker;
            if (blocker is not null || status.Version is null)
                throw new ValidationFailure(blocker ?? "Codex CLI is unavailable.");
            if (hosted && (status.HostedModel is null || request.Model != status.HostedModel || status.HostedAuthentication is null))
                throw new ValidationFailure("Select the explicitly configured hosted model.");
            codexSettings = new(status.Version, "orion-codex-app-server/1", hosted ? status.HostedAuthentication! : "none",
                hosted, hosted ? null : status.LocalContextWindow, hosted ? null : status.OllamaOrigin);
        }
        var model = hosted ? new LocalModel(request.Model!, null, null) :
            (await models.List(ct)).SingleOrDefault(m => m.Name == request.Model)
                ?? throw new ValidationFailure("Select an installed local model.");
        if (harness == DevelopmentHarness.CodexLocal && !await models.SupportsTools(model.Name, ct))
            throw new ValidationFailure("Select an installed Ollama model that advertises tool calling.");
        var instructions = request.Instructions?.Trim();
        var timeout = request.TimeoutSeconds ?? 900;
        if (!benchmark && (instructions is not { Length: >= 1 and <= 20000 } || instructions.Contains('\0') || timeout is < 30 or > 3600))
            throw new ValidationFailure("Enter instructions up to 20,000 characters and a timeout between 30 and 3,600 seconds.");
        var revision = benchmark ? suite.Commit : request.Commit?.Trim() ?? "";
        if (!Regex.IsMatch(revision, "\\A[0-9a-fA-F]{40}\\z", RegexOptions.CultureInvariant))
            throw new ValidationFailure("Supply a full 40-character Git commit ID.");
        var commit = await environment.ResolveCommit(repo, revision, ct);
        var images = await environment.ResolveImages(benchmark ? commit : null, ct);
        var limits = profile?.Limits ?? (benchmark ? suite.Resources : catalog.CustomLimits);
        var context = profile?.ContextLength ?? catalog.ContextLength;
        if (limits.Cpus is < 1 or > 16 || limits.MemoryMiB is < 1024 or > 16384 ||
            limits.WorkspaceMiB is < 64 or > 2048 || limits.Pids is < 32 or > 512 ||
            native && (context is < 4096 or > 262144 || limits.Turns < 1 || limits.Turns > (profile is null ? 96 : 100) ||
                limits.OutputTokens is < 256 or > 8192 || limits.OutputTokens > context / 2))
            throw new ValidationFailure("The developer context or resource limits are outside supported bounds.");
        var inference = native ? new InferenceOptions(context, limits.OutputTokens, 0.2, 42, true, Truncate: false, Shift: false) : null;
        if (!native)
            limits = limits with { Turns = 0, OutputTokens = 0 };
        Guid? batch = tasks.Length > 1 ? Guid.NewGuid() : null;
        var now = clock.GetUtcNow();
        var verification = benchmark ? suite.Verification : repo.Verification ??
            (repo.Id == suite.Repository ? ["backend-build", "candidate-tests", "frontend-build"] : []);
        if (verification.Any(check => check is not ("backend-build" or "candidate-tests" or "baseline-tests" or "frontend-build" or "functional")
            || check == "functional" && !benchmark))
            throw new ValidationFailure("The repository verification configuration is invalid.");
        var runs = tasks.Select((task, index) =>
        {
            var spec = new DevelopmentSpec(repo.Id, commit, model, images,
                codexSettings is null ? DevelopmentCatalog.Agent : $"Codex CLI {codexSettings.Version}", inference, limits,
                task, benchmark ? suite.Version : null, benchmark ? digest : null, verification, batch,
                InferenceProvider: hosted ? "OpenAI" : "Ollama", ReadOnly: !benchmark && request.ReadOnly,
                Profile: !benchmark ? null : native ? profile?.Id : DevelopmentHarness.CodexProfile,
                Harness: native ? null : harness, Codex: codexSettings);
            var prompt = task is null ? instructions! :
                $"{task.Instructions}\n\nAcceptance criteria:\n- {string.Join("\n- ", task.Acceptance)}\n\nExpected behaviour: {task.Expected}";
            return AutomationExecution.Develop(task is null ? $"Development · {repo.Name}" : $"{task.Id} · {task.Name}",
                prompt, JsonSerializer.Serialize(spec, DevelopmentCatalog.Json), task?.TimeoutSeconds ?? timeout,
                now.AddTicks(10L * index), task?.Id, batch);
        }).ToArray();
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        await queue.Lock(ct);
        db.Executions.AddRange(runs);
        foreach (var run in runs)
            queue.Log(run.Id, "Local development queued.");
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        await updates.Changed();
        return runs.Select(r => r.Id).ToArray();
    }

    public async Task<int> CancelBatch(Guid id, CancellationToken ct)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        await queue.Lock(ct);
        var active = await db.Executions.Where(r => r.DeveloperBatchId == id &&
            (r.Status == RunStatus.Queued || r.Status == RunStatus.Running)).ToListAsync(ct);
        foreach (var run in active)
        {
            run.RequestCancellation(clock.GetUtcNow());
            queue.Log(run.Id, "Suite cancellation requested.");
        }
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        if (active.Count != 0)
            await updates.Changed();
        return active.Count;
    }

    public async Task<bool> Review(Guid id, ReviewRequest request, CancellationToken ct)
    {
        if (request.Outcome is not (DevelopmentOutcome.Passed or DevelopmentOutcome.PartiallyPassed or DevelopmentOutcome.Failed))
            throw new ValidationFailure("Choose Passed, Partially passed or Failed.");
        var notes = Rules.Text(request.Notes, 2000, "Review notes");
        if (notes.Contains('\0'))
            throw new ValidationFailure("Review notes must be text.");
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        await queue.Lock(ct);
        var run = await db.Executions.FindAsync([id], ct);
        if (run is not { Kind: TaskKind.LocalDevelopment, Status: RunStatus.Completed, DeveloperResult: { } evidence })
            return false;
        var result = JsonSerializer.Deserialize<DevelopmentResult>(evidence, DevelopmentCatalog.Json)!;
        if (result.Outcome != DevelopmentOutcome.ManualReviewRequired || result.Review is not null)
            return false;
        result = result with { Review = new(request.Outcome, notes, clock.GetUtcNow()) };
        run.RecordDevelopment(null, JsonSerializer.Serialize(result, DevelopmentCatalog.Json),
            JsonSerializer.Serialize(DevelopmentSummary.From(result), DevelopmentCatalog.Json));
        queue.Log(run.Id, "The owner recorded a manual evaluation.");
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        await updates.Changed();
        return true;
    }
}
