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
        developer.MapGet("/catalog", async (DevelopmentCatalog catalog, ILocalModels models, CancellationToken ct) =>
        {
            var (suite, digest) = catalog.Load();
            return new
            {
                catalog.Enabled, Models = await models.List(ct),
                Repositories = catalog.Repositories.Select(repo => new { repo.Id, repo.Name }),
                BenchmarkAvailable = catalog.Repositories.Any(repo => repo.Id == suite.Repository),
                suite.Version, DefinitionDigest = digest, suite.Commit, suite.ContextLength, suite.Resources, suite.Tasks, suite.Profiles
            };
        });
        developer.MapPost("/runs", async (DevelopmentRequest input, DevelopmentService service, CancellationToken ct) =>
        {
            var ids = await service.Enqueue(input, ct);
            return Results.Accepted($"/api/developer/runs/{ids[0]}", new { ids });
        });
        developer.MapGet("/runs", (bool? benchmark, int? page, DeveloperQueries queries, CancellationToken ct) =>
            queries.History(benchmark ?? false, page ?? 1, ct));
        developer.MapGet("/runs/{id:guid}", async (Guid id, DeveloperQueries queries, CancellationToken ct) =>
            await queries.Detail(id, ct) is { } run ? Results.Ok(run) : Results.NotFound());
        developer.MapPost("/runs/{id:guid}/cancel", async (Guid id, OrionDb db, AutomationService service, CancellationToken ct) =>
            await db.Executions.AnyAsync(r => r.Id == id && r.Kind == TaskKind.LocalDevelopment, ct) &&
            await service.Cancel(id, ct) ? Results.Accepted() : Results.Conflict());
        developer.MapPost("/batches/{id:guid}/cancel", async (Guid id, DevelopmentService service, CancellationToken ct) =>
            await service.CancelBatch(id, ct) > 0 ? Results.Accepted() : Results.Conflict());
        developer.MapPost("/runs/{id:guid}/review", async (Guid id, ReviewRequest input, DevelopmentService service, CancellationToken ct) =>
            await service.Review(id, input, ct) ? Results.NoContent() : Results.Conflict());
        developer.MapGet("/compare", (DeveloperQueries queries, CancellationToken ct) => queries.Compare(ct));
    }
}

public sealed record DeveloperRunRow(Guid Id, string Name, RunStatus Status, string? Phase, DateTimeOffset QueuedAt,
    DateTimeOffset? StartedAt, DateTimeOffset? FinishedAt, long? ExecutionDurationMs, string? Error,
    bool CancelRequested, int TimeoutSeconds, DevelopmentSpec Spec, DevelopmentSummary? Summary, DevelopmentOutcome? Outcome);

public sealed class DeveloperQueries(OrionDb db)
{
    public async Task<object> History(bool benchmark, int page, CancellationToken ct)
    {
        const int size = 20;
        page = Math.Clamp(page, 1, 100_000);
        var source = db.Executions.AsNoTracking().Where(r => r.Kind == TaskKind.LocalDevelopment && (r.BenchmarkId != null) == benchmark);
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

    public async Task<object> Compare(CancellationToken ct)
    {
        var rows = await SelectRows(db.Executions.AsNoTracking().Where(r => r.BenchmarkId != null && r.FinishedAt != null))
            .ToArrayAsync(ct);
        var attempts = rows.Select(Row).Where(r => r.Summary is not null && r.Spec.Benchmark is not null).ToArray();
        return attempts.GroupBy(ComparisonKey).Select(group =>
        {
            var first = group.First();
            return new
            {
                Key = group.Key, first.Spec.Benchmark!.Id, first.Spec.Benchmark.Name, first.Spec.DefinitionVersion,
                first.Spec.DefinitionDigest, first.Spec.Commit, first.Spec.Images, Agent = first.Summary!.Agent ?? first.Spec.Agent,
                first.Spec.Profile, first.Spec.Inference.ContextLength, first.Spec.Inference.OutputTokens, first.Spec.Limits.Turns,
                first.Summary!.ActualContextLength, first.Summary.Gpu, first.Summary.OllamaVersion, first.TimeoutSeconds,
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
            r.Spec.Profile, r.Spec.Inference, r.Spec.Limits, r.TimeoutSeconds, r.Spec.Verification, r.Summary!.ActualContextLength, r.Summary.Gpu,
            r.Summary.GpuTotalMiB, r.Summary.OllamaVersion, r.Summary.ProcessorArchitecture, r.Summary.LogicalProcessors, r.Summary.HostMemoryBytes
        })));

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
