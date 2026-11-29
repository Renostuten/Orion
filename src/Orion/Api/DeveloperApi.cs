using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Orion.Application;
using Orion.Domain;
using Orion.Infrastructure;

namespace Orion.Api;

public static class DeveloperApi
{
    public static void MapDeveloper(this RouteGroupBuilder api)
    {
        var developer = api.MapGroup("/developer");
        developer.MapGet("/catalog", async (DevelopmentCatalog catalog, ILocalModels models,
            ICodexDevelopmentConfiguration codex, CancellationToken ct) =>
        {
            var (suite, digest) = catalog.Load();
            var installed = await models.List(ct);
            var codexStatus = await codex.Inspect(ct);
            var compatible = codexStatus.LocalBlocker is null
                ? await Task.WhenAll(installed.Select(async model => await models.SupportsTools(model.Name, ct) ? model : null))
                : [];
            return new
            {
                catalog.Enabled, Models = installed, CodexLocalModels = compatible.OfType<LocalModel>(),
                Repositories = catalog.Repositories.Select(repo => new { repo.Id, repo.Name }),
                BenchmarkAvailable = catalog.Repositories.Any(repo => repo.Id == suite.Repository),
                suite.Version, DefinitionDigest = digest, suite.Commit, suite.ContextLength, suite.Resources, suite.Tasks, suite.Profiles,
                Codex = codexStatus
            };
        });
        developer.MapPost("/runs", async (DevelopmentRequest input, DevelopmentService service, CancellationToken ct) =>
        {
            var ids = await service.Enqueue(input, ct);
            return Results.Accepted($"/api/developer/runs/{ids[0]}", new { ids });
        });
        developer.MapGet("/runs", (bool? benchmark, int? page, string? model, string? harness, string? agent,
            string? profile, string? definitionVersion, DeveloperQueries queries, CancellationToken ct) =>
            queries.History(benchmark ?? false, page ?? 1, ct, new(model, harness, agent, profile, definitionVersion)));
        developer.MapGet("/runs/{id:guid}", async (Guid id, DeveloperQueries queries, CancellationToken ct) =>
            await queries.Detail(id, ct) is { } run ? Results.Ok(run) : Results.NotFound());
        developer.MapPost("/runs/{id:guid}/cancel", async (Guid id, OrionDb db, AutomationService service, CancellationToken ct) =>
            await db.Executions.AnyAsync(r => r.Id == id && r.Kind == TaskKind.LocalDevelopment, ct) &&
            await service.Cancel(id, ct) ? Results.Accepted() : Results.Conflict());
        developer.MapPost("/batches/{id:guid}/cancel", async (Guid id, DevelopmentService service, CancellationToken ct) =>
            await service.CancelBatch(id, ct) > 0 ? Results.Accepted() : Results.Conflict());
        developer.MapPost("/runs/{id:guid}/review", async (Guid id, ReviewRequest input, DevelopmentService service, CancellationToken ct) =>
            await service.Review(id, input, ct) ? Results.NoContent() : Results.Conflict());
        developer.MapGet("/compare", (string? model, string? harness, string? agent, string? profile,
            string? definitionVersion, DeveloperQueries queries, CancellationToken ct) =>
            queries.Compare(ct, new(model, harness, agent, profile, definitionVersion)));
    }
}

public sealed record DeveloperRunRow(Guid Id, string Name, RunStatus Status, string? Phase, DateTimeOffset QueuedAt,
    DateTimeOffset? StartedAt, DateTimeOffset? FinishedAt, long? ExecutionDurationMs, string? Error,
    bool CancelRequested, int TimeoutSeconds, DevelopmentSpec Spec, DevelopmentSummary? Summary, DevelopmentOutcome? Outcome);
public sealed record DeveloperFilters(string? Model, string? Harness, string? Agent, string? Profile, string? DefinitionVersion);

public sealed class DeveloperQueries(OrionDb db)
{
    public async Task<object> History(bool benchmark, int page, CancellationToken ct, DeveloperFilters? filters = null)
    {
        const int size = 20;
        page = Math.Clamp(page, 1, 100_000);
        var source = Filter(db.Executions.AsNoTracking().Where(r => r.Kind == TaskKind.LocalDevelopment &&
            (r.BenchmarkId != null) == benchmark), filters);
        var total = await source.CountAsync(ct);
        var rows = await SelectRows(source.OrderByDescending(r => r.QueuedAt).ThenByDescending(r => r.Id)
            .Skip((page - 1) * size).Take(size)).ToArrayAsync(ct);
        return new { page, size, total, Items = rows.Select(Row) };
    }

    public async Task<object?> Detail(Guid id, CancellationToken ct)
    {
        var source = db.Executions.AsNoTracking().Where(r => r.Id == id && r.Kind == TaskKind.LocalDevelopment);
        var row = await SelectRows(source).SingleOrDefaultAsync(ct);
        if (row is null)
            return null;
        var details = await source.Select(r => new { r.Instructions, r.DeveloperResult }).SingleAsync(ct);
        var logs = await db.Logs.AsNoTracking().Where(l => l.ExecutionId == id).OrderBy(l => l.Id)
            .Select(l => new { l.Timestamp, l.Level, l.Message }).ToArrayAsync(ct);
        return new { Run = Row(row), details.Instructions, Result = Parse<DevelopmentResult>(details.DeveloperResult), logs };
    }

    public async Task<object> Compare(CancellationToken ct, DeveloperFilters? filters = null)
    {
        var rows = await SelectRows(Filter(db.Executions.AsNoTracking().Where(r => r.BenchmarkId != null && r.FinishedAt != null), filters))
            .ToArrayAsync(ct);
        var attempts = rows.Select(Row).Where(r => r.Summary is not null && r.Spec.Benchmark is not null).ToArray();
        return attempts.GroupBy(ComparisonKey).Select(group =>
        {
            var first = group.First();
            return new
            {
                Key = group.Key, first.Spec.Benchmark!.Id, first.Spec.Benchmark.Name, first.Spec.DefinitionVersion,
                first.Spec.DefinitionDigest, first.Spec.Commit, first.Spec.Images, Agent = first.Summary!.Agent ?? first.Spec.Agent,
                Harness = first.Spec.Harness ?? DevelopmentHarness.Native, first.Spec.InferenceProvider, first.Spec.Profile,
                ContextLength = first.Spec.Inference?.ContextLength ?? first.Spec.Codex?.ContextWindow,
                OutputTokens = first.Spec.Inference?.OutputTokens, Turns = first.Spec.Inference is null ? (int?)null : first.Spec.Limits.Turns,
                ActualContextLength = first.Summary!.ActualContextLength ?? first.Summary.CodexContextWindow,
                first.Summary.Gpu, first.Summary.OllamaVersion, first.TimeoutSeconds,
                Models = group.GroupBy(r => r.Spec.Model).OrderBy(g => g.Key.Name).Select(model =>
                {
                    var passed = model.Count(r => r.Outcome == DevelopmentOutcome.Passed);
                    var partial = model.Count(r => r.Outcome == DevelopmentOutcome.PartiallyPassed);
                    var failed = model.Count(r => r.Outcome == DevelopmentOutcome.Failed);
                    var review = model.Count(r => r.Outcome == DevelopmentOutcome.ManualReviewRequired);
                    return new
                    {
                        Model = model.Key, Attempts = model.Count(), Passed = passed, Partial = partial, Failed = failed,
                        Review = review, Other = model.Count() - passed - partial - failed - review,
                        CompletionRate = (double)(passed + partial + failed + review) / model.Count(),
                        AverageDurationMs = model.Average(r => r.ExecutionDurationMs),
                        AverageTokens = model.Average(r => r.Summary!.TotalTokens),
                        AverageFiles = model.Average(r => (long?)r.Summary!.Files),
                        PeakVramMiB = model.Max(r => r.Summary!.PeakVramMiB),
                        PeakSandboxMemoryBytes = model.Max(r => r.Summary!.PeakSandboxMemoryBytes),
                        ChecksPassed = model.Sum(r => r.Summary!.ChecksPassed), ChecksTotal = model.Sum(r => r.Summary!.ChecksTotal)
                    };
                })
            };
        }).OrderBy(g => g.Id).ToArray();
    }

    private static string ComparisonKey(DeveloperRunRow r) => Convert.ToHexStringLower(SHA256.HashData(
        JsonSerializer.SerializeToUtf8Bytes(new
        {
            r.Spec.Benchmark!.Id, r.Spec.DefinitionDigest, r.Spec.Commit, r.Spec.Images, Agent = r.Summary!.Agent ?? r.Spec.Agent, r.Spec.InferenceProvider,
            Harness = r.Spec.Harness ?? DevelopmentHarness.Native, r.Spec.Profile, r.Spec.Inference, r.Spec.Codex,
            r.Spec.Limits, r.TimeoutSeconds, r.Spec.Verification, r.Summary!.ActualContextLength, r.Summary.Gpu,
            r.Summary.GpuTotalMiB, r.Summary.OllamaVersion, r.Summary.ProcessorArchitecture, r.Summary.LogicalProcessors, r.Summary.HostMemoryBytes,
            r.Summary.CodexContextWindow, r.Summary.CodexReasoningEffort, r.Summary.CodexServiceTier
        })));

    private static IQueryable<AutomationExecution> Filter(IQueryable<AutomationExecution> source, DeveloperFilters? filters)
    {
        if (filters is null)
            return source;
        if (filters.Model is { Length: > 0 } model)
        {
            var json = JsonSerializer.Serialize(new { model = new { name = model } });
            source = source.Where(r => EF.Functions.JsonContains(r.DeveloperSpec!, json));
        }
        if (filters.Harness is { Length: > 0 } harness)
        {
            var json = JsonSerializer.Serialize(new { harness });
            if (harness == DevelopmentHarness.Native)
                source = source.Where(r => !EF.Functions.JsonExists(r.DeveloperSpec!, "harness") ||
                    EF.Functions.JsonContains(r.DeveloperSpec!, """{"harness":null}""") ||
                    EF.Functions.JsonContains(r.DeveloperSpec!, json));
            else
                source = source.Where(r => EF.Functions.JsonContains(r.DeveloperSpec!, json));
        }
        if (filters.Agent is { Length: > 0 } agent)
        {
            var json = JsonSerializer.Serialize(new { agent });
            source = source.Where(r => r.DeveloperSummary != null && EF.Functions.JsonContains(r.DeveloperSummary, json) ||
                (r.DeveloperSummary == null || !EF.Functions.JsonExists(r.DeveloperSummary, "agent") ||
                    EF.Functions.JsonContains(r.DeveloperSummary, """{"agent":null}""")) &&
                EF.Functions.JsonContains(r.DeveloperSpec!, json));
        }
        if (filters.Profile is { Length: > 0 } profile)
        {
            var json = JsonSerializer.Serialize(new { profile });
            source = profile == "legacy"
                ? source.Where(r => !EF.Functions.JsonExists(r.DeveloperSpec!, "profile") ||
                    EF.Functions.JsonContains(r.DeveloperSpec!, """{"profile":null}"""))
                : source.Where(r => EF.Functions.JsonContains(r.DeveloperSpec!, json));
        }
        if (filters.DefinitionVersion is { Length: > 0 } definitionVersion)
        {
            var json = JsonSerializer.Serialize(new { definitionVersion });
            source = source.Where(r => EF.Functions.JsonContains(r.DeveloperSpec!, json));
        }
        return source;
    }

    private static IQueryable<PersistedDeveloperRow> SelectRows(IQueryable<AutomationExecution> source) =>
        source.Select(r => new PersistedDeveloperRow(r.Id, r.AutomationName, r.Status, r.DeveloperPhase, r.QueuedAt, r.StartedAt,
            r.FinishedAt, r.ExecutionDurationMs, r.Error, r.CancelRequested, r.TimeoutSeconds, r.DeveloperSpec!, r.DeveloperSummary));

    private static DeveloperRunRow Row(PersistedDeveloperRow r)
    {
        var summary = Parse<DevelopmentSummary>(r.Summary);
        var outcome = r.Status switch
        {
            RunStatus.Queued or RunStatus.Running => (DevelopmentOutcome?)null,
            RunStatus.Cancelled => DevelopmentOutcome.Cancelled,
            _ when r.Error == "Execution exceeded its timeout." => DevelopmentOutcome.TimedOut,
            RunStatus.Interrupted => DevelopmentOutcome.InfrastructureError,
            _ => summary?.Outcome ?? DevelopmentOutcome.InfrastructureError
        };
        return new(r.Id, r.Name, r.Status, r.Phase, r.QueuedAt, r.StartedAt, r.FinishedAt, r.ExecutionDurationMs, r.Error,
            r.CancelRequested, r.TimeoutSeconds, Parse<DevelopmentSpec>(r.Spec)!, summary, outcome);
    }

    private static T? Parse<T>(string? text) => text is null ? default : JsonSerializer.Deserialize<T>(text, DevelopmentCatalog.Json);

    private sealed record PersistedDeveloperRow(Guid Id, string Name, RunStatus Status, string? Phase, DateTimeOffset QueuedAt,
        DateTimeOffset? StartedAt, DateTimeOffset? FinishedAt, long? ExecutionDurationMs, string? Error, bool CancelRequested,
        int TimeoutSeconds, string Spec, string? Summary);
}
