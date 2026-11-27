using System.Text.Json;
using Cronos;

namespace Orion.Domain;

public enum Trigger { Manual, Scheduled, Event }
public enum RunStatus { Queued, Running, Completed, Failed, Cancelled, Interrupted }
public enum TaskKind { Report, GitHubActivity, LocalDevelopment }

public record AutomationInput(string? Name, string? Description, string? Instructions, Trigger Trigger,
    string? Cron, string? EventSource, string? EventType, bool Enabled, int TimeoutSeconds, int MaxRetries);

public sealed class ValidationFailure(string message) : Exception(message);

public sealed class Automation
{
    public Guid Id { get; init; } = Guid.NewGuid();
    public string Name { get; private set; } = "";
    public string Description { get; private set; } = "";
    public string Instructions { get; private set; } = "";
    public Trigger Trigger { get; private set; }
    public string? Cron { get; private set; }
    public string? EventSource { get; private set; }
    public string? EventType { get; private set; }
    public bool Enabled { get; private set; }
    public int TimeoutSeconds { get; private set; }
    public int MaxRetries { get; private set; }
    public TaskKind Kind { get; init; }
    public DateTimeOffset CreatedAt { get; init; }
    public DateTimeOffset UpdatedAt { get; private set; }
    public DateTimeOffset? NextRunAt { get; private set; }

    public void Apply(AutomationInput input, DateTimeOffset now)
    {
        var name = Rules.Text(input.Name, 100, "Name");
        var instructions = Rules.Text(input.Instructions, 12000, "Instructions");
        if ((input.Description?.Length ?? 0) > 1000)
            throw new ValidationFailure("Description may contain at most 1000 characters.");
        if (!Enum.IsDefined(input.Trigger) || input.TimeoutSeconds is < 5 or > 3600 || input.MaxRetries is < 0 or > 3)
            throw new ValidationFailure("Use a valid trigger, a timeout of 5 to 3600 seconds, and 0 to 3 retries.");
        var cron = input.Trigger == Trigger.Scheduled ? Rules.Text(input.Cron, 120, "Cron expression") : null;
        var eventSource = input.Trigger == Trigger.Event ? Rules.Key(input.EventSource, "Event source") : null;
        var eventType = input.Trigger == Trigger.Event ? Rules.Key(input.EventType, "Event type") : null;
        var next = cron is null ? null : OrionTime.Next(cron, now);
        if (cron is not null && next is null)
            throw new ValidationFailure("Cron expression has no future occurrence.");
        if (!Enabled || !input.Enabled || Trigger != input.Trigger || Cron != cron)
            NextRunAt = input.Enabled ? next : null;
        Name = name;
        Description = input.Description?.Trim() ?? "";
        Instructions = instructions;
        Trigger = input.Trigger;
        Cron = cron;
        EventSource = eventSource;
        EventType = eventType;
        Enabled = input.Enabled;
        TimeoutSeconds = input.TimeoutSeconds;
        MaxRetries = input.MaxRetries;
        UpdatedAt = now;
    }

    public bool Matches(IncomingEvent e) => Enabled && Trigger == Trigger.Event &&
        EventSource == e.Source && EventType == e.Type;

    public void Advance(DateTimeOffset now) => NextRunAt = OrionTime.Next(Cron!, now);
}

public static class OrionTime
{
    public static readonly TimeZoneInfo Sydney = TimeZoneInfo.FindSystemTimeZoneById("Australia/Sydney");

    public static DateTimeOffset? Next(string cron, DateTimeOffset after)
    {
        if (cron.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Length != 5)
            throw new ValidationFailure("Enter a valid five-field cron expression.");
        try
        {
            return CronExpression.Parse(cron).GetNextOccurrence(after, Sydney)?.ToUniversalTime();
        }
        catch (CronFormatException)
        {
            throw new ValidationFailure("Enter a valid five-field cron expression.");
        }
    }

    public static (DateOnly Start, DateOnly End) ReportPeriod(DateTimeOffset reference, bool scheduled)
    {
        var local = TimeZoneInfo.ConvertTime(reference, Sydney);
        var start = new DateOnly(local.Year, local.Month, 1);
        return scheduled ? (start.AddMonths(-1), start.AddDays(-1)) : (start, start.AddMonths(1).AddDays(-1));
    }
}

public static class Rules
{
    public static string Text(string? value, int max, string label)
    {
        value = value?.Trim();
        return string.IsNullOrEmpty(value) || value.Length > max
            ? throw new ValidationFailure($"{label} is required and may contain at most {max} characters.")
            : value;
    }

    public static string Key(string? value, string label)
    {
        var key = Text(value, 80, label).ToLowerInvariant();
        return key.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or '_')
            ? key : throw new ValidationFailure($"{label} may only contain letters, digits, dots, dashes, and underscores.");
    }
}

public record EventInput(string? Source, string? Type, string? ExternalId, JsonElement Payload, DateTimeOffset? Timestamp);

public sealed class IncomingEvent
{
    public Guid Id { get; init; } = Guid.NewGuid();
    public string Source { get; init; } = "";
    public string Type { get; init; } = "";
    public string ExternalId { get; init; } = "";
    public string Payload { get; init; } = "{}";
    public DateTimeOffset Timestamp { get; init; }
    public DateTimeOffset ReceivedAt { get; init; }
    public DateTimeOffset ProcessedAt { get; init; }

    public static IncomingEvent Create(EventInput input, DateTimeOffset now)
    {
        if (input.Payload.ValueKind != JsonValueKind.Object || input.Payload.GetRawText().Length > 32_768)
            throw new ValidationFailure("Payload must be a JSON object with at most 32768 characters.");
        if (input.Timestamp is null || input.Timestamp.Value.Year < 1970 || input.Timestamp > now.AddMinutes(10))
            throw new ValidationFailure("Provide an event timestamp between 1970 and ten minutes in the future.");
        return new()
        {
            Source = Rules.Key(input.Source, "Source"), Type = Rules.Key(input.Type, "Type"),
            ExternalId = Rules.Text(input.ExternalId, 200, "External identifier"), Payload = input.Payload.GetRawText(),
            Timestamp = input.Timestamp.Value.ToUniversalTime(), ReceivedAt = now, ProcessedAt = now
        };
    }
}
