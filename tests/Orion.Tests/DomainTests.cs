using System.Text.Json;
using Orion.Domain;
using Orion.Application;

namespace Orion.Tests;

public class DomainTests
{
    private static readonly DateTimeOffset Now = DateTimeOffset.Parse("2026-11-30T23:00:00Z");

    internal static AutomationInput Input(Trigger trigger = Trigger.Manual, bool enabled = true) =>
        new("Test automation", "A report", "Summarise available data.", trigger, "0 9 1 * *",
            "orion.local", "test", enabled, 30, 1);

    [Fact]
    public void ValidatesAndNormalizesAutomation()
    {
        var item = new Automation { CreatedAt = Now };
        Assert.Throws<ValidationFailure>(() => item.Apply(Input() with { Name = " " }, Now));
        Assert.Throws<ValidationFailure>(() => item.Apply(Input(Trigger.Scheduled) with { Cron = "@daily" }, Now));
        Assert.Throws<ValidationFailure>(() => item.Apply(Input() with { MaxRetries = 4 }, Now));
        Assert.Throws<ValidationFailure>(() => item.Apply(Input() with { TimeoutSeconds = 0 }, Now));
        item.Apply(Input(Trigger.Event) with { Name = "  Report ", EventSource = "  ORION.Local " }, Now);
        Assert.Equal("Report", item.Name);
        Assert.Equal("orion.local", item.EventSource);
        Assert.Null(item.Cron);
    }

    [Fact]
    public void MatchesOnlyEnabledEventAutomations()
    {
        var item = new Automation();
        var incoming = IncomingEvent.Create(new("ORION.LOCAL", "test", "evt-1", JsonSerializer.SerializeToElement(new
        {
            Instructions = "This text is only payload data"
        }), Now), Now);
        item.Apply(Input(Trigger.Event), Now);
        Assert.True(item.Matches(incoming));
        item.Apply(Input(Trigger.Event) with { EventType = "other" }, Now);
        Assert.False(item.Matches(incoming));
        item.Apply(Input(Trigger.Event, false), Now);
        Assert.False(item.Matches(incoming));
        Assert.Throws<ValidationFailure>(() => IncomingEvent.Create(new("a", "b", "c", default, Now), Now));
    }

    [Theory]
    [InlineData("2026-06-30T00:00:00Z", "2026-06-30T23:00:00Z")]
    [InlineData("2026-11-30T00:00:00Z", "2026-11-30T22:00:00Z")]
    public void CronFollowsSydneySeasonalOffset(string reference, string due)
    {
        Assert.Equal(DateTimeOffset.Parse(due), OrionTime.Next("0 9 1 * *", DateTimeOffset.Parse(reference)));
    }

    [Fact]
    public void ScheduledGitHubReportUsesOriginalDueDate()
    {
        var a = new Automation { Kind = TaskKind.GitHubActivity };
        a.Apply(Input(Trigger.Scheduled), Now);
        var late = Now.AddMonths(2);
        var scheduled = HermesExecutionProvider.BuildTask(AutomationExecution.Enqueue(a, Trigger.Scheduled, late, Now));
        Assert.Equal(new DateOnly(2026, 11, 1), scheduled.ReportMonth);
        Assert.Contains("2026-11-30", scheduled.Input);
        Assert.Equal(new DateOnly(2026, 12, 1), HermesExecutionProvider.BuildTask(AutomationExecution.Enqueue(a, Trigger.Manual, Now)).ReportMonth);
    }

    [Fact]
    public void RetriesOnlyWhenAdmissionHasSettledAndBudgetRemains()
    {
        var a = new Automation();
        a.Apply(Input(), Now);
        var run = AutomationExecution.Enqueue(a, Trigger.Manual, Now);
        Assert.Throws<InvalidOperationException>(() => run.Complete(Now, "result", null, null));
        run.Start(Now.AddSeconds(2));
        run.BeginAdmission(Now.AddSeconds(3));
        Assert.False(run.Retry(Now.AddSeconds(4), "uncertain"));
        run.SettleRemote();
        Assert.True(run.Retry(Now.AddSeconds(5), "unavailable"));
        Assert.Equal(Now.AddSeconds(10), run.AvailableAt);
        run.Start(run.AvailableAt);
        Assert.False(run.Retry(run.AvailableAt, "unavailable"));
        run.Complete(run.AvailableAt.AddSeconds(1), "result", "model", null);
        Assert.Equal(RunStatus.Completed, run.Status);
        Assert.Equal(2000, run.QueueDurationMs);
        Assert.Equal(4000, run.ExecutionDurationMs);
    }

    [Fact]
    public void CancellingAQueuedExecutionPreventsStart()
    {
        var a = new Automation();
        a.Apply(Input(), Now);
        var run = AutomationExecution.Enqueue(a, Trigger.Manual, Now);
        run.RequestCancellation(Now.AddSeconds(1));
        Assert.Equal(RunStatus.Cancelled, run.Status);
        Assert.Throws<InvalidOperationException>(() => run.Start(Now.AddSeconds(2)));
    }
}
