namespace Orion.Application;

public record HermesTask(string Input, DateOnly? ReportMonth);
public record HermesResult(string Output, string? Model, string? Usage);
public record HermesProgress(string? RunId, string? Message);
public record HermesHealth(bool Connected, bool Restricted, string Detail);
public sealed class HermesFailure(string message, bool retryable = false, bool settled = false) : Exception(message)
{
    public bool Retryable { get; } = retryable;
    public bool Settled { get; } = settled;
}

public interface IHermes
{
    Task<HermesHealth> Probe(CancellationToken ct);
    Task<HermesResult> Run(HermesTask task, Func<Task> admitting, Func<HermesProgress, Task> progress, CancellationToken ct);
    Task<bool> Stop(string? runId, DateTimeOffset admissionAt, CancellationToken ct);
}
