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
        var root = RepositoryRoot();
        var commit = new DevelopmentCatalog(Configuration(root)).Load().Suite.Commit;
        var repository = new ApprovedRepository("orion", "ORION", root);
        var sandbox = new DockerDevelopmentSandbox(Configuration(root));
        Assert.Equal(commit, await sandbox.ResolveCommit(repository, commit, CancellationToken.None));
        var data = await sandbox.Archive(repository, commit, CancellationToken.None);
        var tar = Encoding.UTF8.GetString(data);
        Assert.Contains("src/Orion/Program.cs", tar);
        Assert.DoesNotContain("web/src/Developer.tsx", tar);
    }

    [DeveloperDockerFact]
    public async Task RealSandboxRejectsBadEditsAndFeedsCompilerErrorsBackForRepair()
    {
        var settings = Configuration(RepositoryRoot());
        var sandbox = new DockerDevelopmentSandbox(settings);
        var benchmark = Spec("B01");
        using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        var spec = benchmark with { Benchmark = null, DefinitionDigest = null, DefinitionVersion = null,
            Verification = ["backend-build", "candidate-tests"], Images = await sandbox.ResolveImages(benchmark.Commit, deadline.Token) };
        var inference = new FakeInference(
            Shell("printf '\ninternal static class OrionRepairFixture { internal const int Value = ; }\n' >> src/Orion/Program.cs"),
            Tool("""{"path":"src/Orion/Program.cs","old_text":"OrionRepairFixtureTypo","new_text":"accidental edit"}"""),
            Text("ORION_COMPLETE\nSubmitted the initial code."),
            Tool("""{"path":"src/Orion/Program.cs","old_text":"internal const int Value = ;","new_text":"internal const int Value = 0;"}"""),
            Text("ORION_COMPLETE\nRepaired the code."));
        var provider = new LocalDevelopmentProvider(new DevelopmentCatalog(settings), sandbox, inference);
        var progress = new List<ProviderProgress>();
        var execution = await provider.Run(Execution(spec, 180), () => Task.CompletedTask, Observer(progress), deadline.Token);
        var result = Result(progress);

        Assert.True(execution.Successful, result.ReviewReason);
        Assert.Equal(CodingTermination.Completed, result.CodingTermination);
        Assert.Equal(new[] { "Failed", "Passed" }, result.CodingVerification!.Select(a => a.Status));
        Assert.Equal(1, result.Coding!.ToolFailures);
        Assert.Contains(inference.Prompts[2], m => OllamaDevelopment.Field(m, "content")?.Contains("must match exactly once") == true);
        Assert.Contains("error CS1525", LastMessage(inference, 3));
        Assert.Equal("src/Orion/Program.cs", Assert.Single(result.Changes!.Files));
        Assert.Contains("internal const int Value = 0;", result.Changes.Diff);
        Assert.DoesNotContain("accidental edit", result.Changes.Diff);
        Assert.All(result.Checks!, check => Assert.True(check.Passed, check.Output));
    }

    [DeveloperDockerFact]
    public async Task CapturingAReplacedWorkspaceRootCannotReadFromTheEvaluatorImage()
    {
        var settings = Configuration(RepositoryRoot());
        var sandbox = new DockerDevelopmentSandbox(settings);
        var baseline = Spec("B01");
        using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        var spec = baseline with { Benchmark = null, Verification = ["backend-build"],
            Images = await sandbox.ResolveImages(baseline.Commit, deadline.Token), Limits = baseline.Limits with { Turns = 2 } };
        var inference = new FakeInference(Shell("mv /work/repo /work/original-repo && ln -s /opt/orion /work/repo"),
            Text("ORION_COMPLETE\nFinished."));
        var progress = new List<ProviderProgress>();
        var provider = new LocalDevelopmentProvider(new DevelopmentCatalog(settings), sandbox, inference);
        await provider.Run(Execution(spec), () => Task.CompletedTask, Observer(progress), deadline.Token);
        var result = Result(progress);

        Assert.Equal("workspace root", Assert.Single(result.Changes!.Prohibited));
        Assert.DoesNotContain("checks.py", result.Changes.Files);
        Assert.Empty(result.CodingVerification!);
        Assert.NotNull(result.VerificationSkippedReason);
        Assert.Null(result.Checks);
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
        Assert.Equal(["backend-build"], Assert.Single(sandbox.CandidateVerifications));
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
        Assert.Contains(inference.Prompts[2], m => m.TryGetProperty("tool_calls", out _));
        Assert.DoesNotContain(inference.Prompts[2], m => OllamaDevelopment.Field(m, "thinking") is not null);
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
        Assert.Equal(diagnostic == "incomplete" ? 0 : 2, result.Coding!.GenerationLimitHits);
        Assert.Equal(8196, result.OutputTokens);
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
    [InlineData("""[{"function":{"name":"replace_text","arguments":{"path":"../outside","old_text":"old","new_text":"new"}}}]""")]
    [InlineData("""[{"function":{"name":"replace_text","arguments":{"path":"src/File.cs","old_text":"old"}}}]""")]
    [InlineData("""[{"function":{"name":"replace_text","arguments":{"path":"src/File.cs","old_text":"","new_text":"new"}}}]""")]
    [InlineData("""[{"function":{"name":"replace_text","arguments":{"path":"src/File.cs","old_text":"old","new_text":"new","new_text":"again"}}}]""")]
    [InlineData("""[{"function":{"name":"replace_text","arguments":{"path":"src/File.cs","old_text":"old","new_text":"\uD800"}}}]""")]
    [InlineData("""[{"function":{"name":"read_file","arguments":{"path":"src/File.cs","start_line":200,"end_line":5}}}]""")]
    [InlineData("""[{"function":{"name":"read_file","arguments":{"path":"src/File.cs","start_line":"1","end_line":5}}}]""")]
    [InlineData("""[{"function":{"name":"read_file","arguments":{"path":"","start_line":1,"end_line":5}}}]""")]
    [InlineData("""[{"function":{"name":"replace_text","arguments":{"path":"","old_text":"old","new_text":"new"}}}]""")]
    [InlineData("""[{"function":{"name":"list_files","arguments":{"path":null}}}]""")]
    [InlineData("""[{"function":{"name":"list_files","arguments":{"path":" "}}}]""")]
    [InlineData("""[{"function":{"name":"git_diff","arguments":{"path":"../src"}}}]""")]
    public async Task InvalidToolBatchIsRejectedAndCanBeRetried(string calls)
    {
        var invalid = Turn("{\"role\":\"assistant\",\"content\":\"\",\"tool_calls\":" + calls + "}");
        var inference = new FakeInference(invalid, Shell("edit the test"), Text("ORION_COMPLETE\nFinished."));
        var sandbox = new FakeSandbox();
        var (execution, result, _) = await Run(inference, sandbox);

        Assert.True(execution.Successful);
        Assert.Equal("edit the test", Assert.Single(sandbox.Commands));
        Assert.Empty(sandbox.Edits);
        Assert.Equal(1, result.Coding!.ToolFailures);
        Assert.Equal(1, result.Coding.RejectedToolBatches);
        Assert.Contains("tool calls were invalid and none ran", LastMessage(inference, 1));
        Assert.DoesNotContain(inference.Prompts[1], m => m.TryGetProperty("tool_calls", out _));
    }

    [Fact]
    public async Task DispatchesTheEmptyScopeReturnedByQwenOnOllama04019()
    {
        // Captured from the local Qwen response. The call ID is replaced with a fixture value.
        using var handler = new OllamaHandler("""
            {"message":{"role":"assistant","content":"","tool_calls":[
              {"id":"call_fixture","function":{"index":0,"name":"list_files","arguments":{"path":""}}}]},
              "done":true,"done_reason":"stop","prompt_eval_count":1131}
            """);
        var spec = Spec("B01") with { Benchmark = null, ReadOnly = true, Verification = [] };
        var rootList = await new OllamaDevelopment(handler).Chat(spec, [], CancellationToken.None);
        var inference = new FakeInference(rootList, Text("ORION_COMPLETE\nFound the tracked files."));
        var sandbox = new FakeSandbox();
        var (execution, result, _) = await Run(inference, sandbox, spec);

        var call = Assert.Single(sandbox.Edits);
        Assert.Equal("list_files", call.Name);
        Assert.Empty(call.Arguments.EnumerateObject());
        Assert.Equal("call_fixture", OllamaDevelopment.Field(inference.Prompts[1][^1], "tool_call_id"));
        Assert.Equal("{}", inference.Prompts[1][^2].GetProperty("tool_calls")[0].GetProperty("function")
            .GetProperty("arguments").GetRawText());
        Assert.True(execution.Successful);
        Assert.Equal(0, result.Coding!.RejectedToolBatches);

        var definitions = handler.Request.GetProperty("tools").EnumerateArray().Select(t => t.GetProperty("function"))
            .ToDictionary(t => t.GetProperty("name").GetString()!, t => t.GetProperty("parameters"));
        Assert.Empty(definitions["list_files"].GetProperty("required").EnumerateArray());
        Assert.Equal(0, definitions["list_files"].GetProperty("properties").GetProperty("path").GetProperty("minLength").GetInt32());
        Assert.Contains(definitions["read_file"].GetProperty("required").EnumerateArray(), p => p.GetString() == "path");
        Assert.Equal(1, definitions["read_file"].GetProperty("properties").GetProperty("path").GetProperty("minLength").GetInt32());
        Assert.False(definitions["shell"].GetProperty("additionalProperties").GetBoolean());
    }

    [Theory]
    [InlineData("search", """{"text":"README","path":""}""", """{"text":"README"}""")]
    [InlineData("git_diff", """{"path":""}""", "{}")]
    [InlineData("git_diff", "{}", "{}")]
    [InlineData("list_files", """{"path":"src/Orion"}""", """{"path":"src/Orion"}""")]
    public async Task NormalizesOnlyEmptyOptionalScopes(string name, string arguments, string expected)
    {
        var spec = Spec("B01") with { Benchmark = null, ReadOnly = true, Verification = [] };
        var inference = new FakeInference(Tool(arguments, name), Text("ORION_COMPLETE\nFinished."));
        var sandbox = new FakeSandbox();
        var (execution, _, _) = await Run(inference, sandbox, spec);

        Assert.True(execution.Successful);
        Assert.Equal(expected, Assert.Single(sandbox.Edits).Arguments.GetRawText());
    }

    [Fact]
    public async Task RepeatedToolRejectionReportsSafeArgumentShapeAndStopsWithADistinctReason()
    {
        var invalid = Tool("""{"path":"../private_fixture_path","start_line":1,"end_line":5}""", "read_file");
        var inference = new FakeInference(invalid, invalid, invalid, invalid);
        var sandbox = new FakeSandbox();
        var (execution, result, progress) = await Run(inference, sandbox);

        Assert.False(execution.Successful);
        Assert.Equal(CodingTermination.ToolCallsRejected, result.CodingTermination);
        Assert.Equal(DevelopmentOutcome.Failed, result.Outcome);
        Assert.Contains("failed validation", result.ReviewReason);
        Assert.Equal(4, result.Coding!.RejectedToolBatches);
        Assert.Empty(sandbox.Commands);
        Assert.Empty(sandbox.Edits);
        Assert.Contains("Use a repository-relative source path", LastMessage(inference, 1));
        Assert.Contains("""{"command":"git ls-files"}""", LastMessage(inference, 2));
        var logs = string.Join('\n', progress.Select(p => p.Message));
        Assert.Contains("Call 1 (read_file), arguments object [path:string, start_line:number, end_line:number]", logs);
        Assert.Contains("continuation invalid tool calls", logs);
        Assert.DoesNotContain("private_fixture_path", logs);
        Assert.DoesNotContain("edit-1", logs);
    }

    [Fact]
    public async Task RejectionDiagnosticsRedactUnknownToolNamesAndArgumentKeys()
    {
        var invalidName = Tool("""{"private_fixture_key":"private_fixture_value"}""", "private_fixture_tool");
        var invalidField = Tool("""{"private_fixture_key":"private_fixture_value"}""", "list_files");
        var inference = new FakeInference(invalidName, invalidField, Shell("edit the test"), Text("ORION_COMPLETE\nFinished."));
        var (execution, result, progress) = await Run(inference, new FakeSandbox());

        Assert.True(execution.Successful);
        Assert.Equal(2, result.Coding!.RejectedToolBatches);
        var logs = string.Join('\n', progress.Select(p => p.Message));
        Assert.Contains("(unknown tool), arguments object [<unexpected>:string]", logs);
        Assert.Contains("(list_files), arguments object [<unexpected>:string]", logs);
        Assert.Contains("Allowed fields are path", LastMessage(inference, 2));
        Assert.DoesNotContain("private_fixture_", logs);
        Assert.DoesNotContain("private_fixture_", LastMessage(inference, 1));
        Assert.DoesNotContain("private_fixture_", LastMessage(inference, 2));
    }

    [Fact]
    public async Task AValidToolCallBreaksTheRejectionStreakAndAllowsNormalProgress()
    {
        var invalid = Tool("""{"path":null}""", "list_files");
        var inference = new FakeInference(invalid, invalid, invalid, Tool("""{"path":""}""", "list_files"),
            Text("I found the relevant files."), Shell("edit the test"), Text("ORION_COMPLETE\nFinished."));
        var sandbox = new FakeSandbox();
        var (execution, result, _) = await Run(inference, sandbox);

        Assert.True(execution.Successful);
        Assert.Equal(CodingTermination.Completed, result.CodingTermination);
        Assert.Equal(3, result.Coding!.RejectedToolBatches);
        Assert.Equal("list_files", Assert.Single(sandbox.Edits).Name);
        Assert.Equal("edit the test", Assert.Single(sandbox.Commands));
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

        Assert.Equal(CodingTermination.VerificationInvalidated, result.CodingTermination);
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
        Assert.Equal(spec.Inference!.OutputTokens, handler.Request.GetProperty("options").GetProperty("num_predict").GetInt32());
        Assert.Equal(spec.Inference.Think, handler.Request.GetProperty("think").GetBoolean());
        Assert.False(handler.Request.GetProperty("truncate").GetBoolean());
        Assert.False(handler.Request.GetProperty("shift").GetBoolean());
    }

    [Fact]
    public async Task ContextCompactionPreservesTheLatestContinuationAndWholeToolExchanges()
    {
        var spec = Spec("B01") with { Inference = new(8192, 1024, 0.2, 42, true) };
        var commands = Enumerable.Range(0, 12).Select(i => $"read range {i}").ToArray();
        var inference = new FakeInference([Shell("edit the test"), Text("I will preserve validation and add tests."),
            .. commands.Select(c => Shell(c)), Text("I will review the test diff."), Text("ORION_COMPLETE\nFinished.")])
        {
            PromptTokens = ApproximatePromptTokens
        };
        var sandbox = new FakeSandbox { ShellOutput = command => command.StartsWith("read range") ? new string('<', 3500) : "ok" };
        var (execution, result, progress) = await Run(inference, sandbox, spec);

        Assert.True(execution.Successful);
        Assert.True(result.Coding!.Compactions > 0);
        var prompt = inference.Prompts[^1];
        Assert.Equal("system", OllamaDevelopment.Field(prompt[0], "role"));
        Assert.Contains("Inspect the repository", OllamaDevelopment.Field(prompt[1], "content"));
        Assert.Contains(prompt, m => OllamaDevelopment.Field(m, "content")?.Contains("Workspace files changed (1): tests/Orion.Tests/Added.cs") == true);
        Assert.DoesNotContain(prompt, m => m.TryGetProperty("tool_calls", out _) && m.GetRawText().Contains("read range 0"));
        Assert.Contains(prompt, m => m.TryGetProperty("tool_calls", out _) && m.GetRawText().Contains("read range 11"));
        Assert.Equal(prompt.Count(m => m.TryGetProperty("tool_calls", out _)), prompt.Count(m => OllamaDevelopment.Field(m, "role") == "tool"));
        Assert.Contains("Finish the requested edits", LastMessage(inference, inference.Prompts.Count - 1));
        Assert.Contains(progress, p => p.Message?.Contains("reserved output 1024") == true);
        Assert.All(inference.Prompts, p => Assert.InRange(ApproximatePromptTokens(p) + 1024, 0, 8192));
    }

    [Fact]
    public async Task MeasuredContextRetainsToolExchangesBeyondTheOldByteLimit()
    {
        var commands = Enumerable.Range(0, 13).Select(i => $"read range {i}").ToArray();
        var inference = new FakeInference([.. commands.Select(c => Shell(c)), Shell("edit the test"),
            Text("ORION_COMPLETE\nFinished.")]) { PromptTokens = ApproximatePromptTokens };
        var sandbox = new FakeSandbox { ShellOutput = command => command.StartsWith("read range") ? new string('<', 4400) : "ok" };
        var (_, result, _) = await Run(inference, sandbox);

        Assert.Equal(0, result.Coding!.OmittedRounds);
        Assert.InRange(result.Coding.ReportedPromptTokens!.Value, 10_000, 20_000);
        Assert.Equal(result.Coding.ReportedPromptTokens / 65536d, result.Coding.ContextUtilization);
        Assert.Contains(inference.Prompts[^1], m => m.TryGetProperty("tool_calls", out _) && m.GetRawText().Contains("read range 0"));
    }

    [Fact]
    public async Task OutOfContextResultCannotApplyItsToolCalls()
    {
        var spec = Spec("B01") with { Inference = new(4096, 1024, 0.2, 42, true) };
        var inference = new FakeInference(Shell("edit the test") with { InputTokens = 3500 });
        var sandbox = new FakeSandbox();
        var (_, result, _) = await Run(inference, sandbox, spec);

        Assert.Equal(CodingTermination.ContextBudgetExhausted, result.CodingTermination);
        Assert.Empty(sandbox.Commands);
        Assert.Equal(3500, result.InputTokens);
    }

    [Fact]
    public async Task ExtendedGenerationLimitIsRespectedAndRecorded()
    {
        var spec = Spec("B01");
        spec = spec with { Profile = "extended", Inference = spec.Inference! with { OutputTokens = 8192 },
            Limits = spec.Limits with { Turns = 100, OutputTokens = 8192 } };
        var inference = new FakeInference(Shell("edit the test") with { DoneReason = null, OutputTokens = 4096 },
            Shell("ignore clipped edit") with { DoneReason = null, OutputTokens = 8192 }, Text("ORION_COMPLETE\nFinished."));
        var sandbox = new FakeSandbox();
        var (_, result, progress) = await Run(inference, sandbox, spec);

        Assert.Equal(CodingTermination.Completed, result.CodingTermination);
        Assert.Equal("edit the test", Assert.Single(sandbox.Commands));
        Assert.Equal(12290, result.OutputTokens);
        Assert.Equal(1, result.Coding!.GenerationLimitHits);
        Assert.Equal(97, result.Coding.RemainingTurns);
        Assert.Contains(progress, p => p.Message?.Contains("reserved output 8192") == true);
    }

    [Fact]
    public async Task CandidateBuildFailureReturnsCompilerErrorsAndAcceptsARepair()
    {
        var spec = Spec("B01") with { Verification = ["functional", "baseline-tests", "frontend-build", "backend-build", "candidate-tests"] };
        var inference = new FakeInference(Shell("edit invalid code"), Text("ORION_COMPLETE\nChanged the workspace."),
            Tool("""{"path":"tests/Orion.Tests/Added.cs","old_text":"invalid","new_text":"valid"}"""),
            Text("ORION_COMPLETE\nRepaired the code."));
        var sandbox = new FakeSandbox();
        var (execution, result, progress) = await Run(inference, sandbox, spec);

        Assert.True(execution.Successful);
        Assert.Equal(CodingTermination.Completed, result.CodingTermination);
        Assert.Equal(new[] { "Failed", "Passed" }, result.CodingVerification!.Select(a => a.Status));
        Assert.Equal(1, result.Coding!.RepairAttempts);
        Assert.All(sandbox.CandidateVerifications, c => Assert.Equal(["backend-build", "frontend-build", "candidate-tests"], c));
        Assert.Equal(spec.Verification, sandbox.Verifications);
        Assert.Contains("Added.cs(2,3): error CS1003", LastMessage(inference, 2));
        Assert.DoesNotContain("Independent evidence", string.Join('\n', inference.Prompts.SelectMany(p => p).Select(m => m.GetRawText())));
        Assert.Equal("replace_text", Assert.Single(sandbox.Edits).Name);
        var paired = inference.Prompts[^1].Single(m => OllamaDevelopment.Field(m, "tool_name") == "replace_text");
        Assert.Equal("edit-1", OllamaDevelopment.Field(paired, "tool_call_id"));
        Assert.Contains(progress, p => p.Phase == "Repairing");
    }

    [Fact]
    public async Task RepeatedRejectedRepairsStopAndKeepTheLatestPatch()
    {
        var finish = Text("ORION_COMPLETE\nFinished.");
        var inference = new FakeInference(Shell("edit invalid code"), finish, Shell("edit invalid code v2"), finish,
            Shell("edit invalid code v3"), finish);
        var sandbox = new FakeSandbox();
        var (_, result, _) = await Run(inference, sandbox);

        Assert.Equal(CodingTermination.VerificationFailed, result.CodingTermination);
        Assert.Equal(DevelopmentOutcome.Failed, result.Outcome);
        Assert.Equal(3, result.CodingVerification!.Length);
        Assert.Equal(2, result.Coding!.RepairAttempts);
        Assert.Contains("edit invalid code v3", result.Changes!.Diff);
        Assert.Equal(["backend-build", "functional"], sandbox.Verifications);
    }

    [Fact]
    public async Task ReservedTurnsForceVerificationWhileRepairIsStillPossible()
    {
        var spec = Spec("B01");
        spec = spec with { Limits = spec.Limits with { Turns = 6 } };
        var sandbox = new FakeSandbox();
        var inference = new FakeInference(Shell("edit invalid code"), Shell("read A"), Shell("read B"), Shell("read C"),
            Shell("edit the test"), Text("ORION_COMPLETE\nFinished."))
        {
            BeforeReply = index => Assert.Equal(index < 4 ? 0 : 1, sandbox.CandidateVerifications.Count)
        };
        var (execution, result, _) = await Run(inference, sandbox, spec);

        Assert.True(execution.Successful);
        Assert.Equal(2, result.Coding!.ReservedTurns);
        Assert.Equal(0, result.Coding.RemainingTurns);
        Assert.Equal(2, sandbox.CandidateVerifications.Count);
        Assert.Contains("Candidate verification failed", LastMessage(inference, 4));
    }

    [Fact]
    public async Task CodingTimeReserveTriggersCandidateVerificationBeforeTheHardDeadline()
    {
        var clock = new TestClock();
        var sandbox = new FakeSandbox();
        var inference = new FakeInference(Shell("edit invalid code"), Shell("edit the test"), Text("ORION_COMPLETE\nFinished."))
        {
            BeforeReply = index => { if (index == 0) clock.Advance(TimeSpan.FromSeconds(74)); }
        };
        var (execution, result, _) = await Run(inference, sandbox, clock: clock);

        Assert.True(execution.Successful);
        Assert.Equal(new[] { "Failed", "Passed" }, result.CodingVerification!.Select(a => a.Status));
        Assert.Contains("Candidate verification failed", LastMessage(inference, 1));
    }

    [Fact]
    public async Task CandidateVerificationTimeoutKeepsChangesAndStillRunsIndependentChecks()
    {
        var sandbox = new FakeSandbox { BeforeCandidate = ct => Task.Delay(Timeout.Infinite, ct) };
        var inference = new FakeInference(Shell("edit the test"), Text("ORION_COMPLETE\nFinished."));
        var (_, result, _) = await Run(inference, sandbox, timeout: 3);

        Assert.Equal(CodingTermination.VerificationTimedOut, result.CodingTermination);
        Assert.Equal("Timed out", Assert.Single(result.CodingVerification!).Status);
        Assert.Single(result.Changes!.Files);
        Assert.Equal(["backend-build", "functional"], sandbox.Verifications);
    }

    [Fact]
    public async Task UnconfiguredChangeTaskRequiresManualReview()
    {
        var sandbox = new FakeSandbox();
        var inference = new FakeInference(Shell("edit the test"), Text("ORION_COMPLETE\nFinished."));
        var (_, result, _) = await Run(inference, sandbox, Spec("B01") with { Benchmark = null, Verification = [] });
        Assert.Equal(DevelopmentOutcome.ManualReviewRequired, result.Outcome);
        Assert.Contains("no configured automated verification", result.ReviewReason);
        Assert.Empty(sandbox.CandidateVerifications);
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

    [Fact]
    public void BenchmarkRejectionNamesTheIneligibleFileAndScope()
    {
        var changes = new WorkspaceChanges(["dummy.txt"], [], "patch", false);
        var (outcome, reason) = BenchmarkEvaluation.Evaluate(Spec("B03").Benchmark, changes, [], CodingTermination.Completed);
        Assert.Equal(DevelopmentOutcome.Failed, outcome);
        Assert.Contains("eligible source and C# test files", reason);
        Assert.Contains("dummy.txt", reason);
    }

    [Fact]
    public async Task CodexLocalUsesOnlyTheSandboxAndTheSameIndependentEvaluator()
    {
        var spec = CodexSpec();
        var process = CodexFixture(spec, """
            {"id":10,"method":"command/exec","params":{"command":["private_host_command"]}}
            {"id":11,"method":"item/tool/call","params":{"threadId":"wrong","turnId":"turn","tool":"shell","arguments":{"command":"private_host_command"}}}
            {"id":12,"method":"item/tool/call","params":{"threadId":"thread","turnId":"turn","tool":"list_files","arguments":{"path":""}}}
            {"id":13,"method":"item/tool/call","params":{"threadId":"thread","turnId":"turn","tool":"shell","arguments":{"command":"edit the test"}}}
            {"method":"thread/tokenUsage/updated","params":{"threadId":"thread","turnId":"turn","tokenUsage":{"modelContextWindow":60000,"total":{"inputTokens":100,"outputTokens":50,"totalTokens":150,"cachedInputTokens":30,"reasoningOutputTokens":10}}}}
            {"method":"item/completed","params":{"threadId":"thread","turnId":"turn","item":{"type":"agentMessage","text":"App-server summary."}}}
            {"method":"turn/completed","params":{"threadId":"thread","turn":{"id":"turn","status":"completed"}}}
            """);
        var sandbox = new FakeSandbox();
        var inference = new FakeInference();
        var (execution, result, progress) = await Run(inference, sandbox, spec, codex: process);

        Assert.True(execution.Successful);
        Assert.Equal(CodingTermination.Completed, result.CodingTermination);
        Assert.Equal(spec.Agent, result.Agent);
        Assert.Equal("App-server summary.", result.Output);
        Assert.Equal(150, result.TotalTokens);
        Assert.Equal(60000, result.Codex!.ReportedContextWindow);
        Assert.Equal(2, result.Codex.ToolCalls);
        Assert.Equal(30, result.Codex.CachedInputTokens);
        Assert.Equal("edit the test", Assert.Single(sandbox.Commands));
        Assert.Empty(Assert.Single(sandbox.Edits).Arguments.EnumerateObject());
        Assert.Equal(spec.Verification, sandbox.Verifications);
        Assert.DoesNotContain(progress, p => p.Message?.Contains("private_host_command") == true);
        Assert.Empty(inference.Prompts);
        Assert.True(process.Disposed && sandbox.Frozen && sandbox.Stopped);
        var thread = process.Requests.Single(r => Field(r, "method") == "thread/start").GetProperty("params");
        Assert.Equal("orion_ollama", Field(thread, "modelProvider"));
        Assert.Equal(Model.Name, Field(thread, "model"));
        Assert.False(thread.GetProperty("allowProviderModelFallback").GetBoolean());
        Assert.Empty(thread.GetProperty("environments").EnumerateArray());
        Assert.Equal("read-only", Field(thread, "sandbox"));
        Assert.Equal(2, process.Requests.Count(r => r.TryGetProperty("error", out _)));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CodexPersistsBoundedToolEvidenceAndPublicMessages(bool hosted)
    {
        var spec = CodexSpec(hosted) with { Benchmark = null, Verification = [] };
        var process = CodexFixture(spec, """
            {"method":"turn/plan/updated","params":{"threadId":"thread","turnId":"turn","explanation":"plan explanation omitted","plan":[{"status":"inProgress","step":"Inspect the README"}]}}
            {"method":"item/completed","params":{"threadId":"thread","turnId":"turn","item":{"type":"agentMessage","phase":"commentary","text":"I am reading the README. sk-redactthiscredential"}}}
            {"method":"item/completed","params":{"threadId":"thread","turnId":"turn","item":{"type":"reasoning","text":"private reasoning item"}}}
            {"method":"item/reasoning/textDelta","params":{"threadId":"thread","turnId":"turn","delta":"private reasoning delta"}}
            {"id":10,"method":"item/tool/call","params":{"threadId":"thread","turnId":"turn","tool":"read_file","arguments":{"path":"README.md","start_line":8,"end_line":45}}}
            {"id":11,"method":"item/tool/call","params":{"threadId":"thread","turnId":"turn","tool":"replace_text","arguments":{"path":"README.md","old_text":"original edit body","new_text":"replacement edit body"}}}
            {"id":12,"method":"item/tool/call","params":{"threadId":"thread","turnId":"turn","tool":"shell","arguments":{"command":"missing_tool"}}}
            {"id":13,"method":"item/tool/call","params":{"threadId":"thread","turnId":"turn","tool":"shell","arguments":{"command":"API_TOKEN='inline-credential'; printf '%s' \"$API_TOKEN\""}}}
            {"id":14,"method":"item/tool/call","params":{"threadId":"thread","turnId":"turn","tool":"read_file","arguments":{"path":"README.md","start_line":0,"end_line":1}}}
            {"method":"item/completed","params":{"threadId":"thread","turnId":"turn","item":{"type":"agentMessage","phase":"final_answer","text":"Finished the investigation.\nAuthorization: Bearer final-credential"}}}
            {"method":"turn/completed","params":{"threadId":"thread","turn":{"id":"turn","status":"completed"}}}
            """);
        var sandbox = new FakeSandbox
        {
            ReadOutput = new string('r', 7000) + "\nSource after 6000",
            ShellResult = command => command == "missing_tool"
                ? new(127, Encoding.UTF8.GetBytes(new string('b', 17000) + "\nLast build diagnostic"), false,
                    "missing_tool: not found\nPOSTGRES_PASSWORD=stderr-credential", ErrorTruncated: true)
                : new(0, Encoding.UTF8.GetBytes("inline-credential"), false, "")
        };
        var (_, result, progress) = await Run(new FakeInference(), sandbox, spec, codex: process);
        var diagnostics = Assert.IsType<CodexDiagnostics>(result.Codex);
        Assert.Equal(5, diagnostics.ToolCalls);
        Assert.Equal(2, diagnostics.ToolFailures);
        Assert.Equal(1, diagnostics.TruncatedToolResponses);
        Assert.True(diagnostics.ElapsedMs >= 0);
        var activities = Assert.IsType<CodexActivity[]>(diagnostics.Activity);
        Assert.Contains(activities, a => a.Kind == "plan" && a.Text!.Contains("Inspect the README"));
        Assert.Contains(activities, a => a.Kind == "commentary" && a.Text!.Contains("I am reading the README."));
        var tools = activities.Where(item => item.Tool is not null).Select(item => item.Tool!).ToArray();
        Assert.Equal(("README.md", 8, 45), (tools[0].Path, tools[0].StartLine, tools[0].EndLine));
        Assert.True(tools[0].PreviewTruncated);
        Assert.False(tools[0].ResponseTruncated);
        Assert.Equal("README.md", tools[1].Path);
        Assert.Equal("missing_tool", tools[2].Command);
        Assert.Equal(127, tools[2].ExitCode);
        Assert.Contains("missing_tool: not found", tools[2].Stderr);
        Assert.Contains("Last build diagnostic", tools[2].Stdout);
        Assert.True(tools[2].ResponseTruncated);
        Assert.Contains("Output hidden", tools[3].Stdout);
        Assert.Contains("start_line", tools[4].Failure);
        Assert.StartsWith("Finished the investigation.", result.Output);
        Assert.Contains(progress, update => update.Result is { } json &&
            JsonSerializer.Deserialize<DevelopmentResult>(json, DevelopmentCatalog.Json)?.Codex?.Activity?.LastOrDefault()?.Tool
                is { Call: 3, ExitCode: null });
        var publishedDiagnostics = progress.Select(update =>
        {
            var state = JsonSerializer.Deserialize<DevelopmentResult>(update.Result!, DevelopmentCatalog.Json)!;
            return JsonSerializer.Serialize(new { state.Codex, state.Output, update.Message }, DevelopmentCatalog.Json);
        }).ToArray();
        foreach (var secret in new[] { "redactthiscredential", "inline-credential", "stderr-credential", "final-credential",
                     "private reasoning", "plan explanation omitted", "original edit body", "replacement edit body" })
            Assert.DoesNotContain(publishedDiagnostics, update => update.Contains(secret));

        string Reply(int id) => process.Requests.Single(request => request.TryGetProperty("id", out var requestId) &&
            requestId.GetInt32() == id).GetProperty("result").GetProperty("contentItems")[0].GetProperty("text").GetString()!;
        Assert.Contains("Source after 6000", Reply(10));
        Assert.Contains("Last build diagnostic", Reply(12));
        Assert.Contains("missing_tool: not found", Reply(12));
        Assert.Contains("[Stderr limited.]", Reply(12));
        Assert.InRange(Reply(12).Length, 6001, 20150);
    }

    [Fact]
    public async Task CodexReportsRepeatedOperationsAndContentChangesWithoutEndingTheTurn()
    {
        var spec = CodexSpec() with { Benchmark = null, Verification = [] };
        var commands = new[] { "inspect", "list", "inspect", "inspect", "edit invalid code first", "edit invalid code second" };
        var operations = commands.Select((command, i) => JsonSerializer.Serialize(new
        {
            id = 10 + i, method = "item/tool/call", @params = new { threadId = "thread", turnId = "turn",
                tool = "shell", arguments = new { command } }
        })).Concat(Enumerable.Range(30, 42).Select(i => JsonSerializer.Serialize(new
        {
            id = i, method = "item/tool/call", @params = new { threadId = "thread", turnId = "turn",
                tool = "list_files", arguments = new { } }
        })));
        var process = CodexFixture(spec, string.Join('\n', operations) + "\n" + """
            {"method":"turn/completed","params":{"threadId":"thread","turn":{"id":"turn","status":"completed"}}}
            """);
        var clock = new TestClock();
        var sandbox = new FakeSandbox { ShellOutput = _ => { clock.Advance(TimeSpan.FromSeconds(3)); return "ok"; } };
        var (_, result, progress) = await Run(new FakeInference(), sandbox, spec, clock: clock, codex: process);
        Assert.Equal(CodingTermination.Completed, result.CodingTermination);
        Assert.Equal(commands, sandbox.Commands);
        var snapshots = progress.Select(p => JsonSerializer.Deserialize<DevelopmentResult>(p.Result!, DevelopmentCatalog.Json)?.Codex).ToArray();
        Assert.Contains(snapshots, d => d?.Activity?.LastOrDefault()?.Tool is { Call: 4, RecentIdenticalCalls: 3 });
        Assert.Contains(snapshots, d => d?.Workspace is { AfterToolCall: 4, ChangedFiles: 0, UnchangedSamples: 4 });
        Assert.Equal(new CodexWorkspaceSample(6, 1, 0), result.Codex!.Workspace);
        Assert.Equal(48, result.Codex.ToolCalls);
        Assert.Equal(40, result.Codex.Activity!.Length);
        Assert.Equal(8, result.Codex.OmittedActivity);
        Assert.Equal(12, result.Codex.Activity[^1].Tool!.RecentIdenticalCalls);
    }

    [Theory]
    [InlineData("openai", "[]", "[]")]
    [InlineData("orion_ollama", """[{"environmentId":"local"}]""", "[]")]
    [InlineData("orion_ollama", "[]", """[{"name":"unexpected"}]""")]
    public async Task CodexRefusesProviderFallbackAndUnexpectedIntegrationsBeforeSendingPrompt(string provider, string environments, string mcp)
    {
        var spec = CodexSpec();
        var process = CodexFixture(spec, "", provider, environments, mcp);
        var sandbox = new FakeSandbox();
        var coding = new LocalDevelopmentProvider(new DevelopmentCatalog(Configuration("fixture")), sandbox, new FakeInference(), codex: process);
        var progress = new List<ProviderProgress>();
        await Assert.ThrowsAsync<DevelopmentFailure>(() => coding.Run(Execution(spec), () => Task.CompletedTask,
            Observer(progress), CancellationToken.None));
        Assert.DoesNotContain(process.Requests, r => Field(r, "method") == "turn/start");
        Assert.Empty(sandbox.Commands);
        Assert.Equal(CodingTermination.InfrastructureError, Result(progress).CodingTermination);
        Assert.True(process.Disposed && sandbox.Stopped);
    }

    [Theory]
    [InlineData(""""{"responseStreamConnectionFailed":{"httpStatusCode":429}}"""", CodingTermination.ProviderRateLimited)]
    [InlineData("\"usageLimitExceeded\"", CodingTermination.ProviderRateLimited)]
    [InlineData("\"unauthorized\"", CodingTermination.ProviderAuthenticationFailed)]
    public async Task HostedProviderErrorsStopTheSuiteAndPreserveItsPartialPatch(string error, CodingTermination reason)
    {
        var spec = CodexSpec(hosted: true);
        var process = CodexFixture(spec, $$$$"""
            {"id":10,"method":"item/tool/call","params":{"threadId":"thread","turnId":"turn","tool":"shell","arguments":{"command":"edit the test"}}}
            {"method":"error","params":{"threadId":"thread","turnId":"turn","willRetry":true,"error":{"codexErrorInfo":{{{{error}}}},"message":"secret upstream body"}}}
            """);
        var sandbox = new FakeSandbox();
        var (execution, result, progress) = await Run(new FakeInference(), sandbox, spec, codex: process);

        Assert.False(execution.Successful);
        Assert.Equal(reason, result.CodingTermination);
        Assert.Equal(DevelopmentOutcome.Failed, result.Outcome);
        Assert.Single(result.Changes!.Files);
        Assert.Equal(spec.Verification, sandbox.Verifications);
        Assert.Contains(progress, p => p.CancelQueuedDevelopmentBatch);
        Assert.DoesNotContain(progress, p => p.Message?.Contains("secret upstream body") == true ||
            p.Result?.Contains("secret upstream body") == true);
        Assert.True(process.Disposed && sandbox.Stopped);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CodexCancellationAndDeadlinesDisposeTheProcessAndKeepEdits(bool userCancellation)
    {
        var spec = CodexSpec();
        var process = CodexFixture(spec, """
            {"id":10,"method":"item/tool/call","params":{"threadId":"thread","turnId":"turn","tool":"shell","arguments":{"command":"edit the test"}}}
            """);
        var sandbox = new FakeSandbox();
        using var cancellation = new CancellationTokenSource();
        var progress = new List<ProviderProgress>();
        var provider = new LocalDevelopmentProvider(new DevelopmentCatalog(Configuration("fixture")), sandbox, new FakeInference(), codex: process);
        var task = provider.Run(Execution(spec, userCancellation ? 120 : 3), () => Task.CompletedTask, update =>
        {
            progress.Add(update);
            if (userCancellation && update.Result is { } json &&
                JsonSerializer.Deserialize<DevelopmentResult>(json, DevelopmentCatalog.Json)?.Codex?.Activity?.LastOrDefault()?.Tool?.ExitCode == 0)
                cancellation.Cancel();
            return Task.CompletedTask;
        }, cancellation.Token);
        if (userCancellation)
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => task);
        else
            Assert.False((await task).Successful);

        Assert.Equal(userCancellation ? CodingTermination.Interrupted : CodingTermination.CodingTimeBudgetExhausted, Result(progress).CodingTermination);
        Assert.Single(Result(progress).Changes!.Files);
        Assert.True(process.Disposed && sandbox.Frozen && sandbox.Stopped);
    }

    private static DevelopmentSpec CodexSpec(bool hosted = false)
    {
        var spec = Spec("B01");
        return spec with
        {
            Harness = hosted ? DevelopmentHarness.CodexHosted : DevelopmentHarness.CodexLocal,
            InferenceProvider = hosted ? "OpenAI" : "Ollama", Inference = null, Agent = $"Codex CLI {CodexCli.Version}",
            Limits = spec.Limits with { Turns = 0, OutputTokens = 0 }, Profile = DevelopmentHarness.CodexProfile,
            Model = hosted ? new("configured-hosted-model", null, null) : Model,
            Codex = new(CodexCli.Version, "orion-codex-app-server/1", hosted ? "chatgpt" : "none", hosted, hosted ? null : 65536)
        };
    }

    private static FakeCodexProcess CodexFixture(DevelopmentSpec spec, string events, string? provider = null,
        string environments = "[]", string mcp = "[]")
    {
        var hosted = spec.Harness == DevelopmentHarness.CodexHosted;
        provider ??= hosted ? "openai" : "orion_ollama";
        var account = hosted ? """{"id":2,"result":{"account":{"type":"chatgpt"}}}""" : "";
        var messages = $$$$"""
            {"id":1,"result":{}}
            {{{{account}}}}
            {"id":3,"result":{"thread":{"id":"thread","ephemeral":true,"environments":{{{{environments}}}}},"model":"{{{{spec.Model.Name}}}}","modelProvider":"{{{{provider}}}}","approvalPolicy":"never","sandbox":{"type":"readOnly"}}}
            {"id":5,"result":{"data":{{{{mcp}}}},"nextCursor":null}}
            {"id":4,"result":{"turn":{"id":"turn"}}}
            {{{{events}}}}
            """;
        return new(messages.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries));
    }

    private static string? Field(JsonElement value, string property) => OllamaDevelopment.Field(value, property);

    private sealed class FakeCodexProcess(string[] replies) : ICodexProcessFactory, ICodexProcess
    {
        private int index;
        public bool Disposed { get; private set; }
        public List<JsonElement> Requests { get; } = [];
        public Task<ICodexProcess> Open(Guid run, DevelopmentSpec spec, CancellationToken ct) => Task.FromResult<ICodexProcess>(this);
        public Task Write(object message, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            Requests.Add(JsonSerializer.SerializeToElement(message, DevelopmentCatalog.Json));
            return Task.CompletedTask;
        }
        public async Task<JsonElement?> Read(CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            if (index < replies.Length)
                return JsonSerializer.Deserialize<JsonElement>(replies[index++]);
            await Task.Delay(Timeout.Infinite, ct);
            return null;
        }
        public ValueTask DisposeAsync()
        {
            Disposed = true;
            return ValueTask.CompletedTask;
        }
    }

    private static IConfiguration Configuration(string path) => new ConfigurationBuilder().AddInMemoryCollection(
        new Dictionary<string, string?>
        {
            ["Developer:Enabled"] = "true",
            ["Developer:Repositories:0:Id"] = "orion", ["Developer:Repositories:0:Name"] = "ORION",
            ["Developer:Repositories:0:Path"] = path
        }).Build();

    private static string RepositoryRoot()
    {
        var root = Directory.GetParent(AppContext.BaseDirectory);
        while (root is not null && !Directory.Exists(Path.Combine(root.FullName, ".git")))
            root = root.Parent;
        Assert.NotNull(root);
        return root.FullName;
    }

    internal static LocalModel Model { get; } = new("qwen3.5:9b", new('a', 64), "Q4_K_M");
    internal static SandboxImages Images { get; } = new("sha256:" + new string('1', 64), "sha256:" + new string('2', 64));
    internal static DevelopmentSpec Spec(string id)
    {
        var (suite, digest) = new DevelopmentCatalog(Configuration("fixture")).Load();
        return new("orion", suite.Commit, Model, Images, DevelopmentCatalog.Agent,
            new(65536, 4096, 0.2, 42, true), suite.Resources, suite.Tasks.Single(t => t.Id == id), suite.Version, digest,
            ["backend-build", "functional"], null);
    }

    private static AutomationExecution Execution(DevelopmentSpec spec, int timeout = 120) => AutomationExecution.Develop("Test development run", "Inspect the repository",
        JsonSerializer.Serialize(spec, DevelopmentCatalog.Json), timeout, DateTimeOffset.UtcNow, spec.Benchmark?.Id);

    private static async Task<(ProviderResult Execution, DevelopmentResult Result, List<ProviderProgress> Progress)> Run(
        FakeInference inference, FakeSandbox sandbox, DevelopmentSpec? spec = null, int timeout = 120, TimeProvider? clock = null,
        ICodexProcessFactory? codex = null)
    {
        var provider = new LocalDevelopmentProvider(new DevelopmentCatalog(Configuration("fixture")), sandbox, inference, clock, codex);
        var progress = new List<ProviderProgress>();
        var admissions = 0;
        var execution = await provider.Run(Execution(spec ?? Spec("B01"), timeout), () => { admissions++; return Task.CompletedTask; },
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
    private static InferenceTurn Tool(string arguments, string name = "replace_text") => Turn(JsonSerializer.Serialize(new
    {
        role = "assistant", content = "", tool_calls = new[] { new { id = "edit-1",
            function = new { name, arguments = JsonSerializer.Deserialize<JsonElement>(arguments) } } }
    }));

    private static long ApproximatePromptTokens(IReadOnlyList<JsonElement> prompt) =>
        1000 + prompt.Sum(m => (OllamaDevelopment.Field(m, "content")?.Length ?? 0) / 4 + 30);
    private static InferenceTurn Shell(params string[] commands) => Turn(JsonSerializer.Serialize(new
    {
        role = "assistant", content = "", thinking = "private reasoning",
        tool_calls = commands.Select(command => new { function = new { name = "shell", arguments = new { command } } })
    }));

    private sealed class FakeInference(params InferenceTurn[] replies) : IDevelopmentInference
    {
        public List<IReadOnlyList<JsonElement>> Prompts { get; } = [];
        public Action<int>? BeforeReply { get; init; }
        public Func<IReadOnlyList<JsonElement>, long>? PromptTokens { get; init; }
        public Task<IReadOnlyList<LocalModel>> List(CancellationToken ct) => Task.FromResult<IReadOnlyList<LocalModel>>([Model]);
        public Task<string?> Version(CancellationToken ct) => Task.FromResult<string?>("fake");
        public Task<int?> LoadedContext(string model, CancellationToken ct) => Task.FromResult<int?>(65536);

        public Task<InferenceTurn> Chat(DevelopmentSpec spec, IReadOnlyList<JsonElement> messages, CancellationToken ct)
        {
            var index = Prompts.Count;
            Prompts.Add(messages);
            BeforeReply?.Invoke(index);
            ct.ThrowIfCancellationRequested();
            var reply = replies[index];
            return Task.FromResult(PromptTokens is null ? reply : reply with { InputTokens = PromptTokens(messages) });
        }
    }

    private sealed class TestClock : TimeProvider
    {
        private long advanced;
        public override long GetTimestamp() => base.GetTimestamp() + advanced;
        public void Advance(TimeSpan time) => advanced += (long)(time.TotalSeconds * TimestampFrequency);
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
        private string currentEdit = "";
        public List<(string Name, JsonElement Arguments)> Edits { get; } = [];
        public List<string> Commands { get; } = [];
        public List<string> Verifications { get; } = [];
        public List<string[]> CandidateVerifications { get; } = [];
        public Func<CancellationToken, Task>? BeforeCandidate { get; init; }
        public Func<string, string>? ShellOutput { get; init; }
        public Func<string, ProcessOutput>? ShellResult { get; init; }
        public string? ReadOutput { get; init; }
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
            if (command == "edit the test" || command.StartsWith("edit invalid code", StringComparison.Ordinal))
            {
                currentEdit = command;
                files.Add("tests/Orion.Tests/Added.cs");
            }
            if (command == "edit prohibited file")
                files.Add("src/Orion/Program.cs");
            return Task.FromResult(ShellResult?.Invoke(command) ?? Output(ShellOutput?.Invoke(command) ?? "shell output"));
        }
        public Task<ProcessOutput> EditTool(Guid id, string name, JsonElement arguments, CancellationToken ct)
        {
            Edits.Add((name, arguments));
            if (name == "replace_text")
                currentEdit = arguments.GetProperty("new_text").GetString()!;
            return Task.FromResult(Output(name == "replace_text" ? "replaced" : ReadOutput ?? "README.md"));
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
            {
                files.Clear();
                currentEdit = "";
            }
            return Task.CompletedTask;
        }
        public Task<string> Capture(Guid id, CancellationToken ct)
        {
            Assert.True(Frozen);
            return Task.FromResult(Changes());
        }
        private string Changes() => JsonSerializer.Serialize(new WorkspaceChanges(files.ToArray(), [],
            string.Join('\n', files.Append(currentEdit)), false), DevelopmentCatalog.Json);
        public async Task<string> VerifyCandidate(Guid id, DevelopmentSpec spec, byte[] archive, string[] checks,
            Func<VerificationCheck, Task> report, CancellationToken ct)
        {
            Assert.False(Frozen);
            CandidateVerifications.Add(checks);
            if (BeforeCandidate is not null)
                await BeforeCandidate(ct);
            foreach (var check in checks)
            {
                var fail = check == "backend-build" && currentEdit.StartsWith("edit invalid code", StringComparison.Ordinal);
                await report(new(check, !fail, fail ? 1 : 0, fail ? "tests/Orion.Tests/Added.cs(2,3): error CS1003" : "Candidate evidence"));
            }
            return Changes();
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

public sealed class DeveloperDockerFactAttribute : FactAttribute
{
    public DeveloperDockerFactAttribute()
    {
        if (Environment.GetEnvironmentVariable("ORION_TEST_DEVELOPER_DOCKER") != "1")
            Skip = "Set ORION_TEST_DEVELOPER_DOCKER=1 after preparing the developer images.";
    }
}
