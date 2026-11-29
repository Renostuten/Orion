using Orion.Domain;

namespace Orion.Application;

public sealed record ProviderProgress(string? Message = null, string? RemoteId = null, string? Phase = null,
    string? Result = null, string? Summary = null, bool CancelQueuedDevelopmentBatch = false);
public sealed record ProviderResult(string Output, string? Model = null, string? Usage = null, bool Successful = true, string? Error = null);
public sealed class DevelopmentFailure(string message) : Exception(message);

public interface IExecutionProvider
{
    bool Handles(TaskKind kind);
    Task<ProviderResult> Run(AutomationExecution run, Func<Task> admit, Func<ProviderProgress, Task> progress, CancellationToken ct);
    Task<bool> Stop(AutomationExecution run, CancellationToken ct);
    Task RecoverArtifacts(AutomationExecution run, Func<ProviderProgress, Task> progress, CancellationToken ct) =>
        Task.CompletedTask;
}

public sealed class HermesExecutionProvider(IHermes hermes) : IExecutionProvider
{
    public bool Handles(TaskKind kind) => kind is TaskKind.Report or TaskKind.GitHubActivity;

    public async Task<ProviderResult> Run(AutomationExecution run, Func<Task> admit,
        Func<ProviderProgress, Task> progress, CancellationToken ct)
    {
        var result = await hermes.Run(BuildTask(run), admit,
            p => progress(new(p.Message, p.RunId)), ct);
        return new(result.Output, result.Model, result.Usage);
    }

    public async Task<bool> Stop(AutomationExecution run, CancellationToken ct)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(8));
        return await hermes.Stop(run.RemoteRunId, run.AdmissionAt!.Value, deadline.Token);
    }

    public static HermesTask BuildTask(AutomationExecution run)
    {
        var text = run.Instructions + "\n\nOnly produce a report. Do not perform external writes.";
        if (run.Trigger == Trigger.Event)
            text += $"\nTrigger metadata: source {run.EventSource}, type {run.EventType}.";
        if (run.Kind != TaskKind.GitHubActivity)
            return new(text, null);
        var (start, end) = OrionTime.ReportPeriod(run.ScheduledFor ?? run.QueuedAt, run.Trigger == Trigger.Scheduled);
        return new(text + $"\nFor this execution use {start:yyyy-MM-dd} through {end:yyyy-MM-dd} (Australia/Sydney) as the reporting period. Use the GitHub activity tool as the data source.", start);
    }
}
