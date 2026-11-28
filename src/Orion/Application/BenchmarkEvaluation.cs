using System.Text.Json.Serialization;

namespace Orion.Application;

public enum DevelopmentOutcome { Passed, PartiallyPassed, Failed, TimedOut, Cancelled, InfrastructureError, ManualReviewRequired }
[JsonConverter(typeof(JsonStringEnumConverter<CodingTermination>))]
public enum CodingTermination { Completed, TurnBudgetExhausted, NoProgress, ModelError, InfrastructureError, Interrupted }
public sealed record WorkspaceChanges(string[] Files, string[] Prohibited, string Diff, bool DiffTruncated,
    string[]? RemovedTestLines = null);
public sealed record VerificationCheck(string Name, bool Passed, int? ExitCode, string Output);
public sealed record FunctionalChecks(VerificationCheck[] Checks);
public sealed record DevelopmentReview(DevelopmentOutcome Outcome, string Notes, DateTimeOffset Timestamp);
public sealed record DevelopmentResult(DevelopmentOutcome? Outcome = null, string? Output = null, WorkspaceChanges? Changes = null,
    VerificationCheck[]? Checks = null, long? InputTokens = null, long? OutputTokens = null, long? TotalTokens = null,
    double? TokensPerSecond = null, long? PeakVramMiB = null, long? PeakSandboxMemoryBytes = null,
    string? Gpu = null, int? GpuTotalMiB = null, string? OllamaVersion = null, int? ActualContextLength = null,
    string? ProcessorArchitecture = null, int? LogicalProcessors = null, long? HostMemoryBytes = null,
    string? ReviewReason = null, DevelopmentReview? Review = null, string? Agent = null,
    CodingTermination? CodingTermination = null, string? VerificationSkippedReason = null);
public sealed record DevelopmentSummary(DevelopmentOutcome? Outcome, int? Files, long? TotalTokens,
    int ChecksPassed, int ChecksTotal, long? PeakVramMiB, long? PeakSandboxMemoryBytes, string? Gpu,
    int? GpuTotalMiB, string? OllamaVersion, int? ActualContextLength, string? ProcessorArchitecture,
    int? LogicalProcessors, long? HostMemoryBytes, string? Agent = null)
{
    public static DevelopmentSummary From(DevelopmentResult r) => new(r.Review?.Outcome ?? r.Outcome, r.Changes?.Files.Length, r.TotalTokens,
        r.Checks?.Count(c => c.Passed) ?? 0, r.Checks?.Length ?? 0, r.PeakVramMiB, r.PeakSandboxMemoryBytes,
        r.Gpu, r.GpuTotalMiB, r.OllamaVersion, r.ActualContextLength, r.ProcessorArchitecture, r.LogicalProcessors, r.HostMemoryBytes, r.Agent);
}

public static class BenchmarkEvaluation
{
    public static string[] Prohibited(BenchmarkTask? task, WorkspaceChanges changes) => changes.Prohibited
        .Concat(changes.Files.Where(path => task is null ? false : !IsAllowed(task.Id, path)))
        .Concat(task?.Id == "B01" ? changes.RemovedTestLines ?? [] : [])
        .Distinct(StringComparer.Ordinal).ToArray();

    public static (DevelopmentOutcome Outcome, string? Reason) Evaluate(BenchmarkTask? task,
        WorkspaceChanges changes, IReadOnlyList<VerificationCheck> checks, CodingTermination termination, bool readOnly = false)
    {
        readOnly = task is null && readOnly;
        if (Prohibited(task, changes).Length > 0)
            return (DevelopmentOutcome.Failed, "The submission contains prohibited changes.");
        if (readOnly && changes.Files.Length != 0)
            return (DevelopmentOutcome.Failed, "The read-only task changed the workspace.");
        if (!readOnly && changes.Files.Length == 0)
            return (DevelopmentOutcome.Failed, "The agent produced no source changes.");
        if (checks.Any(c => !c.Passed && c.Name is "backend-build" or "baseline-tests" or "candidate-tests" or "frontend-build"))
            return (DevelopmentOutcome.Failed, "A build or regression test failed.");
        if (termination != CodingTermination.Completed)
            return (readOnly ? DevelopmentOutcome.Failed : DevelopmentOutcome.PartiallyPassed, termination switch
            {
                CodingTermination.TurnBudgetExhausted => "The coding agent exhausted its turn budget.",
                CodingTermination.NoProgress => "The coding agent stopped after repeated turns without progress.",
                CodingTermination.ModelError => "Ollama could not complete a coding turn.",
                _ => "The coding agent did not complete."
            });
        if (checks.Any(c => !c.Passed))
            return (DevelopmentOutcome.PartiallyPassed, "The independent acceptance checks passed in part.");
        if (readOnly)
            return (DevelopmentOutcome.ManualReviewRequired, "Review the agent's findings against the development instructions.");
        if (checks.Count == 0)
            return (DevelopmentOutcome.ManualReviewRequired, "This repository has no configured automated verification.");
        if (task is null)
            return (DevelopmentOutcome.ManualReviewRequired, "Builds and tests passed. Review the patch against the development instructions.");
        if (task.Id == "B01")
            return (DevelopmentOutcome.Passed, null);
        return (DevelopmentOutcome.ManualReviewRequired, task.Id switch
        {
            "B02" or "B03" => "API checks passed. Verify the Activity controls and the submitted regression tests.",
            "B04" => "Analytics checks passed. Verify the historical chart and calculation tests.",
            "B05" => "Delivery checks passed. Review delivery failure handling, deduplication and in-app behavior.",
            "B06" => "Retention checks passed. Review the batch bound, cutoff tests and cleanup logging.",
            _ => "Review the remaining acceptance criteria."
        });
    }

    private static bool IsAllowed(string benchmark, string path)
    {
        if (path.StartsWith("tests/Orion.Tests/", StringComparison.Ordinal))
            return path.EndsWith(".cs", StringComparison.Ordinal);
        if (benchmark == "B01")
            return false;
        return path.StartsWith("src/Orion/", StringComparison.Ordinal) && path.EndsWith(".cs", StringComparison.Ordinal) ||
               path.StartsWith("web/src/", StringComparison.Ordinal) && Path.GetExtension(path) is ".ts" or ".tsx" or ".css";
    }
}
