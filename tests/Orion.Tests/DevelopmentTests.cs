using System.Net;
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
        var inference = new FakeInference(Shell("edit the test"), Text("ORION_COMPLETE\nFinished."));
        var (execution, result, _) = await Run(inference, sandbox);
        Assert.Equal(expected, result.Outcome);
        Assert.Equal(expected == DevelopmentOutcome.Passed, execution.Successful);
        Assert.Equal(CodingTermination.Completed, result.CodingTermination);
        Assert.Equal(14, result.TotalTokens);
        Assert.Equal(65536, result.ActualContextLength);
        Assert.Equal(DevelopmentCatalog.Agent, result.Agent);
        Assert.Contains("edit the test", Assert.Single(sandbox.Commands));
        Assert.Equal(new[] { "backend-build", "functional" }, sandbox.Verifications);
        Assert.True(sandbox.Frozen && sandbox.Stopped);
        Assert.Single(result.Changes!.Files);
    }

    [Fact]
    public async Task TextPlanIsPreservedAndFollowedByImplementation()
    {
        const string plan = "I found the problem. Let me add the tests:";
        var sandbox = new FakeSandbox();
        var inference = new FakeInference(Shell("git ls-files"), Text(plan), Shell("edit the test"),
            Shell("run tests", "git diff"), Text("ORION_COMPLETE\nAdded tests and reviewed the diff."));
        var (execution, result, progress) = await Run(inference, sandbox);

        Assert.True(execution.Successful);
        Assert.Equal(CodingTermination.Completed, result.CodingTermination);
        Assert.Equal(2, sandbox.Inspections);
        Assert.Equal(["git ls-files", "edit the test", "run tests", "git diff"], sandbox.Commands);
        Assert.Contains(inference.Prompts[2], m => OllamaDevelopment.Field(m, "role") == "assistant" &&
            OllamaDevelopment.Field(m, "content") == plan);
        Assert.Contains(inference.Prompts[2], m => m.TryGetProperty("tool_calls", out _) &&
            OllamaDevelopment.Field(m, "thinking") == "private reasoning");
        Assert.Contains("Use shell now to implement", LastMessage(inference, 2));
        Assert.Contains(progress, p => p.Message?.Contains("turn 2/48, input 5, output 2, finish stop, tool calls 0") == true &&
            p.Message.Contains("continuation workspace evidence missing"));
        Assert.DoesNotContain(progress, p => p.Message?.Contains("private reasoning") == true ||
            p.Result?.Contains("private reasoning") == true);
    }

    [Theory]
    [InlineData("I'll implement the changes next.")]
    [InlineData("ORION_COMPLETE\nI claim that I changed the tests.")]
    public async Task RepeatedTextWithoutChangesEndsAndSkipsBenchmarkChecks(string reply)
    {
        var inference = new FakeInference(Text(reply), Text(reply), Text(reply), Text(reply));
        var sandbox = new FakeSandbox();
        var (execution, result, progress) = await Run(inference, sandbox);

        Assert.False(execution.Successful);
        Assert.Equal(CodingTermination.NoProgress, result.CodingTermination);
        Assert.Equal(DevelopmentOutcome.Failed, result.Outcome);
        Assert.Equal(4, inference.Prompts.Count);
        Assert.Empty(result.Changes!.Files);
        Assert.Null(result.Checks);
        Assert.NotNull(result.VerificationSkippedReason);
        Assert.Empty(sandbox.Verifications);
        Assert.Contains(progress, p => p.Phase == "Verification skipped");
    }

    [Fact]
    public async Task RepeatingTheSameUnproductiveShellExchangeEndsEarly()
    {
        var inference = new FakeInference(Enumerable.Repeat(Shell("git ls-files"), 7).ToArray());
        var sandbox = new FakeSandbox();
        var (_, result, _) = await Run(inference, sandbox);

        Assert.Equal(CodingTermination.NoProgress, result.CodingTermination);
        Assert.Equal(7, sandbox.Commands.Count);
        Assert.Contains("shell commands and their results are repeating", LastMessage(inference, 4));
    }

    [Fact]
    public async Task ObservableEditsRefreshTheContinuationAllowance()
    {
        var plan = Text("I still need to finish.");
        var inference = new FakeInference(plan, plan, plan, Shell("edit the test"), plan, plan,
            Text("ORION_COMPLETE\nFinished."));
        var (execution, result, _) = await Run(inference, new FakeSandbox());

        Assert.True(execution.Successful);
        Assert.Equal(CodingTermination.Completed, result.CodingTermination);
        Assert.Equal(7, inference.Prompts.Count);
    }

    [Theory]
    [InlineData("length", true, "length")]
    [InlineData(null, true, "length inferred")]
    [InlineData(null, false, "incomplete")]
    public async Task UnfinishedGenerationCannotRunToolsOrComplete(string? reason, bool done, string diagnostic)
    {
        var clipped = Shell("run this incomplete command") with { DoneReason = reason, Done = done, OutputTokens = 4096 };
        var last = Text("ORION_COMPLETE\nClaimed finished.") with { DoneReason = reason, Done = done, OutputTokens = 4096 };
        var inference = new FakeInference(Shell("edit the test"), clipped, last, Text("ORION_COMPLETE\nActually finished."));
        var sandbox = new FakeSandbox();
        var (execution, result, progress) = await Run(inference, sandbox);

        Assert.True(execution.Successful);
        Assert.Equal("Actually finished.", result.Output);
        Assert.Equal("edit the test", Assert.Single(sandbox.Commands));
        Assert.DoesNotContain(inference.Prompts[2], m => m.GetRawText().Contains("run this incomplete command"));
        Assert.Contains(progress, p => p.Message?.Contains($"finish {diagnostic}, tool calls 1") == true);
        Assert.Contains(progress, p => p.Message?.Contains($"finish {diagnostic}, tool calls 0") == true);
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("[null]")]
    [InlineData("""[{"function":{"name":"shell","arguments":{"command":"edit the test"}}},{}]""")]
    [InlineData("""[{"function":{"name":"shell","arguments":"partial JSON"}}]""")]
    [InlineData("""[{"function":{"name":"shell","arguments":{"command":"\u0000"}}}]""")]
    [InlineData("""[{"function":{"name":"other","arguments":{"command":"edit the test"}}}]""")]
    public async Task InvalidToolBatchIsRejectedAndCanBeRetried(string calls)
    {
        var invalid = Turn(JsonSerializer.Serialize(new { role = "assistant", content = "", tool_calls = JsonSerializer.Deserialize<JsonElement>(calls) }));
        var inference = new FakeInference(invalid, Shell("edit the test"), Text("ORION_COMPLETE\nFinished."));
        var sandbox = new FakeSandbox();
        var (execution, _, _) = await Run(inference, sandbox);

        Assert.True(execution.Successful);
        Assert.Equal("edit the test", Assert.Single(sandbox.Commands));
        Assert.Contains("tool calls were invalid and none ran", LastMessage(inference, 1));
        Assert.DoesNotContain(inference.Prompts[1], m => m.TryGetProperty("tool_calls", out _));
    }

    [Fact]
    public async Task ReadOnlyTaskCompletesWithFindingsAndAnUnchangedWorkspace()
    {
        var inference = new FakeInference(Shell("git ls-files"), Text("ORION_COMPLETE\nFound the relevant files."));
        var sandbox = new FakeSandbox();
        var (execution, result, _) = await Run(inference, sandbox, Spec("B01") with { Benchmark = null, ReadOnly = true, Verification = [] });

        Assert.True(execution.Successful);
        Assert.Equal(CodingTermination.Completed, result.CodingTermination);
        Assert.Equal(DevelopmentOutcome.ManualReviewRequired, result.Outcome);
        Assert.Empty(result.Changes!.Files);
        Assert.Contains("Read-only investigation", LastMessage(inference, 0));
    }

    [Fact]
    public async Task ReadOnlyTaskCannotCompleteWithWorkspaceChanges()
    {
        var spec = Spec("B01") with { Benchmark = null, ReadOnly = true, Verification = [] };
        var inference = new FakeInference(Shell("edit the test"), Text("ORION_COMPLETE\nFinished."), Text("ORION_COMPLETE\nFinished."));
        var (execution, result, _) = await Run(inference, new FakeSandbox(), spec with { Limits = spec.Limits with { Turns = 3 } });

        Assert.False(execution.Successful);
        Assert.Equal(DevelopmentOutcome.Failed, result.Outcome);
        Assert.Equal(CodingTermination.TurnBudgetExhausted, result.CodingTermination);
        Assert.Single(result.Changes!.Files);
        Assert.Contains("Restore your workspace edits", LastMessage(inference, 2));
    }

    [Fact]
    public async Task TurnBudgetPreservesPartialChangesAndRunsIndependentChecks()
    {
        var spec = Spec("B01");
        var inference = new FakeInference(Shell("edit the test"), Text("I need to run tests."));
        var sandbox = new FakeSandbox();
        var (execution, result, _) = await Run(inference, sandbox, spec with { Limits = spec.Limits with { Turns = 2 } });

        Assert.False(execution.Successful);
        Assert.Equal(CodingTermination.TurnBudgetExhausted, result.CodingTermination);
        Assert.Equal(DevelopmentOutcome.PartiallyPassed, result.Outcome);
        Assert.Equal(2, inference.Prompts.Count);
        Assert.Single(result.Changes!.Files);
        Assert.Equal(spec.Verification, sandbox.Verifications);
    }

    [Fact]
    public async Task ProhibitedChangesStillBlockIndependentChecks()
    {
        var spec = Spec("B01");
        var inference = new FakeInference(Shell("edit prohibited file"), Text("ORION_COMPLETE\nChanged source."));
        var sandbox = new FakeSandbox();
        var (_, result, _) = await Run(inference, sandbox, spec with { Limits = spec.Limits with { Turns = 2 } });

        Assert.Equal(DevelopmentOutcome.Failed, result.Outcome);
        Assert.Equal("src/Orion/Program.cs", Assert.Single(result.Changes!.Prohibited));
        Assert.Empty(sandbox.Verifications);
    }

    [Fact]
    public async Task FinalCaptureRemainsAuthoritativeAfterTheModelCompletes()
    {
        var inference = new FakeInference(Shell("edit the test"), Text("ORION_COMPLETE\nFinished."));
        var sandbox = new FakeSandbox { RevertBeforeCapture = true };
        var (execution, result, _) = await Run(inference, sandbox);

        Assert.Equal(CodingTermination.Completed, result.CodingTermination);
        Assert.False(execution.Successful);
        Assert.Equal(DevelopmentOutcome.Failed, result.Outcome);
        Assert.Empty(result.Changes!.Files);
        Assert.Empty(sandbox.Verifications);
    }

    [Fact]
    public async Task CancellationDuringContinuationCapturesPartialChanges()
    {
        var sandbox = new FakeSandbox(2);
        using var cancelled = new CancellationTokenSource();
        var inference = new FakeInference(Shell("edit the test"), Text("I'll continue with tests."))
        {
            BeforeReply = index => { if (index == 2) cancelled.Cancel(); }
        };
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
        Assert.Contains("Finish the requested edits", LastMessage(inference, 2));
        var result = Result(progress);
        Assert.Equal(CodingTermination.Interrupted, result.CodingTermination);
        Assert.Single(result.Changes!.Files);
        Assert.True(sandbox.Frozen && sandbox.Stopped);
        Assert.Empty(sandbox.Verifications);
    }

    [Fact]
    public async Task DistinguishesModelErrorsFromInfrastructureErrorsAndCapturesBoth()
    {
        var model = new FakeInference(Shell("edit the test"), Text("") with { DoneReason = "error" });
        var (_, result, _) = await Run(model, new FakeSandbox());
        Assert.Equal(CodingTermination.ModelError, result.CodingTermination);
        Assert.Single(result.Changes!.Files);

        var infrastructure = new FakeInference(Shell("edit the test"))
        {
            BeforeReply = index => { if (index == 1) throw new DevelopmentFailure("Infrastructure unavailable."); }
        };
        var sandbox = new FakeSandbox();
        var provider = new LocalDevelopmentProvider(new DevelopmentCatalog(Configuration("fixture")), sandbox, infrastructure);
        var progress = new List<ProviderProgress>();
        await Assert.ThrowsAsync<DevelopmentFailure>(() => provider.Run(Execution(Spec("B01")), () => Task.CompletedTask, Observer(progress),
            CancellationToken.None));
        result = Result(progress);
        Assert.Equal(CodingTermination.InfrastructureError, result.CodingTermination);
        Assert.Equal(DevelopmentOutcome.InfrastructureError, result.Outcome);
        Assert.Single(result.Changes!.Files);
        Assert.True(sandbox.Frozen && sandbox.Stopped);
    }

    [Fact]
    public async Task OllamaChatReportsGenerationMetadataAndRetainsThePinnedOptions()
    {
        using var handler = new OllamaHandler("""
            {"message":{"role":"assistant","content":"A plan"},"done":true,"done_reason":"length",
            "prompt_eval_count":123,"eval_count":4096,"eval_duration":1000000}
            """);
        var spec = Spec("B01");
        var turn = await new OllamaDevelopment(handler).Chat(spec, [], CancellationToken.None);

        Assert.Equal("length", turn.DoneReason);
        Assert.True(turn.Done);
        Assert.Equal(123, turn.InputTokens);
        Assert.Equal(4096, turn.OutputTokens);
        Assert.Equal(1000000, turn.GenerationNs);
        Assert.Equal(spec.Inference.OutputTokens, handler.Request.GetProperty("options").GetProperty("num_predict").GetInt32());
        Assert.Equal(spec.Inference.Think, handler.Request.GetProperty("think").GetBoolean());
    }

    [Fact]
    public async Task ContextCompactionPreservesTheLatestContinuationAndWholeToolExchanges()
    {
        var spec = Spec("B01") with { Inference = new(4096, 1024, 0.2, 42, true) };
        var oversized = "ls #" + new string('a', 8192);
        var inference = new FakeInference(Shell(oversized), Shell("git ls-files"), Text("I will edit the tests."),
            Shell("edit the test"), Text("ORION_COMPLETE\nFinished."));
        var (execution, _, progress) = await Run(inference, new FakeSandbox(), spec);

        Assert.True(execution.Successful);
        var prompt = inference.Prompts[3];
        Assert.Equal(["system", "user", "assistant", "tool", "assistant", "user"], prompt.Select(m => OllamaDevelopment.Field(m, "role")));
        Assert.DoesNotContain(prompt, m => m.GetRawText().Contains(oversized));
        Assert.Contains("Use shell now to implement", LastMessage(inference, 3));
        Assert.Contains(progress, p => p.Message?.Contains("context rounds omitted 1") == true);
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
        Assert.Equal(DevelopmentOutcome.Failed, BenchmarkEvaluation.Evaluate(Spec("B01").Benchmark, changes, checks, CodingTermination.Completed).Outcome);
        Assert.Equal(DevelopmentOutcome.ManualReviewRequired, BenchmarkEvaluation.Evaluate(Spec("B02").Benchmark, changes, checks, CodingTermination.Completed).Outcome);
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

    private static AutomationExecution Execution(DevelopmentSpec spec) => AutomationExecution.Develop("Test development run", "Inspect the repository",
        JsonSerializer.Serialize(spec, DevelopmentCatalog.Json), 120, DateTimeOffset.UtcNow, spec.Benchmark?.Id);

    private static async Task<(ProviderResult Execution, DevelopmentResult Result, List<ProviderProgress> Progress)> Run(
        FakeInference inference, FakeSandbox sandbox, DevelopmentSpec? spec = null)
    {
        var provider = new LocalDevelopmentProvider(new DevelopmentCatalog(Configuration("fixture")), sandbox, inference);
        var progress = new List<ProviderProgress>();
        var admissions = 0;
        var execution = await provider.Run(Execution(spec ?? Spec("B01")), () => { admissions++; return Task.CompletedTask; },
            Observer(progress), CancellationToken.None);
        Assert.Equal(1, admissions);
        return (execution, Result(progress), progress);
    }

    private static Func<ProviderProgress, Task> Observer(List<ProviderProgress> progress) => update =>
    {
        progress.Add(update);
        return Task.CompletedTask;
    };

    private static DevelopmentResult Result(List<ProviderProgress> progress) =>
        JsonSerializer.Deserialize<DevelopmentResult>(progress.Last().Result!, DevelopmentCatalog.Json)!;

    private static string? LastMessage(FakeInference inference, int index) => OllamaDevelopment.Field(inference.Prompts[index][^1], "content");
    private static InferenceTurn Turn(string json) => new(JsonSerializer.Deserialize<JsonElement>(json), 5, 2, 1000000, "stop", true);
    private static InferenceTurn Text(string content) => Turn(JsonSerializer.Serialize(new { role = "assistant", content, thinking = "private reasoning" }));
    private static InferenceTurn Shell(params string[] commands) => Turn(JsonSerializer.Serialize(new
    {
        role = "assistant", content = "", thinking = "private reasoning",
        tool_calls = commands.Select(command => new { function = new { name = "shell", arguments = new { command } } })
    }));

    private sealed class FakeInference(params InferenceTurn[] replies) : IDevelopmentInference
    {
        public List<IReadOnlyList<JsonElement>> Prompts { get; } = [];
        public Action<int>? BeforeReply { get; init; }
        public Task<IReadOnlyList<LocalModel>> List(CancellationToken ct) => Task.FromResult<IReadOnlyList<LocalModel>>([Model]);
        public Task<string?> Version(CancellationToken ct) => Task.FromResult<string?>("fake");
        public Task<int?> LoadedContext(string model, CancellationToken ct) => Task.FromResult<int?>(65536);

        public Task<InferenceTurn> Chat(DevelopmentSpec spec, IReadOnlyList<JsonElement> messages, CancellationToken ct)
        {
            var index = Prompts.Count;
            Prompts.Add(messages);
            BeforeReply?.Invoke(index);
            ct.ThrowIfCancellationRequested();
            return Task.FromResult(replies[index]);
        }
    }

    private sealed class OllamaHandler(string response) : HttpMessageHandler, IHttpClientFactory
    {
        public JsonElement Request { get; private set; }

        public HttpClient CreateClient(string name) => new(this, disposeHandler: false) { BaseAddress = new("http://localhost/") };

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Request = JsonSerializer.Deserialize<JsonElement>(await request.Content!.ReadAsStringAsync(ct));
            return new(HttpStatusCode.OK) { Content = new StringContent(response, Encoding.UTF8, "application/json") };
        }
    }

    private sealed class FakeSandbox(int caseId = 2) : IDevelopmentSandbox
    {
        private readonly HashSet<string> files = new(StringComparer.Ordinal);
        public List<string> Commands { get; } = [];
        public List<string> Verifications { get; } = [];
        public int Inspections { get; private set; }
        public bool RevertBeforeCapture { get; init; }
        public bool Frozen { get; private set; }
        public bool Stopped { get; private set; }
        public Task<string> ResolveCommit(ApprovedRepository repo, string revision, CancellationToken ct) => Task.FromResult(revision);
        public Task<SandboxImages> ResolveImages(string? baseline, CancellationToken ct) => Task.FromResult(Images);
        public Task<byte[]> Archive(ApprovedRepository repository, string commit, CancellationToken ct) => Task.FromResult<byte[]>([17]);
        public Task Open(Guid id, DevelopmentSpec spec, byte[] archive, CancellationToken ct) => Task.CompletedTask;
        public Task<ProcessOutput> Shell(Guid id, string command, CancellationToken ct)
        {
            Commands.Add(command);
            if (command == "edit the test")
                files.Add("tests/Orion.Tests/Added.cs");
            if (command == "edit prohibited file")
                files.Add("src/Orion/Program.cs");
            return Task.FromResult(Output("shell output"));
        }
        public Task<string> InspectChanges(Guid id, CancellationToken ct)
        {
            Assert.False(Frozen);
            Inspections++;
            return Task.FromResult(Changes());
        }
        public Task<long?> PeakMemory(Guid id, CancellationToken ct) => Task.FromResult<long?>(1_000_000);
        public Task Freeze(Guid id, CancellationToken ct)
        {
            Frozen = true;
            if (RevertBeforeCapture)
                files.Clear();
            return Task.CompletedTask;
        }
        public Task<string> Capture(Guid id, CancellationToken ct)
        {
            Assert.True(Frozen);
            return Task.FromResult(Changes());
        }
        private string Changes() => JsonSerializer.Serialize(new WorkspaceChanges(files.ToArray(), [], string.Join('\n', files), false), DevelopmentCatalog.Json);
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
