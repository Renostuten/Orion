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

public sealed class ExecutionWorker(IServiceScopeFactory scopes, IEnumerable<IExecutionProvider> providers, IUpdates updates,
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
                state.Status = "Paused · previous execution unsettled";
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
        var pending = await db.Executions.AsNoTracking().Where(r => r.RemoteUnsettled)
            .OrderBy(r => r.AdmissionAt).ToArrayAsync(ct);
        foreach (var run in pending)
        {
            var provider = Provider(run);
            await provider.RecoverArtifacts(run, progress => PersistProgress(run.Id, progress), ct);
            if (!await Stop(provider, run, ct))
                return false;
            await Change(run.Id, (r, service) =>
            {
                r.SettleRemote();
                service.Log(r.Id, "The execution provider confirmed the previous run has ended.");
            }, ct);
        }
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
        var provider = Provider(run);
        try
        {
            var result = await provider.Run(run, () => Change(run.Id, (r, _) =>
            {
                if (r.CancelRequested)
                    throw new OperationCanceledException();
                r.BeginAdmission(clock.GetUtcNow());
                run.BeginAdmission(r.AdmissionAt!.Value);
            }, deadline.Token), progress => Change(run.Id, (r, service) =>
            {
                if (progress.RemoteId is { } id)
                {
                    r.RecordRemote(id);
                    run.RecordRemote(id);
                }
                if (progress.Message is { } message)
                    service.Log(r.Id, message);
                if (r.Kind == TaskKind.LocalDevelopment)
                    r.RecordDevelopment(progress.Phase, progress.Result, progress.Summary);
            }, CancellationToken.None, progress.CancelQueuedDevelopmentBatch), deadline.Token);
            if (run.Kind == TaskKind.LocalDevelopment)
                deadline.Token.ThrowIfCancellationRequested();
            await Change(run.Id, (r, service) =>
            {
                r.SettleRemote();
                if (r.CancelRequested && r.Kind == TaskKind.LocalDevelopment)
                    r.Finish(RunStatus.Cancelled, clock.GetUtcNow(), "Execution cancelled.");
                else if (result.Successful)
                    r.Complete(clock.GetUtcNow(), result.Output, result.Model, result.Usage);
                else
                    r.Finish(RunStatus.Failed, clock.GetUtcNow(), result.Error);
                service.Log(r.Id, result.Error ?? $"Execution {r.Status.ToString().ToLowerInvariant()}.");
            }, CancellationToken.None);
        }
        catch (Exception ex)
        {
            var settled = !run.RemoteUnsettled || ex is HermesFailure { Settled: true } || await Stop(provider, run, CancellationToken.None);
            await Change(run.Id, (r, service) =>
            {
                if (settled)
                    r.SettleRemote();
                var message = ex switch
                {
                    OperationCanceledException when host.IsCancellationRequested => "ORION shut down during execution.",
                    OperationCanceledException when r.CancelRequested => "Execution cancelled.",
                    OperationCanceledException when timeout.IsCancellationRequested => "Execution exceeded its timeout.",
                    OperationCanceledException => "Execution was interrupted after ORION lost access to its cancellation state.",
                    _ when r.Kind == TaskKind.LocalDevelopment && host.IsCancellationRequested => "ORION shut down during execution.",
                    _ when r.Kind == TaskKind.LocalDevelopment && r.CancelRequested => "Execution cancelled.",
                    _ when r.Kind == TaskKind.LocalDevelopment && timeout.IsCancellationRequested => "Execution exceeded its timeout.",
                    HermesFailure failure => failure.Message,
                    DevelopmentFailure failure => failure.Message,
                    _ => "The execution provider failed."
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
                    service.Log(r.Id, "Queue paused until the previous run is confirmed stopped.", "warn");
            }, CancellationToken.None);
        }
        finally
        {
            await deadline.CancelAsync();
            await monitor;
        }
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

    private IExecutionProvider Provider(AutomationExecution run) => providers.Single(p => p.Handles(run.Kind));

    private Task PersistProgress(Guid id, ProviderProgress progress) => Change(id, (r, service) =>
    {
        if (r.Kind == TaskKind.LocalDevelopment)
            r.RecordDevelopment(progress.Phase, progress.Result, progress.Summary);
        if (progress.Message is { } message)
            service.Log(id, message);
    }, CancellationToken.None);

    private async Task<bool> Stop(IExecutionProvider provider, AutomationExecution run, CancellationToken ct)
    {
        try { return await provider.Stop(run, ct); }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            logger.LogWarning("Execution settlement could not be confirmed ({ExceptionType}).", ex.GetType().Name);
            return false;
        }
    }

    private async Task Change(Guid id, Action<AutomationExecution, AutomationService> change, CancellationToken ct,
        bool cancelQueuedDevelopmentBatch = false)
    {
        using var scope = scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<OrionDb>();
        var service = scope.ServiceProvider.GetRequiredService<AutomationService>();
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await service.Lock(ct);
        var run = await db.Executions.SingleAsync(r => r.Id == id, ct);
        change(run, service);
        if (cancelQueuedDevelopmentBatch && run.Kind == TaskKind.LocalDevelopment && run.DeveloperBatchId is { } batch)
        {
            var queued = await db.Executions.Where(r => r.DeveloperBatchId == batch && r.Status == RunStatus.Queued).ToArrayAsync(ct);
            foreach (var pending in queued)
            {
                const string reason = "Hosted suite stopped after an inference provider usage or authentication error.";
                pending.Finish(RunStatus.Cancelled, clock.GetUtcNow(), reason);
                service.Log(pending.Id, reason, "warn");
            }
        }
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        await updates.Changed();
    }
}
