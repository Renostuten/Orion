using System.Linq.Expressions;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Orion.Domain;
using Orion.Infrastructure;

namespace Orion.Api;

public sealed record RunRow(Guid Id, Guid AutomationId, string AutomationName, RunStatus Status,
    Trigger Trigger, string? EventSource, string? EventType, DateTimeOffset QueuedAt,
    DateTimeOffset? StartedAt, DateTimeOffset? FinishedAt, long? QueueDurationMs, long? ExecutionDurationMs,
    int RetryCount, DateTimeOffset? ScheduledFor);

public sealed class Queries(OrionDb db, TimeProvider clock)
{
    private static readonly Expression<Func<AutomationExecution, RunRow>> RunProjection = r => new RunRow(
        r.Id, r.AutomationId!.Value, r.AutomationName, r.Status, r.Trigger, r.EventSource, r.EventType, r.QueuedAt, r.StartedAt,
        r.FinishedAt, r.QueueDurationMs, r.ExecutionDurationMs, r.Attempt > 0 ? r.Attempt - 1 : 0, r.ScheduledFor);

    public async Task<object> History(int page, int size, string? search, RunStatus? status, Trigger? trigger, CancellationToken ct)
    {
        page = Math.Clamp(page, 1, 100000);
        size = Math.Clamp(size, 1, 100);
        var filtered = db.Executions.AsNoTracking().Where(r => r.AutomationId != null);
        if (status is { } state)
            filtered = filtered.Where(r => r.Status == state);
        if (trigger is { } source)
            filtered = filtered.Where(r => r.Trigger == source);
        if (!string.IsNullOrWhiteSpace(search))
        {
            var needle = search.Trim()[..Math.Min(search.Trim().Length, 120)].ToLowerInvariant();
            filtered = filtered.Where(r => r.AutomationName.ToLower().Contains(needle) ||
                (r.Response != null && r.Response.ToLower().Contains(needle)) ||
                (r.Error != null && r.Error.ToLower().Contains(needle)));
        }
        var total = await filtered.CountAsync(ct);
        var items = await filtered.OrderByDescending(r => r.QueuedAt).ThenByDescending(r => r.Id)
            .Skip((page - 1) * size).Take(size).Select(RunProjection).ToListAsync(ct);
        return new { page, size, total, items };
    }

    public async Task<object?> Detail(Guid id, CancellationToken ct)
    {
        var run = await db.Executions.AsNoTracking().Where(r => r.Id == id && r.AutomationId != null).Select(RunProjection).SingleOrDefaultAsync(ct);
        if (run is null)
            return null;
        var meta = await db.Executions.AsNoTracking().Where(r => r.Id == id).Select(r => new
        {
            r.Model, r.Error, r.Response, r.Usage, r.Attempt, r.IncomingEventId, r.CancelRequested
        }).SingleAsync(ct);
        var logs = await db.Logs.AsNoTracking().Where(l => l.ExecutionId == id).OrderBy(l => l.Id)
            .Select(l => new { l.Timestamp, l.Message, l.Level }).ToArrayAsync(ct);
        return new { run, meta.Model, meta.Error, meta.Response, usage = Parse(meta.Usage), meta.Attempt,
            meta.IncomingEventId, meta.CancelRequested, logs };
    }

    public Task<List<AutomationRow>> Automations(CancellationToken ct) => db.Automations.AsNoTracking()
        .OrderBy(a => a.Name).Select(a => new AutomationRow(a,
            db.Executions.Where(r => r.AutomationId == a.Id).OrderByDescending(r => r.QueuedAt)
                .ThenByDescending(r => r.Id).Select(r => (RunStatus?)r.Status).FirstOrDefault())).ToListAsync(ct);

    public async Task<object> Events(int page, CancellationToken ct)
    {
        const int size = 15;
        page = Math.Clamp(page, 1, 100000);
        var total = await db.Events.CountAsync(ct);
        var items = await db.Events.AsNoTracking().OrderByDescending(e => e.ReceivedAt).ThenByDescending(e => e.Id)
            .Skip((page - 1) * size).Take(size).ToArrayAsync(ct);
        return new { page, size, total, items = await DescribeEvents(items, ct) };
    }

    public async Task<object?> EventDetail(Guid id, CancellationToken ct)
    {
        var item = await db.Events.AsNoTracking().SingleOrDefaultAsync(e => e.Id == id, ct);
        return item is null ? null : (await DescribeEvents([item], ct))[0];
    }

    private async Task<object[]> DescribeEvents(IncomingEvent[] items, CancellationToken ct)
    {
        var ids = items.Select(e => e.Id).ToArray();
        var runs = await db.Executions.AsNoTracking().Where(r => r.IncomingEventId != null && ids.Contains(r.IncomingEventId.Value))
            .Select(r => new { r.Id, r.IncomingEventId, r.AutomationName, r.Status }).ToArrayAsync(ct);
        var byEvent = runs.ToLookup(r => r.IncomingEventId);
        return items.Select(e => new
        {
            e.Id, e.Source, e.Type, e.ExternalId, e.Timestamp, e.ReceivedAt, e.ProcessedAt,
            payload = Parse(e.Payload), executions = byEvent[e.Id]
        }).ToArray();
    }

    public async Task<object> Overview(CancellationToken ct)
    {
        var automationRuns = db.Executions.Where(r => r.AutomationId != null);
        var counts = await automationRuns.GroupBy(r => r.Status)
            .Select(g => new { Status = g.Key, Count = g.Count() }).ToDictionaryAsync(x => x.Status, x => x.Count, ct);
        var completed = counts.GetValueOrDefault(RunStatus.Completed);
        var failed = counts.GetValueOrDefault(RunStatus.Failed);
        var settled = completed + failed + counts.GetValueOrDefault(RunStatus.Interrupted);
        var recent = await automationRuns.AsNoTracking().Where(r => r.Status == RunStatus.Completed)
            .OrderByDescending(r => r.FinishedAt).Take(5).Select(r => new
            {
                r.Id, r.AutomationName, r.FinishedAt,
                Summary = r.Response == null || r.Response.Length <= 190 ? r.Response : r.Response.Substring(0, 190)
            }).ToListAsync(ct);
        var upcoming = await db.Automations.AsNoTracking().Where(a => a.Enabled && a.NextRunAt != null)
            .OrderBy(a => a.NextRunAt).Take(5).Select(a => new { a.Id, a.Name, a.NextRunAt }).ToListAsync(ct);
        var today = TimeZoneInfo.ConvertTime(clock.GetUtcNow(), OrionTime.Sydney).Date;
        var start = DateTime.SpecifyKind(today.AddDays(-13), DateTimeKind.Unspecified);
        var since = TimeZoneInfo.ConvertTimeToUtc(start, OrionTime.Sydney);
        var activity = await automationRuns.Where(r => r.QueuedAt >= since)
            .GroupBy(r => new { Day = TimeZoneInfo.ConvertTimeBySystemTimeZoneId(r.QueuedAt.UtcDateTime, "Australia/Sydney").Date, r.Status })
            .Select(g => new { g.Key.Day, g.Key.Status, Count = g.Count() }).ToListAsync(ct);
        var chart = Enumerable.Range(0, 14).Select(offset => start.AddDays(offset)).Select(day => new
        {
            Date = day.ToString("yyyy-MM-dd"),
            Completed = activity.Where(a => a.Day == day && a.Status == RunStatus.Completed).Sum(a => a.Count),
            Failed = activity.Where(a => a.Day == day && a.Status is RunStatus.Failed or RunStatus.Interrupted).Sum(a => a.Count),
            Total = activity.Where(a => a.Day == day).Sum(a => a.Count)
        });
        return new { completed, failed, successRate = settled > 0 ? (double?)completed / settled : null,
            running = counts.GetValueOrDefault(RunStatus.Running), queued = counts.GetValueOrDefault(RunStatus.Queued),
            recent, upcoming, chart };
    }

    private static JsonElement? Parse(string? value) => value is null ? null : JsonSerializer.Deserialize<JsonElement>(value);
}

public record AutomationRow(Automation Automation, RunStatus? LastStatus);
