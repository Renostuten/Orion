using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Npgsql;
using Orion.Api;
using Orion.Application;
using Orion.Domain;
using Orion.Infrastructure;
using Orion.Worker;

namespace Orion.Tests;

public sealed class PostgreSqlFactAttribute : FactAttribute
{
    public PostgreSqlFactAttribute()
    {
        if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable("ORION_TEST_CONNECTION")))
            Skip = "Set ORION_TEST_CONNECTION to enable the PostgreSQL integration test.";
    }
}

public class PostgresTests
{
    [PostgreSqlFact]
    public async Task BenchmarksPersistSeparateAttemptsAndWaitForUnsettledHermes()
    {
        var rootConnection = Environment.GetEnvironmentVariable("ORION_TEST_CONNECTION")!;
        var database = "orion_dev_test_" + Guid.NewGuid().ToString("N");
        await using var admin = new NpgsqlConnection(rootConnection);
        await admin.OpenAsync();
        await using var create = new NpgsqlCommand($"CREATE DATABASE {database}", admin);
        await create.ExecuteNonQueryAsync();
        try
        {
            var connection = new NpgsqlConnectionStringBuilder(rootConnection) { Database = database, Pooling = false }.ConnectionString;
            var settings = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConnectionStrings:Orion"] = connection, ["Developer:Enabled"] = "true",
                ["Developer:Repositories:0:Id"] = "orion", ["Developer:Repositories:0:Name"] = "ORION",
                ["Developer:Repositories:0:Path"] = "fixture"
            }).Build();
            var hermes = new FakeHermes { CanStop = false };
            var development = new FakeDevelopment();
            var services = new ServiceCollection().AddLogging().AddSingleton<IConfiguration>(settings)
                .AddSingleton(TimeProvider.System).AddSingleton<IHermes>(hermes).AddSingleton<IUpdates, NoUpdates>()
                .AddSingleton<WorkerState>().AddSingleton<IExecutionProvider, HermesExecutionProvider>()
                .AddSingleton<IExecutionProvider>(development).AddSingleton<DevelopmentCatalog>()
                .AddSingleton<IDevelopmentEnvironment>(development).AddSingleton<ILocalModels>(development)
                .AddScoped<DevelopmentService>().AddScoped<DeveloperQueries>().AddScoped<AutomationService>().AddScoped<Queries>()
                .AddDbContext<OrionDb>(options => options.UseNpgsql(connection));
            await using var provider = services.BuildServiceProvider();
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(35));
            var ct = deadline.Token;
            Guid[] attempts;
            Guid unsettledId;
            using (var scope = provider.CreateScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<OrionDb>();
                await db.Database.MigrateAsync(ct);
                var automation = new Automation();
                automation.Apply(DomainTests.Input(), DateTimeOffset.UtcNow);
                var unsettled = AutomationExecution.Enqueue(automation, Trigger.Manual, DateTimeOffset.UtcNow);
                unsettled.Start(DateTimeOffset.UtcNow);
                unsettled.BeginAdmission(DateTimeOffset.UtcNow);
                unsettled.RecordRemote("fake_previous_run");
                db.AddRange(automation, unsettled);
                await db.SaveChangesAsync(ct);
                unsettledId = unsettled.Id;
                var service = scope.ServiceProvider.GetRequiredService<DevelopmentService>();
                attempts = await service.Enqueue(new(null, null, null, DevelopmentTests.Model.Name, null, "suite"), ct);
                Assert.Equal(6, attempts.Length);
                Assert.Equal(6, attempts.Distinct().Count());
                Assert.True(await scope.ServiceProvider.GetRequiredService<AutomationService>().Cancel(attempts[1], ct));
            }

            using var worker = ActivatorUtilities.CreateInstance<ExecutionWorker>(provider);
            await worker.StartAsync(ct);
            try
            {
                while (hermes.StopCalls == 0)
                    await Task.Delay(100, ct);
                Assert.Empty(development.Calls);
                hermes.CanStop = true;
                while (true)
                {
                    using var scope = provider.CreateScope();
                    var db = scope.ServiceProvider.GetRequiredService<OrionDb>();
                    var rows = await db.Executions.AsNoTracking().Where(r => attempts.Contains(r.Id)).ToArrayAsync(ct);
                    if (rows.Count(r => r.Status == RunStatus.Completed) == 5)
                    {
                        Assert.Equal(0, await db.Executions.CountAsync(r => r.Id == unsettledId && r.RemoteUnsettled, ct));
                        Assert.Equal(RunStatus.Cancelled, rows.Single(r => r.Id == attempts[1]).Status);
                        Assert.Single(rows.Select(r => r.DeveloperBatchId).Distinct());
                        Assert.Equal(new[] { "B01", "B03", "B04", "B05", "B06" }, development.Calls);
                        var queries = scope.ServiceProvider.GetRequiredService<DeveloperQueries>();
                        var detail = JsonSerializer.SerializeToElement(await queries.Detail(attempts[0], ct), DevelopmentCatalog.Json);
                        Assert.Contains("staged patch", detail.GetProperty("result").GetProperty("changes").GetProperty("diff").GetString());
                        var comparison = JsonSerializer.SerializeToElement(await queries.Compare(ct), DevelopmentCatalog.Json);
                        Assert.Equal(5, comparison.GetArrayLength());
                        var legacy = scope.ServiceProvider.GetRequiredService<Queries>();
                        Assert.Null(await legacy.Detail(attempts[0], ct));
                        break;
                    }
                    await Task.Delay(150, ct);
                }
            }
            finally
            {
                using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                await worker.StopAsync(stop.Token);
            }
        }
        finally
        {
            await using var drop = new NpgsqlCommand($"DROP DATABASE {database}", admin);
            await drop.ExecuteNonQueryAsync();
        }
    }

    [PostgreSqlFact]
    public async Task PersistsEventsSchedulesRetriesRecoveryAndHistory()
    {
        var rootConnection = Environment.GetEnvironmentVariable("ORION_TEST_CONNECTION")!;
        var database = "orion_test_" + Guid.NewGuid().ToString("N");
        await using var admin = new NpgsqlConnection(rootConnection);
        await admin.OpenAsync();
        await using var create = new NpgsqlCommand($"CREATE DATABASE {database}", admin);
        await create.ExecuteNonQueryAsync();
        try
        {
            var connection = new NpgsqlConnectionStringBuilder(rootConnection) { Database = database, Pooling = false }.ConnectionString;
            var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConnectionStrings:Orion"] = connection
            }).Build();
            var clock = new MutableClock(DateTimeOffset.Parse("2026-11-30T22:05:00Z"));
            var fake = new FakeHermes();
            var services = new ServiceCollection().AddLogging().AddSingleton<IConfiguration>(config)
                .AddSingleton<TimeProvider>(clock).AddSingleton<IHermes>(fake).AddSingleton<IUpdates, NoUpdates>()
                .AddSingleton<WorkerState>().AddSingleton<IExecutionProvider, HermesExecutionProvider>()
                .AddScoped<AutomationService>().AddScoped<Queries>()
                .AddDbContext<OrionDb>(options => options.UseNpgsql(connection));
            await using var provider = services.BuildServiceProvider();
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(35));
            var ct = deadline.Token;

            Guid manualId;
            Guid abandonedId;
            Guid eventId;
            Guid scheduleId;
            using (var scope = provider.CreateScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<OrionDb>();
                await db.Database.MigrateAsync(ct);
                var s = scope.ServiceProvider.GetRequiredService<AutomationService>();
                var auto = (await s.Save(null, DomainTests.Input(Trigger.Event), ct))!;
                await s.Save(null, DomainTests.Input(Trigger.Event, false), ct);
                var schedule = (await s.Save(null, DomainTests.Input(Trigger.Scheduled) with { Cron = "* * * * *", Name = "Scheduled report" }, ct))!;
                scheduleId = schedule.Id;
                var input = new EventInput("orion.local", "test", "unique", JsonSerializer.SerializeToElement(new
                {
                    message = "Untrusted text which must stay out of Hermes"
                }), clock.GetUtcNow());
                var receipt = await s.Ingest(input, ct);
                var duplicate = await s.Ingest(input, ct);
                Assert.Equal(receipt.Id, duplicate.Id);
                Assert.Equal(receipt.ExecutionIds, duplicate.ExecutionIds);
                Assert.True(duplicate.Duplicate);
                eventId = Assert.Single(receipt.ExecutionIds);
                abandonedId = (await s.Manual(auto.Id, ct))!.Id;
                var abandoned = await db.Executions.FindAsync([abandonedId], ct);
                abandoned!.Start(clock.GetUtcNow());
                await db.SaveChangesAsync(ct);
                manualId = (await s.Manual(auto.Id, ct))!.Id;
                clock.Advance(TimeSpan.FromMinutes(1));
                await s.Schedule(ct);
                await s.Schedule(ct);
                Assert.Equal(1, await db.Executions.CountAsync(r => r.AutomationId == schedule.Id, ct));
            }

            using var worker = ActivatorUtilities.CreateInstance<ExecutionWorker>(provider);
            await worker.StartAsync(ct);
            var sawRetry = false;
            try
            {
                while (true)
                {
                    using var scope = provider.CreateScope();
                    var db = scope.ServiceProvider.GetRequiredService<OrionDb>();
                    var runs = await db.Executions.AsNoTracking().ToArrayAsync(ct);
                    if (!sawRetry && runs.Any(r => r.Status == RunStatus.Queued && r.Attempt == 1))
                    {
                        sawRetry = true;
                        clock.Advance(TimeSpan.FromSeconds(8));
                    }
                    if (runs.Count(r => r.Status == RunStatus.Completed) == 3)
                    {
                        Assert.Equal(RunStatus.Interrupted, runs.Single(r => r.Id == abandonedId).Status);
                        Assert.Equal(RunStatus.Completed, runs.Single(r => r.Id == manualId).Status);
                        Assert.Equal("fake-hermes", runs.Single(r => r.Id == eventId).Model);
                        Assert.Equal(2, runs.Max(r => r.Attempt));
                        Assert.Single(runs, r => r.AutomationId == scheduleId);
                        var q = scope.ServiceProvider.GetRequiredService<Queries>();
                        var history = JsonSerializer.SerializeToElement(await q.History(1, 1, "fake result", RunStatus.Completed, null, ct));
                        Assert.Equal(3, history.GetProperty("total").GetInt32());
                        Assert.Single(history.GetProperty("items").EnumerateArray());
                        Assert.NotNull(await q.Detail(eventId, ct));
                        Assert.Equal(3, JsonSerializer.SerializeToElement(await q.Overview(ct)).GetProperty("completed").GetInt32());
                        break;
                    }
                    await Task.Delay(250, ct);
                }
            }
            finally
            {
                using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                await worker.StopAsync(stop.Token);
            }
            Assert.True(sawRetry);
            Assert.Equal(4, fake.Calls);
        }
        finally
        {
            await using var drop = new NpgsqlCommand($"DROP DATABASE {database}", admin);
            await drop.ExecuteNonQueryAsync();
        }
    }

    private sealed class MutableClock(DateTimeOffset initial) : TimeProvider
    {
        private long ticks = initial.UtcTicks;
        public override DateTimeOffset GetUtcNow() => new(Interlocked.Read(ref ticks), TimeSpan.Zero);
        public void Advance(TimeSpan delta) => Interlocked.Add(ref ticks, delta.Ticks);
    }

    private sealed class NoUpdates : IUpdates
    {
        public Task Changed() => Task.CompletedTask;
    }

    private sealed class FakeHermes : IHermes
    {
        public int Calls { get; private set; }
        public volatile bool CanStop = true;
        private int stops;
        public int StopCalls => Volatile.Read(ref stops);

        public Task<HermesHealth> Probe(CancellationToken ct) => Task.FromResult(new HermesHealth(true, true, "Fake"));
        public async Task<HermesResult> Run(HermesTask task, Func<Task> admitting,
            Func<HermesProgress, Task> progress, CancellationToken ct)
        {
            Assert.DoesNotContain("Untrusted text", task.Input);
            if (++Calls == 1)
                throw new HermesFailure("Temporarily unavailable.", retryable: true, settled: true);
            await admitting();
            await progress(new("run_fake", "Fake progress"));
            return new("fake result", "fake-hermes", """{"total_tokens":4}""");
        }
        public Task<bool> Stop(string? runId, DateTimeOffset admissionAt, CancellationToken ct)
        {
            Interlocked.Increment(ref stops);
            return Task.FromResult(CanStop);
        }
    }

    private sealed class FakeDevelopment : IExecutionProvider, IDevelopmentEnvironment, ILocalModels
    {
        public System.Collections.Concurrent.ConcurrentQueue<string> Calls { get; } = new();
        public bool Handles(TaskKind kind) => kind == TaskKind.LocalDevelopment;
        public Task<string> ResolveCommit(ApprovedRepository repo, string revision, CancellationToken ct) => Task.FromResult(revision);
        public Task<SandboxImages> ResolveImages(string? baseline, CancellationToken ct) => Task.FromResult(DevelopmentTests.Images);
        public Task<IReadOnlyList<LocalModel>> List(CancellationToken ct) => Task.FromResult<IReadOnlyList<LocalModel>>([DevelopmentTests.Model]);
        public Task<bool> Stop(AutomationExecution run, CancellationToken ct) => Task.FromResult(true);

        public async Task<ProviderResult> Run(AutomationExecution run, Func<Task> admit, Func<ProviderProgress, Task> progress, CancellationToken ct)
        {
            await admit();
            Calls.Enqueue(run.BenchmarkId!);
            var result = new DevelopmentResult(DevelopmentOutcome.Passed, Changes: new(["test.cs"], [], "staged patch", false));
            await progress(new("Fake result", Phase: "Verifying", Result: JsonSerializer.Serialize(result, DevelopmentCatalog.Json),
                Summary: JsonSerializer.Serialize(DevelopmentSummary.From(result), DevelopmentCatalog.Json)));
            return new("Done", DevelopmentTests.Model.Name);
        }
    }
}
