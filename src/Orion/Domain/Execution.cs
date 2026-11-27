namespace Orion.Domain;

public sealed class AutomationExecution
{
    public Guid Id { get; init; } = Guid.NewGuid();
    public Guid? AutomationId { get; init; }
    public Guid? IncomingEventId { get; init; }
    public string AutomationName { get; init; } = "";
    public string Instructions { get; init; } = "";
    public TaskKind Kind { get; init; }
    public Trigger Trigger { get; init; }
    public string? EventSource { get; init; }
    public string? EventType { get; init; }
    public DateTimeOffset? ScheduledFor { get; init; }
    public RunStatus Status { get; private set; } = RunStatus.Queued;
    public DateTimeOffset QueuedAt { get; init; }
    public DateTimeOffset AvailableAt { get; private set; }
    public DateTimeOffset? StartedAt { get; private set; }
    public DateTimeOffset? FinishedAt { get; private set; }
    public long? QueueDurationMs { get; private set; }
    public long? ExecutionDurationMs { get; private set; }
    public int Attempt { get; private set; }
    public int MaxRetries { get; init; }
    public int TimeoutSeconds { get; init; }
    public string? Response { get; private set; }
    public string? Error { get; private set; }
    public string? Model { get; private set; }
    public string? Usage { get; private set; }
    public string? RemoteRunId { get; private set; }
    public DateTimeOffset? AdmissionAt { get; private set; }
    public bool RemoteUnsettled { get; private set; }
    public bool CancelRequested { get; private set; }
    public string? DeveloperSpec { get; init; }
    public string? DeveloperResult { get; private set; }
    public string? DeveloperSummary { get; private set; }
    public string? DeveloperPhase { get; private set; }
    public string? BenchmarkId { get; init; }
    public Guid? DeveloperBatchId { get; init; }

    public static AutomationExecution Develop(string name, string instructions, string spec, int timeoutSeconds, DateTimeOffset now,
        string? benchmarkId = null, Guid? batchId = null) => new()
    {
        AutomationName = name, Instructions = instructions, Kind = TaskKind.LocalDevelopment, Trigger = Trigger.Manual,
        DeveloperSpec = spec, DeveloperPhase = "Queued", QueuedAt = now, AvailableAt = now, TimeoutSeconds = timeoutSeconds,
        BenchmarkId = benchmarkId, DeveloperBatchId = batchId
    };

    public void RecordDevelopment(string? phase, string? result, string? summary)
    {
        if (phase is not null)
            DeveloperPhase = phase;
        if (result is not null)
            DeveloperResult = result;
        if (summary is not null)
            DeveloperSummary = summary;
    }

    public static AutomationExecution Enqueue(Automation a, Trigger trigger, DateTimeOffset now,
        DateTimeOffset? due = null, IncomingEvent? incoming = null) => new()
    {
        AutomationId = a.Id, AutomationName = a.Name, Instructions = a.Instructions, Kind = a.Kind,
        Trigger = trigger, ScheduledFor = due, IncomingEventId = incoming?.Id,
        EventSource = incoming?.Source, EventType = incoming?.Type, TimeoutSeconds = a.TimeoutSeconds,
        MaxRetries = a.MaxRetries, QueuedAt = now, AvailableAt = now
    };

    public void Start(DateTimeOffset now)
    {
        Require(RunStatus.Queued);
        Attempt++;
        Status = RunStatus.Running;
        StartedAt = now;
        QueueDurationMs ??= (long)(now - QueuedAt).TotalMilliseconds;
        Error = null;
    }

    public void BeginAdmission(DateTimeOffset now)
    {
        Require(RunStatus.Running);
        AdmissionAt = now;
        RemoteUnsettled = true;
    }

    public void RecordRemote(string id)
    {
        Require(RunStatus.Running);
        RemoteRunId = id;
    }

    public void SettleRemote() => RemoteUnsettled = false;

    public void RequestCancellation(DateTimeOffset now)
    {
        if (Status == RunStatus.Queued)
            Finish(RunStatus.Cancelled, now);
        else
            CancelRequested = true;
    }

    public bool Retry(DateTimeOffset now, string reason)
    {
        Require(RunStatus.Running);
        if (RemoteUnsettled || Attempt > MaxRetries || CancelRequested)
            return false;
        RecordDuration(now);
        Status = RunStatus.Queued;
        AvailableAt = now.AddSeconds(5 * Math.Pow(2, Attempt - 1));
        StartedAt = null;
        AdmissionAt = null;
        RemoteRunId = null;
        Error = reason;
        return true;
    }

    public void Complete(DateTimeOffset now, string response, string? model, string? usage)
    {
        Finish(RunStatus.Completed, now);
        Response = response;
        Model = model;
        Usage = usage;
    }

    public void Finish(RunStatus status, DateTimeOffset now, string? error = null)
    {
        if (status is RunStatus.Queued or RunStatus.Running ||
            Status != RunStatus.Running && !(Status == RunStatus.Queued && status == RunStatus.Cancelled))
            throw new InvalidOperationException("Invalid execution transition.");
        RecordDuration(now);
        Status = status;
        Error = error;
        FinishedAt = now;
        if (Kind == TaskKind.LocalDevelopment)
            DeveloperPhase = status.ToString();
    }

    private void RecordDuration(DateTimeOffset now)
    {
        if (StartedAt is { } start)
            ExecutionDurationMs = (ExecutionDurationMs ?? 0) + (long)(now - start).TotalMilliseconds;
    }

    private void Require(RunStatus status)
    {
        if (Status != status)
            throw new InvalidOperationException("Invalid execution transition.");
    }
}

public sealed class ExecutionLog
{
    public long Id { get; init; }
    public Guid ExecutionId { get; init; }
    public DateTimeOffset Timestamp { get; init; }
    public string Level { get; init; } = "info";
    public string Message { get; init; } = "";
}
