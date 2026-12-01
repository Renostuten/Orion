using System.Text.Json.Serialization;

namespace Orion.Application;

public enum DevelopmentOutcome { Passed, PartiallyPassed, Failed, TimedOut, Cancelled, InfrastructureError, ManualReviewRequired }
[JsonConverter(typeof(JsonStringEnumConverter<CodingTermination>))]
public enum CodingTermination
{
    Completed, TurnBudgetExhausted, NoProgress, ModelError, InfrastructureError, Interrupted,
    ContextBudgetExhausted, CodingTimeBudgetExhausted, VerificationFailed, VerificationTimedOut, VerificationInvalidated,
    VerificationBudgetExhausted, ToolCallsRejected, ProviderRateLimited, ProviderAuthenticationFailed
}
public sealed record WorkspaceChanges(string[] Files, string[] Prohibited, string Diff, bool DiffTruncated,
    string[]? RemovedTestLines = null, string? SnapshotDigest = null);
public sealed record VerificationCheck(string Name, bool Passed, int? ExitCode, string Output);
public sealed record FunctionalChecks(VerificationCheck[] Checks);
public sealed record DevelopmentReview(DevelopmentOutcome Outcome, string Notes, DateTimeOffset Timestamp);
public sealed record CodingDiagnostics(int Turn, int RemainingTurns, int ReservedTurns, long? EstimatedPromptTokens = null,
    long? ReportedPromptTokens = null, double? ContextUtilization = null, int Compactions = 0, int OmittedRounds = 0,
    int GenerationLimitHits = 0, int ToolFailures = 0, int RepairAttempts = 0, int? MeasuredTurn = null,
    int RejectedToolBatches = 0);
public sealed record CodingVerification(int Attempt, string Status, VerificationCheck[] Checks);
public sealed record CodexDiagnostics(int ToolCalls = 0, int ToolFailures = 0, long? CachedInputTokens = null,
    long? ReasoningOutputTokens = null, long? ReportedContextWindow = null, string? ReportedModel = null,
    string? ReasoningEffort = null, string? ServiceTier = null, long? ElapsedMs = null, int TruncatedToolResponses = 0,
    CodexWorkspaceSample? Workspace = null, CodexActivity[]? Activity = null, int OmittedActivity = 0);
public sealed record CodexWorkspaceSample(int AfterToolCall, int? ChangedFiles, int UnchangedSamples);
public sealed record CodexActivity(int Sequence, long ElapsedMs, string Kind, string? Text = null, CodexToolActivity? Tool = null);
public sealed record CodexToolActivity(int Call, string Name, string? Command = null, string? Path = null,
    int? StartLine = null, int? EndLine = null, int RecentIdenticalCalls = 0, int? ExitCode = null,
    long? DurationMs = null, string? Stdout = null, string? Stderr = null, string? Failure = null,
    bool ResponseTruncated = false, bool PreviewTruncated = false);
public sealed record DevelopmentResult(DevelopmentOutcome? Outcome = null, string? Output = null, WorkspaceChanges? Changes = null,
    VerificationCheck[]? Checks = null, long? InputTokens = null, long? OutputTokens = null, long? TotalTokens = null,
    double? TokensPerSecond = null, long? PeakVramMiB = null, long? PeakSandboxMemoryBytes = null,
    string? Gpu = null, int? GpuTotalMiB = null, string? OllamaVersion = null, int? ActualContextLength = null,
    string? ProcessorArchitecture = null, int? LogicalProcessors = null, long? HostMemoryBytes = null,
    string? ReviewReason = null, DevelopmentReview? Review = null, string? Agent = null,
    CodingTermination? CodingTermination = null, string? VerificationSkippedReason = null,
    CodingDiagnostics? Coding = null, CodingVerification[]? CodingVerification = null, CodexDiagnostics? Codex = null);
public sealed record DevelopmentSummary(DevelopmentOutcome? Outcome, int? Files, long? TotalTokens,
    int ChecksPassed, int ChecksTotal, long? PeakVramMiB, long? PeakSandboxMemoryBytes, string? Gpu,
    int? GpuTotalMiB, string? OllamaVersion, int? ActualContextLength, string? ProcessorArchitecture,
    int? LogicalProcessors, long? HostMemoryBytes, string? Agent = null, string? VerificationSkippedReason = null,
    long? CodexContextWindow = null, string? CodexReasoningEffort = null, string? CodexServiceTier = null)
{
    public static DevelopmentSummary From(DevelopmentResult r) => new(r.Review?.Outcome ?? r.Outcome, r.Changes?.Files.Length, r.TotalTokens,
        r.Checks?.Count(c => c.Passed) ?? 0, r.Checks?.Length ?? 0, r.PeakVramMiB, r.PeakSandboxMemoryBytes,
        r.Gpu, r.GpuTotalMiB, r.OllamaVersion, r.ActualContextLength, r.ProcessorArchitecture, r.LogicalProcessors, r.HostMemoryBytes,
        r.Agent, r.VerificationSkippedReason, r.Codex?.ReportedContextWindow, r.Codex?.ReasoningEffort, r.Codex?.ServiceTier);
}

public static class BenchmarkEvaluation
{
    public static string[] Prohibited(BenchmarkTask? task, WorkspaceChanges changes) => changes.Prohibited
        .Concat(changes.Files.Where(path => task is null ? false : !IsAllowed(task.Id, path)))
        .Concat(task?.Id == "B01" ? changes.RemovedTestLines ?? [] : [])
        .Distinct(StringComparer.Ordinal).ToArray();

    public static string RejectionReason(BenchmarkTask? task, WorkspaceChanges changes)
    {
        var paths = Prohibited(task, changes);
        var listing = string.Join(", ", paths.Take(6).Select(path => path.Length <= 200 ? path : path[..200] + "…"));
        if (paths.Length > 6)
            listing += $", and {paths.Length - 6} more";
        var reason = changes.Prohibited.Length > 0 ? "Workspace capture flagged unsafe paths or filesystem entries." :
            task?.Id == "B01" ? "B01 permits C# test changes that preserve existing test lines." :
            "The benchmark permits changes only to eligible source and C# test files.";
        return $"{reason} Rejected paths include {listing}.";
    }

    public static (DevelopmentOutcome Outcome, string? Reason) Evaluate(BenchmarkTask? task,
        WorkspaceChanges changes, IReadOnlyList<VerificationCheck> checks, CodingTermination termination, bool readOnly = false)
    {
        const string toolRejection = "The coding agent repeatedly sent tool calls that failed validation.";
        readOnly = task is null && readOnly;
        if (Prohibited(task, changes).Length > 0)
            return (DevelopmentOutcome.Failed, RejectionReason(task, changes));
        if (termination is CodingTermination.ProviderRateLimited or CodingTermination.ProviderAuthenticationFailed)
            return (DevelopmentOutcome.Failed, termination == CodingTermination.ProviderRateLimited
                ? "The inference provider reported a usage or rate limit." : "Codex could not confirm authentication with the inference provider.");
        if (readOnly && changes.Files.Length != 0)
            return (DevelopmentOutcome.Failed, "The read-only task changed the workspace.");
        if (!readOnly && changes.Files.Length == 0)
            return (DevelopmentOutcome.Failed, termination == CodingTermination.ToolCallsRejected ? toolRejection : "The agent produced no source changes.");
        if (checks.Any(c => !c.Passed && c.Name is "backend-build" or "baseline-tests" or "candidate-tests" or "frontend-build"))
            return (DevelopmentOutcome.Failed, "A build or regression test failed.");
        if (termination == CodingTermination.VerificationFailed)
            return (DevelopmentOutcome.Failed, "The candidate still failed a build or regression test after the coding verification stage.");
        if (termination != CodingTermination.Completed)
            return (readOnly ? DevelopmentOutcome.Failed : DevelopmentOutcome.PartiallyPassed, termination switch
            {
                CodingTermination.TurnBudgetExhausted => "The coding agent exhausted its turn budget.",
                CodingTermination.ContextBudgetExhausted => "The prompt could not fit with the reserved generation budget.",
                CodingTermination.CodingTimeBudgetExhausted => "The coding stage reached its time budget.",
                CodingTermination.VerificationTimedOut => "Candidate verification reached its time budget.",
                CodingTermination.VerificationInvalidated => "The workspace changed after candidate verification.",
                CodingTermination.VerificationBudgetExhausted => "The latest workspace changes exceeded the candidate verification attempt budget.",
                CodingTermination.NoProgress => "The coding agent stopped after repeated turns without progress.",
                CodingTermination.ToolCallsRejected => toolRejection,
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
