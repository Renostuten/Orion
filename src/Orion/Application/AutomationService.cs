using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Orion.Domain;
using Orion.Infrastructure;

namespace Orion.Application;

public interface IUpdates
{
    Task Changed();
}

public record EventReceipt(Guid Id, bool Duplicate, Guid[] ExecutionIds);

public sealed class AutomationService(OrionDb db, TimeProvider clock, IUpdates updates)
{
    public static readonly Guid GitHubId = Guid.Parse("a3284f5e-ee8c-491a-aac1-3db2cb4de3b0");
    private static readonly Guid TestId = Guid.Parse("12493758-983e-4a55-ac91-59177345d279");

    public async Task Seed(CancellationToken ct)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await Lock(ct);
        var now = clock.GetUtcNow();
        await AddSeed(GitHubId, TaskKind.GitHubActivity, new(
            "GitHub Activity Monitor", "A monthly report on your GitHub commits and recent activity.",
            "Check my GitHub activity for the current calendar month using the authenticated GitHub CLI. Determine how many commits I have made across accessible repositories. If no commits are found, identify the most recent commit date where possible. Summarise the findings and provide brief constructive encouragement if appropriate but do not lable this as encouragement but conclusion instead. Explain any limitations in the available GitHub activity data. Do not modify repositories.",
            Trigger.Scheduled, "0 9 1 * *", null, null, true, 600, 2));
        await AddSeed(TestId, TaskKind.Report, new(
            "Local Event Check", "Confirms that a local test event can queue a Hermes run.",
            "Write a brief confirmation that the ORION local test event reached Hermes and was processed. Use only the trigger metadata. No tools are needed.",
            Trigger.Event, null, "orion.local", "test", true, 180, 1));
        await Commit(ct);

        async Task AddSeed(Guid id, TaskKind kind, AutomationInput input)
        {
            if (await db.Automations.AnyAsync(a => a.Id == id, ct))
                return;
            var automation = new Automation { Id = id, Kind = kind, CreatedAt = now };
            automation.Apply(input, now);
            db.Automations.Add(automation);
        }
    }

    public async Task<Automation?> Save(Guid? id, AutomationInput input, CancellationToken ct)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await Lock(ct);
        var now = clock.GetUtcNow();
        var automation = id is { } key ? await db.Automations.FindAsync([key], ct) : new Automation { CreatedAt = now };
        if (automation is null)
            return null;
        automation.Apply(input, now);
        if (id is null)
            db.Automations.Add(automation);
        await Commit(ct);
        await updates.Changed();
        return automation;
    }

    public async Task<AutomationExecution?> Manual(Guid id, CancellationToken ct)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await Lock(ct);
        var automation = await db.Automations.FindAsync([id], ct);
        if (automation is null)
            return null;
        if (!automation.Enabled)
            throw new ValidationFailure("Enable the automation before running it.");
        var run = AutomationExecution.Enqueue(automation, Trigger.Manual, clock.GetUtcNow());
        db.Executions.Add(run);
        Log(run.Id, "Queued manually.");
        await Commit(ct);
        await updates.Changed();
        return run;
    }

    public async Task<EventReceipt> Ingest(EventInput input, CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        var incoming = IncomingEvent.Create(input, now);
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await Lock(ct);
        var previous = await db.Events.AsNoTracking().SingleOrDefaultAsync(e =>
            e.Source == incoming.Source && e.Type == incoming.Type && e.ExternalId == incoming.ExternalId, ct);
        if (previous is not null)
        {
            var linked = await db.Executions.Where(e => e.IncomingEventId == previous.Id).Select(e => e.Id).ToArrayAsync(ct);
            await Commit(ct);
            return new(previous.Id, true, linked);
        }

        var matches = await db.Automations.Where(a => a.Enabled && a.Trigger == Trigger.Event &&
            a.EventSource == incoming.Source && a.EventType == incoming.Type).ToListAsync(ct);
        var runs = matches.Select(a => AutomationExecution.Enqueue(a, Trigger.Event, now, incoming: incoming)).ToArray();
        db.Events.Add(incoming);
        db.Executions.AddRange(runs);
        foreach (var run in runs)
            Log(run.Id, "Queued by a matching event.");
        await Commit(ct);
        await updates.Changed();
        return new(incoming.Id, false, runs.Select(r => r.Id).ToArray());
    }

    public Task<EventReceipt> TestEvent(CancellationToken ct) =>
        Ingest(new("orion.local", "test", Guid.NewGuid().ToString("N"),
            JsonSerializer.SerializeToElement(new { check = "event delivery" }), clock.GetUtcNow()), ct);

    public async Task Schedule(CancellationToken ct)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await Lock(ct);
        var now = clock.GetUtcNow();
        var due = await db.Automations.Where(a => a.Enabled && a.NextRunAt <= now)
            .OrderBy(a => a.NextRunAt).Take(100).ToListAsync(ct);
        foreach (var automation in due)
        {
            var run = AutomationExecution.Enqueue(automation, Trigger.Scheduled, now, automation.NextRunAt);
            db.Executions.Add(run);
            Log(run.Id, "Queued by the scheduler.");
            automation.Advance(now);
        }
        await Commit(ct);
        if (due.Count > 0)
            await updates.Changed();
    }

    public async Task<bool> Cancel(Guid id, CancellationToken ct)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await Lock(ct);
        var run = await db.Executions.FindAsync([id], ct);
        if (run?.Status is not (RunStatus.Queued or RunStatus.Running))
            return false;
        run.RequestCancellation(clock.GetUtcNow());
        Log(id, "Cancellation requested.");
        await Commit(ct);
        await updates.Changed();
        return true;
    }

    public void Log(Guid id, string message, string level = "info") =>
        db.Logs.Add(new() { ExecutionId = id, Timestamp = clock.GetUtcNow(), Message = message, Level = level });

    public Task Lock(CancellationToken ct) =>
        db.Database.ExecuteSqlRawAsync("SELECT pg_advisory_xact_lock(81427, 1)", ct);

    private async Task Commit(CancellationToken ct)
    {
        await db.SaveChangesAsync(ct);
        await db.Database.CurrentTransaction!.CommitAsync(ct);
    }
}
