using Microsoft.EntityFrameworkCore;
using Npgsql;
using Orion.Application;
using Orion.Domain;
using Orion.Infrastructure;

namespace Orion.Worker;

public sealed class WorkerState(TimeProvider clock)
{
    public DateTimeOffset StartedAt { get; } = clock.GetUtcNow();
    public volatile string Status = "Starting";
}

public sealed class ExecutionWorker(IServiceScopeFactory scopes, IHermes hermes, IUpdates updates,
    TimeProvider clock, WorkerState state, IConfiguration config, ILogger<ExecutionWorker> logger) : BackgroundService
{
    protected override Task ExecuteAsync(CancellationToken stoppingToken) =>
        Task.WhenAll(Scheduler(stoppingToken), ProcessQueue(stoppingToken));

    private Task Scheduler(CancellationToken ct) => Loop(async () =>
    {
        using var scope = scopes.CreateScope();
        await scope.ServiceProvider.GetRequiredService<AutomationService>().Schedule(ct);
    }, ct, affectsState: false);

    private Task ProcessQueue(CancellationToken ct) => Loop(async () =>
    {
        var connectionString = new NpgsqlConnectionStringBuilder(config.GetConnectionString("Orion")) { Pooling = false };
        await using var lease = new NpgsqlConnection(connectionString.ConnectionString);
        await lease.OpenAsync(ct);
        await using var command = new NpgsqlCommand("SELECT pg_try_advisory_lock(81427, 2)", lease);
        if (await command.ExecuteScalarAsync(ct) is not true)
        {
            state.Status = "Standby";
            return;
        }

        await Recover(ct);
        while (!ct.IsCancellationRequested)
        {
            await using var ping = new NpgsqlCommand("SELECT 1", lease);
            await ping.ExecuteScalarAsync(ct);
            if (!await CheckRemote(ct))
            {
                state.Status = "Paused · previous Hermes run unsettled";
                await Task.Delay(TimeSpan.FromSeconds(5), ct);
                continue;
            }
            state.Status = "Ready";
            if (await Claim(ct) is { } run)
            {
                state.Status = "Executing";
                await Execute(run, ct);
            }
            else
                await Task.Delay(TimeSpan.FromSeconds(2), ct);
        }
    }, ct, affectsState: true);

    private async Task Loop(Func<Task> work, CancellationToken ct, bool affectsState)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await work();
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
            catch (Exception ex)
            {
                if (affectsState)
                    state.Status = "Database or worker unavailable";
                logger.LogWarning("ORION background step failed ({ExceptionType}).", ex.GetType().Name);
            }
            try { await Task.Delay(TimeSpan.FromSeconds(2), ct); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
        }
    }

    private async Task Recover(CancellationToken ct)
    {
        using var scope = scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<OrionDb>();
        var service = scope.ServiceProvider.GetRequiredService<AutomationService>();
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await service.Lock(ct);
        var running = await db.Executions.Where(r => r.Status == RunStatus.Running).ToListAsync(ct);
        foreach (var run in running)
        {
            run.Finish(RunStatus.Interrupted, clock.GetUtcNow(), "ORION restarted during execution.");
            service.Log(run.Id, "Interrupted execution recovered without replay.", "warn");
        }
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        if (running.Count > 0)
            await updates.Changed();
    }

    private async Task<bool> CheckRemote(CancellationToken ct)
    {
        using var scope = scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<OrionDb>();
        var pending = await db.Executions.AsNoTracking().FirstOrDefaultAsync(r => r.RemoteUnsettled, ct);
        if (pending is null)
            return true;
        if (!await Stop(pending, ct))
            return false;
        await Change(pending.Id, (r, service) =>
        {
            r.SettleRemote();
            service.Log(r.Id, "Hermes confirmed the previous run has ended.");
        }, ct);
        return true;
    }

    private async Task<AutomationExecution?> Claim(CancellationToken ct)
    {
        using var scope = scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<OrionDb>();
        var service = scope.ServiceProvider.GetRequiredService<AutomationService>();
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await service.Lock(ct);
        var now = clock.GetUtcNow();
        var run = await db.Executions.Where(r => r.Status == RunStatus.Queued && r.AvailableAt <= now)
            .OrderBy(r => r.AvailableAt).ThenBy(r => r.QueuedAt).ThenBy(r => r.Id).FirstOrDefaultAsync(ct);
        if (run is null)
            return null;
        run.Start(now);
        service.Log(run.Id, $"Started attempt {run.Attempt}.");
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        await updates.Changed();
        return run;
    }

    private async Task Execute(AutomationExecution run, CancellationToken host)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(host);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(run.TimeoutSeconds));
        using var registration = timeout.Token.Register(deadline.Cancel);
        var monitor = WatchCancellation(run.Id, deadline);
        try
        {
            var task = BuildTask(run);
            var result = await hermes.Run(task, () => Change(run.Id, (r, _) =>
            {
                if (r.CancelRequested)
                    throw new OperationCanceledException();
                r.BeginAdmission(clock.GetUtcNow());
                run.BeginAdmission(r.AdmissionAt!.Value);
            }, deadline.Token), progress => Change(run.Id, (r, service) =>
            {
                if (progress.RunId is { } id)
                {
                    r.RecordRemote(id);
                    run.RecordRemote(id);
                }
                if (progress.Message is { } message)
                    service.Log(r.Id, message);
            }, CancellationToken.None), deadline.Token);
            await Change(run.Id, (r, service) =>
            {
                r.SettleRemote();
                r.Complete(clock.GetUtcNow(), result.Output, result.Model, result.Usage);
                service.Log(r.Id, "Execution completed.");
            }, CancellationToken.None);
        }
        catch (Exception ex)
        {
            var settled = !run.RemoteUnsettled || ex is HermesFailure { Settled: true } || await Stop(run, CancellationToken.None);
            await Change(run.Id, (r, service) =>
            {
                if (settled)
                    r.SettleRemote();
                var message = ex switch
                {
                    HermesFailure failure => failure.Message,
                    OperationCanceledException when host.IsCancellationRequested => "ORION shut down during execution.",
                    OperationCanceledException when r.CancelRequested => "Execution cancelled.",
                    OperationCanceledException when timeout.IsCancellationRequested => "Execution exceeded its timeout.",
                    OperationCanceledException => "Execution was interrupted after ORION lost access to its cancellation state.",
                    _ => "The Hermes connection or execution failed."
                };
                var now = clock.GetUtcNow();
                if (!host.IsCancellationRequested && ex is HermesFailure { Retryable: true } && r.Retry(now, message))
                {
                    service.Log(r.Id, message + " Retry queued.", "warn");
                    return;
                }
                var status = host.IsCancellationRequested ? RunStatus.Interrupted :
                    r.CancelRequested && settled ? RunStatus.Cancelled :
                    !settled || ex is OperationCanceledException && !timeout.IsCancellationRequested ? RunStatus.Interrupted : RunStatus.Failed;
                r.Finish(status, now, message);
                service.Log(r.Id, message, "warn");
                if (!settled)
                    service.Log(r.Id, "Queue paused until the previous Hermes run is confirmed stopped.", "warn");
            }, CancellationToken.None);
        }
        finally
        {
            await deadline.CancelAsync();
            await monitor;
        }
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

    private async Task WatchCancellation(Guid id, CancellationTokenSource deadline)
    {
        try
        {
            while (!deadline.IsCancellationRequested)
            {
                await Task.Delay(TimeSpan.FromSeconds(1), deadline.Token);
                using var scope = scopes.CreateScope();
                var db = scope.ServiceProvider.GetRequiredService<OrionDb>();
                if (await db.Executions.AnyAsync(r => r.Id == id && r.CancelRequested, deadline.Token))
                    await deadline.CancelAsync();
            }
        }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested) { }
        catch (Exception ex)
        {
            logger.LogWarning("The execution cancellation check failed ({ExceptionType}).", ex.GetType().Name);
            await deadline.CancelAsync();
        }
    }

    private async Task<bool> Stop(AutomationExecution run, CancellationToken ct)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(8));
        return await hermes.Stop(run.RemoteRunId, run.AdmissionAt!.Value, deadline.Token);
    }

    private async Task Change(Guid id, Action<AutomationExecution, AutomationService> change, CancellationToken ct)
    {
        using var scope = scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<OrionDb>();
        var service = scope.ServiceProvider.GetRequiredService<AutomationService>();
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await service.Lock(ct);
        var run = await db.Executions.SingleAsync(r => r.Id == id, ct);
        change(run, service);
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        await updates.Changed();
    }
}
