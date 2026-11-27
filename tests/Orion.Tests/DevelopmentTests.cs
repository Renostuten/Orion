using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Orion.Application;
using Orion.Domain;
using Orion.Infrastructure;

namespace Orion.Tests;

public sealed class DevelopmentTests
{
    [Theory]
    [InlineData("RTX 4070, 23, 4096, 12288", 23, 4096, 12288, 33.333333333333336)]
    [InlineData("RTX 4070, N/A, N/A, 12288", null, null, 12288, null)]
    [InlineData("RTX 4070, 140, 100, 0", null, 100, null, null)]
    [InlineData("RTX 4070, -1, 13000, 12288", null, null, 12288, null)]
    [InlineData("RTX 4070, 0, 0, 12288", 0, 0, 12288, 0d)]
    [InlineData("RTX 4070, N/A, -5, -1", null, null, null, null)]
    public void ParsesIndependentGpuAndVramReadings(string line, int? compute, int? used, int? total, double? vram)
    {
        var gpu = Assert.IsType<GpuReading>(SystemStatus.ParseGpu(line));
        Assert.Equal("RTX 4070", gpu.Name);
        Assert.Equal(compute, gpu.Utilization);
        Assert.Equal(used, gpu.UsedMiB);
        Assert.Equal(total, gpu.TotalMiB);
        Assert.Equal(vram, gpu.VramUtilization);
        Assert.Null(SystemStatus.ParseGpu(""));
    }

    [Theory]
    [InlineData(".env", false)]
    [InlineData("nested/.ENV.production", false)]
    [InlineData(".env.example", true)]
    [InlineData("nested/.ssh/id_ed25519", false)]
    [InlineData("/etc/passwd", false)]
    [InlineData("folder/../file", false)]
    [InlineData("src/Orion/Program.cs", true)]
    public void ValidatesArchivePaths(string path, bool allowed) => Assert.Equal(allowed, DockerDevelopmentSandbox.SafePath(path));

    [Fact]
    public async Task ArchivesThePinnedGitCommitRatherThanTheWorkingTree()
    {
        var root = Directory.GetParent(AppContext.BaseDirectory);
        while (root is not null && !Directory.Exists(Path.Combine(root.FullName, ".git")))
            root = root.Parent;
        Assert.NotNull(root);
        var commit = new DevelopmentCatalog(Configuration(root.FullName)).Load().Suite.Commit;
        var repository = new ApprovedRepository("orion", "ORION", root.FullName);
        var sandbox = new DockerDevelopmentSandbox(Configuration(root.FullName));
        Assert.Equal(commit, await sandbox.ResolveCommit(repository, commit, CancellationToken.None));
        var data = await sandbox.Archive(repository, commit, CancellationToken.None);
        var tar = Encoding.UTF8.GetString(data);
        Assert.Contains("src/Orion/Program.cs", tar);
        Assert.DoesNotContain("web/src/Developer.tsx", tar);
    }

    [Theory]
    [InlineData(0, DevelopmentOutcome.Failed)]
    [InlineData(1, DevelopmentOutcome.PartiallyPassed)]
    [InlineData(2, DevelopmentOutcome.Passed)]
    public async Task ProviderTracksToolsCapturesChangesAndUsesIndependentVerdict(int caseId, DevelopmentOutcome expected)
    {
        var sandbox = new FakeSandbox(caseId);
        var inference = new FakeInference();
        var provider = new LocalDevelopmentProvider(new DevelopmentCatalog(Configuration("fixture")), sandbox, inference);
        var spec = Spec("B01");
        var run = AutomationExecution.Develop("B01", "Add tests", JsonSerializer.Serialize(spec, DevelopmentCatalog.Json), 120,
            DateTimeOffset.Parse("2026-11-27T00:00:00Z"), "B01");
        var progress = new List<ProviderProgress>();
        var admissions = 0;
        var execution = await provider.Run(run, () => { admissions++; return Task.CompletedTask; }, update =>
        {
            progress.Add(update);
            return Task.CompletedTask;
        }, CancellationToken.None);
        var result = JsonSerializer.Deserialize<DevelopmentResult>(progress.Last().Result!, DevelopmentCatalog.Json)!;
        Assert.Equal(1, admissions);
        Assert.Equal(expected, result.Outcome);
        Assert.Equal(expected == DevelopmentOutcome.Passed, execution.Successful);
        Assert.Equal(14, result.TotalTokens);
        Assert.Equal(65536, result.ActualContextLength);
        Assert.Contains("edit the test", Assert.Single(sandbox.Commands));
        Assert.Equal(new[] { "backend-build", "functional" }, sandbox.Verifications);
        Assert.True(sandbox.Frozen && sandbox.Stopped);
        Assert.Single(result.Changes!.Files);
    }

    [Fact]
    public async Task CapturesPartialChangesWhenTheModelIsCancelled()
    {
        var sandbox = new FakeSandbox(2);
        using var cancelled = new CancellationTokenSource();
        var inference = new FakeInference(cancelled);
        var provider = new LocalDevelopmentProvider(new DevelopmentCatalog(Configuration("fixture")), sandbox, inference);
        var run = AutomationExecution.Develop("B01", "Add tests", JsonSerializer.Serialize(Spec("B01"), DevelopmentCatalog.Json),
            120, DateTimeOffset.UtcNow, "B01");
        var progress = new List<ProviderProgress>();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => provider.Run(run, () => Task.CompletedTask, update =>
        {
            progress.Add(update);
            return Task.CompletedTask;
        }, cancelled.Token));
        Assert.Contains(progress, p => p.Phase == "Workspace captured");
        Assert.True(sandbox.Frozen && sandbox.Stopped);
        Assert.Empty(sandbox.Verifications);
    }

    [Fact]
    public void CatalogPinsSixIndependentBenchmarkContracts()
    {
        var (catalog, digest) = new DevelopmentCatalog(Configuration("fixture")).Load();
        Assert.Equal(64, digest.Length);
        Assert.Equal(40, catalog.Commit.Length);
        Assert.Equal(new[] { "B01", "B02", "B03", "B04", "B05", "B06" }, catalog.Tasks.Select(t => t.Id));
        Assert.All(catalog.Tasks, t => Assert.NotEmpty(t.Acceptance));
        Assert.Contains("functional", catalog.Verification);
        Assert.False(new HermesExecutionProvider(null!).Handles(TaskKind.LocalDevelopment));
    }

    [Fact]
    public void BenchmarkEvidenceProtectsExistingTestsAndKeepsManualCriteriaVisible()
    {
        var changes = new WorkspaceChanges(["tests/Orion.Tests/DomainTests.cs"], [], "patch", false, ["tests/Orion.Tests/DomainTests.cs"]);
        var checks = new VerificationCheck[] { new("functional", true, 0, "Independent verification") };
        Assert.Equal(DevelopmentOutcome.Failed, BenchmarkEvaluation.Evaluate(Spec("B01").Benchmark, changes, checks, true).Outcome);
        Assert.Equal(DevelopmentOutcome.ManualReviewRequired, BenchmarkEvaluation.Evaluate(Spec("B02").Benchmark, changes, checks, true).Outcome);
    }

    private static IConfiguration Configuration(string path) => new ConfigurationBuilder().AddInMemoryCollection(
        new Dictionary<string, string?>
        {
            ["Developer:Enabled"] = "true",
            ["Developer:Repositories:0:Id"] = "orion", ["Developer:Repositories:0:Name"] = "ORION",
            ["Developer:Repositories:0:Path"] = path
        }).Build();

    internal static LocalModel Model { get; } = new("qwen3.5:9b", new('a', 64), "Q4_K_M");
    internal static SandboxImages Images { get; } = new("sha256:" + new string('1', 64), "sha256:" + new string('2', 64));
    internal static DevelopmentSpec Spec(string id)
    {
        var (suite, digest) = new DevelopmentCatalog(Configuration("fixture")).Load();
        return new("orion", suite.Commit, Model, Images, DevelopmentCatalog.Agent,
            new(65536, 4096, 0.2, 42, true), suite.Resources, suite.Tasks.Single(t => t.Id == id), suite.Version, digest,
            ["backend-build", "functional"], null);
    }

    private sealed class FakeInference(CancellationTokenSource? cancellation = null) : IDevelopmentInference
    {
        private int turns;
        public Task<IReadOnlyList<LocalModel>> List(CancellationToken ct) => Task.FromResult<IReadOnlyList<LocalModel>>([Model]);
        public Task<string?> Version(CancellationToken ct) => Task.FromResult<string?>("fake");
        public Task<int?> LoadedContext(string model, CancellationToken ct) => Task.FromResult<int?>(65536);

        public Task<InferenceTurn> Chat(DevelopmentSpec spec, IReadOnlyList<JsonElement> messages, CancellationToken ct)
        {
            var first = ++turns == 1;
            if (!first)
            {
                Assert.Contains(messages, m => OllamaDevelopment.Field(m, "role") == "tool");
                cancellation?.Cancel();
                ct.ThrowIfCancellationRequested();
            }
            var json = first
                ? """{"role":"assistant","content":"","tool_calls":[{"function":{"name":"shell","arguments":{"command":"edit the test"}}}]}"""
                : """{"role":"assistant","content":"Finished."}""";
            return Task.FromResult(new InferenceTurn(JsonSerializer.Deserialize<JsonElement>(json), 5, 2, 1000000));
        }
    }

    private sealed class FakeSandbox(int caseId) : IDevelopmentSandbox
    {
        public List<string> Commands { get; } = [];
        public List<string> Verifications { get; } = [];
        public bool Frozen { get; private set; }
        public bool Stopped { get; private set; }
        public Task<string> ResolveCommit(ApprovedRepository repo, string revision, CancellationToken ct) => Task.FromResult(revision);
        public Task<SandboxImages> ResolveImages(string? baseline, CancellationToken ct) => Task.FromResult(Images);
        public Task<byte[]> Archive(ApprovedRepository repository, string commit, CancellationToken ct) => Task.FromResult<byte[]>([17]);
        public Task Open(Guid id, DevelopmentSpec spec, byte[] archive, CancellationToken ct) => Task.CompletedTask;
        public Task<ProcessOutput> Shell(Guid id, string command, CancellationToken ct)
        {
            Commands.Add(command);
            return Task.FromResult(Output("edit"));
        }
        public Task<long?> PeakMemory(Guid id, CancellationToken ct) => Task.FromResult<long?>(1_000_000);
        public Task Freeze(Guid id, CancellationToken ct) { Frozen = true; return Task.CompletedTask; }
        public Task<string> Capture(Guid id, CancellationToken ct)
        {
            Assert.True(Frozen);
            return Task.FromResult("""{"files":["tests/Orion.Tests/Added.cs"],"prohibited":[],"diff":"patch","diffTruncated":false}""");
        }
        public Task<ProcessOutput> Verify(Guid id, DevelopmentSpec spec, byte[] archive, string check, CancellationToken ct)
        {
            Verifications.Add(check);
            var item = new VerificationCheck(check, check == "functional" ? caseId >= 2 : caseId >= 1, 0, "Independent evidence");
            var json = check == "functional" ? JsonSerializer.Serialize(new FunctionalChecks([item]), DevelopmentCatalog.Json)
                : JsonSerializer.Serialize(item, DevelopmentCatalog.Json);
            return Task.FromResult(Output(json));
        }
        public Task<bool> Stop(Guid id, CancellationToken ct) { Stopped = true; return Task.FromResult(true); }
        private static ProcessOutput Output(string value) => new(0, Encoding.UTF8.GetBytes(value), false, "");
    }
}
