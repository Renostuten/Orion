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
                .AddSingleton<ICodexDevelopmentConfiguration, FakeCodexConfiguration>()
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
                        Assert.All(comparison.EnumerateArray(), group => Assert.Equal("standard", group.GetProperty("profile").GetString()));
                        var legacy = scope.ServiceProvider.GetRequiredService<Queries>();
                        Assert.Null(await legacy.Detail(attempts[0], ct));
                        break;
                    }
                    await Task.Delay(150, ct);
                }

                Guid[] hosted;
                using (var scope = provider.CreateScope())
                {
                    var service = scope.ServiceProvider.GetRequiredService<DevelopmentService>();
                    hosted = await service.Enqueue(new(null, null, null, FakeCodexConfiguration.HostedModel, null, "suite",
                        Harness: DevelopmentHarness.CodexHosted, HostedUsageConfirmed: true), ct);
                }
                while (true)
                {
                    using var scope = provider.CreateScope();
                    var db = scope.ServiceProvider.GetRequiredService<OrionDb>();
                    var rows = await db.Executions.AsNoTracking().Where(r => hosted.Contains(r.Id)).ToArrayAsync(ct);
                    if (rows.All(r => r.FinishedAt is not null))
                    {
                        Assert.Equal(RunStatus.Failed, rows.Single(r => r.Id == hosted[0]).Status);
                        Assert.All(rows.Where(r => r.Id != hosted[0]), r =>
                        {
                            Assert.Equal(RunStatus.Cancelled, r.Status);
                            Assert.Contains("provider usage or authentication", r.Error);
                        });
                        Assert.Equal(6, development.Calls.Count);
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
    public async Task StoresBenchmarkProfilesAndComparesOnlyEquivalentAttempts()
    {
        var rootConnection = Environment.GetEnvironmentVariable("ORION_TEST_CONNECTION")!;
        var database = "orion_profiles_test_" + Guid.NewGuid().ToString("N");
        await using var admin = new NpgsqlConnection(rootConnection);
        await admin.OpenAsync();
        await using var create = new NpgsqlCommand($"CREATE DATABASE {database}", admin);
        await create.ExecuteNonQueryAsync();
        try
        {
            var connection = new NpgsqlConnectionStringBuilder(rootConnection) { Database = database, Pooling = false }.ConnectionString;
            using var db = new OrionDb(new DbContextOptionsBuilder<OrionDb>().UseNpgsql(connection).Options);
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            var ct = deadline.Token;
            await db.Database.MigrateAsync(ct);
            var settings = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Developer:Enabled"] = "true",
                ["Developer:Repositories:0:Id"] = "orion", ["Developer:Repositories:0:Name"] = "ORION",
                ["Developer:Repositories:0:Path"] = "fixture"
            }).Build();
            var catalog = new DevelopmentCatalog(settings);
            var updates = new NoUpdates();
            var environment = new FakeDevelopment();
            var service = new DevelopmentService(db, new AutomationService(db, TimeProvider.System, updates),
                catalog, environment, environment, updates, TimeProvider.System, new FakeCodexConfiguration());
            var request = new DevelopmentRequest(null, null, null, DevelopmentTests.Model.Name, 3600, "B02");
            await Assert.ThrowsAsync<ValidationFailure>(() => service.Enqueue(request with { Profile = "unknown" }, ct));
            foreach (var profile in new string?[] { null, "standard", "extended" })
                await service.Enqueue(request with { Profile = profile }, ct);

            var rows = await db.Executions.ToArrayAsync(ct);
            Assert.Equal(3, rows.Length);
            foreach (var row in rows)
            {
                var spec = JsonSerializer.Deserialize<DevelopmentSpec>(row.DeveloperSpec!, DevelopmentCatalog.Json)!;
                Assert.Equal(DevelopmentCatalog.Agent, spec.Agent);
                Assert.Equal(1800, row.TimeoutSeconds);
                Assert.Equal(65536, spec.Inference!.ContextLength);
                Assert.Equal(spec.Profile == "extended" ? 8192 : 4096, spec.Inference.OutputTokens);
                Assert.Equal(spec.Profile == "extended" ? 100 : 48, spec.Limits.Turns);
                Assert.False(spec.Inference.Truncate);
                Assert.False(spec.Inference.Shift);
                Complete(row);
            }
            var standard = rows.Select(row => JsonSerializer.Deserialize<DevelopmentSpec>(row.DeveloperSpec!, DevelopmentCatalog.Json)!)
                .First(spec => spec.Profile == "standard");
            foreach (var spec in new[]
            {
                standard with { Agent = "ORION Ollama tools/2", Profile = "standard" },
                standard with { Inference = standard.Inference! with { Seed = 27 }, Profile = "standard" }
            })
            {
                var row = AutomationExecution.Develop("Fixture", "Fixture", JsonSerializer.Serialize(spec, DevelopmentCatalog.Json),
                    1800, DateTimeOffset.UtcNow, "B02");
                Complete(row);
                db.Add(row);
            }
            await db.SaveChangesAsync(ct);

            var hosted = request with { Harness = DevelopmentHarness.CodexHosted, Model = FakeCodexConfiguration.HostedModel };
            await Assert.ThrowsAsync<ValidationFailure>(() => service.Enqueue(hosted, ct));
            await Assert.ThrowsAsync<ValidationFailure>(() => service.Enqueue(hosted with { HostedUsageConfirmed = true, Model = "other" }, ct));
            await Assert.ThrowsAsync<ValidationFailure>(() => service.Enqueue(request with
                { Harness = DevelopmentHarness.CodexLocal, Profile = "extended" }, ct));
            var localId = Assert.Single(await service.Enqueue(request with { Harness = DevelopmentHarness.CodexLocal }, ct));
            var hostedId = Assert.Single(await service.Enqueue(hosted with { HostedUsageConfirmed = true }, ct));
            foreach (var row in await db.Executions.Where(r => r.Id == localId || r.Id == hostedId).ToArrayAsync(ct))
            {
                var spec = JsonSerializer.Deserialize<DevelopmentSpec>(row.DeveloperSpec!, DevelopmentCatalog.Json)!;
                Assert.Equal(standard.Commit, spec.Commit);
                Assert.Equal(standard.DefinitionDigest, spec.DefinitionDigest);
                Assert.Equal(standard.Verification, spec.Verification);
                Assert.Equal(standard.Images, spec.Images);
                Assert.Equal(1800, row.TimeoutSeconds);
                Assert.Equal(DevelopmentHarness.CodexProfile, spec.Profile);
                Assert.Null(spec.Inference);
                Assert.Equal(0, spec.Limits.Turns);
                Assert.Equal(0, spec.Limits.OutputTokens);
                Assert.Equal(CodexCli.Version, spec.Codex!.Version);
                Assert.Equal(row.Id == hostedId, spec.Codex.HostedUsageConfirmed);
                if (row.Id == localId)
                {
                    Assert.Equal(DevelopmentHarness.CodexLocal, spec.Harness);
                    Assert.Equal("Ollama", spec.InferenceProvider);
                    Assert.Equal(DevelopmentTests.Model.Digest, spec.Model.Digest);
                    Assert.Equal(65536, spec.Codex.ContextWindow);
                    Assert.Equal("http://127.0.0.1:11434/", spec.Codex.OllamaOrigin);
                }
                else
                {
                    Assert.Equal(DevelopmentHarness.CodexHosted, spec.Harness);
                    Assert.Equal("OpenAI", spec.InferenceProvider);
                    Assert.Null(spec.Model.Digest);
                    Assert.Equal("chatgpt", spec.Codex.Authentication);
                }
                Complete(row);
            }
            await db.SaveChangesAsync(ct);
            db.ChangeTracker.Clear();
            var queries = new DeveloperQueries(db);
            var comparison = JsonSerializer.SerializeToElement(await queries.Compare(ct), DevelopmentCatalog.Json);
            Assert.Equal(6, comparison.GetArrayLength());
            Assert.Equal([1, 1, 1, 1, 1, 2], comparison.EnumerateArray().Select(item =>
                item.GetProperty("models")[0].GetProperty("attempts").GetInt32()).Order());
            Assert.Equal(100, comparison.EnumerateArray().Single(item =>
                item.GetProperty("profile").GetString() == "extended").GetProperty("turns").GetInt32());
            var filters = new DeveloperFilters(FakeCodexConfiguration.HostedModel, DevelopmentHarness.CodexHosted,
                $"Codex CLI {CodexCli.Version}", DevelopmentHarness.CodexProfile, standard.DefinitionVersion);
            var filtered = JsonSerializer.SerializeToElement(await queries.Compare(ct, filters), DevelopmentCatalog.Json);
            Assert.Equal(JsonValueKind.Null, Assert.Single(filtered.EnumerateArray()).GetProperty("turns").ValueKind);
            var history = JsonSerializer.SerializeToElement(await queries.History(true, 1, ct, filters), DevelopmentCatalog.Json);
            Assert.Equal(1, history.GetProperty("total").GetInt32());
            Assert.Equal(hostedId, Assert.Single(history.GetProperty("items").EnumerateArray()).GetProperty("id").GetGuid());
            var native = JsonSerializer.SerializeToElement(await queries.Compare(ct,
                new(null, DevelopmentHarness.Native, null, null, null)), DevelopmentCatalog.Json);
            Assert.Equal(4, native.GetArrayLength());
        }
        finally
        {
            await using var drop = new NpgsqlCommand($"DROP DATABASE {database}", admin);
            await drop.ExecuteNonQueryAsync();
        }

        static void Complete(AutomationExecution row)
        {
            var result = new DevelopmentResult(DevelopmentOutcome.Passed, ActualContextLength: 65536);
            row.Start(DateTimeOffset.UtcNow);
            row.RecordDevelopment(null, JsonSerializer.Serialize(result, DevelopmentCatalog.Json),
                JsonSerializer.Serialize(DevelopmentSummary.From(result), DevelopmentCatalog.Json));
            row.Complete(DateTimeOffset.UtcNow, "Done", null, null);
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
            var hosted = JsonSerializer.Deserialize<DevelopmentSpec>(run.DeveloperSpec!, DevelopmentCatalog.Json)!
                .Harness == DevelopmentHarness.CodexHosted;
            var result = new DevelopmentResult(hosted ? DevelopmentOutcome.Failed : DevelopmentOutcome.Passed,
                Changes: new(["test.cs"], [], "staged patch", false));
            await progress(new("Fake result", Phase: "Verifying", Result: JsonSerializer.Serialize(result, DevelopmentCatalog.Json),
                Summary: JsonSerializer.Serialize(DevelopmentSummary.From(result), DevelopmentCatalog.Json), CancelQueuedDevelopmentBatch: hosted));
            return new("Done", DevelopmentTests.Model.Name, Successful: !hosted, Error: hosted ? "Provider rate limited." : null);
        }
    }

    private sealed class FakeCodexConfiguration : ICodexDevelopmentConfiguration
    {
        public const string HostedModel = "configured-hosted-model";
        public Task<CodexAvailability> Inspect(CancellationToken ct) => Task.FromResult(
            new CodexAvailability(CodexCli.Version, null, null, HostedModel, "chatgpt", 65536, "http://127.0.0.1:11434/"));
    }
}
