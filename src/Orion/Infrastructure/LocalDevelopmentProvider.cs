using System.Runtime.InteropServices;
using System.Text.Json;
using Orion.Application;
using Orion.Domain;

namespace Orion.Infrastructure;

public sealed class LocalDevelopmentProvider(DevelopmentCatalog catalog, IDevelopmentSandbox sandbox,
    IDevelopmentInference inference, TimeProvider? timeProvider = null, ICodexProcessFactory? codex = null) : IExecutionProvider
{
    public bool Handles(TaskKind kind) => kind == TaskKind.LocalDevelopment;

    public async Task<ProviderResult> Run(AutomationExecution run, Func<Task> admit,
        Func<ProviderProgress, Task> progress, CancellationToken ct)
    {
        var clock = timeProvider ?? TimeProvider.System;
        var startedAt = clock.GetTimestamp();
        var spec = JsonSerializer.Deserialize<DevelopmentSpec>(run.DeveloperSpec!, DevelopmentCatalog.Json)!;
        var native = spec.Harness is null or DevelopmentHarness.Native;
        var hosted = spec.Harness == DevelopmentHarness.CodexHosted;
        var readOnly = spec.Benchmark is null && spec.ReadOnly;
        var result = new DevelopmentResult(ProcessorArchitecture: RuntimeInformation.OSArchitecture.ToString(),
            LogicalProcessors: Environment.ProcessorCount, HostMemoryBytes: SystemStatus.TotalPhysicalMemory(),
            Agent: native ? DevelopmentCatalog.Agent : spec.Agent);
        using var telemetryDeadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var telemetry = new GpuTelemetry();
        var sample = telemetry.Sample(telemetryDeadline.Token);
        var admitted = false;
        string? submissionRejection = null;
        try
        {
            if (!catalog.Enabled)
                throw new DevelopmentFailure("Local development is disabled.");
            if (!native && (codex is null || spec.Codex is null ||
                spec.Harness is not (DevelopmentHarness.CodexLocal or DevelopmentHarness.CodexHosted)))
                throw new DevelopmentFailure("The queued coding harness is unavailable.");
            if (!hosted)
                result = result with { OllamaVersion = await inference.Version(ct) };
            if (!hosted && !(await inference.List(ct)).Any(m => m.Name == spec.Model.Name && m.Digest == spec.Model.Digest))
                throw new DevelopmentFailure("The queued local model or its pinned digest is no longer installed.");
            if (spec.Harness == DevelopmentHarness.CodexLocal && !await inference.SupportsTools(spec.Model.Name, ct))
                throw new DevelopmentFailure("The queued Ollama model no longer advertises tool calling.");
            var source = catalog.Repository(spec.Repository);
            await Publish("Preparing workspace", "Creating a snapshot from the pinned commit.");
            var archive = await sandbox.Archive(source, spec.Commit, ct);
            await admit();
            admitted = true;
            await sandbox.Open(run.Id, spec, archive, ct);
            ICodingSession coding = native
                ? new LocalCodingSession(spec, run.Id, run.Instructions, readOnly, archive, sandbox, inference,
                    clock, startedAt, run.TimeoutSeconds, result, UpdateCoding)
                : new CodexCodingSession(spec, run.Id, run.Instructions, readOnly, sandbox, codex!,
                    clock, startedAt, run.TimeoutSeconds, result, UpdateCoding);
            try
            {
                var termination = await coding.Run(ct);
                result = result with { CodingTermination = termination };
                if (hosted && termination is (CodingTermination.ProviderRateLimited or CodingTermination.ProviderAuthenticationFailed))
                    await Publish(message: "The hosted provider stopped this run. Cancelling any remaining queued tasks in its suite.", cancelBatch: true);
                if (!native && !hosted && termination != CodingTermination.CodingTimeBudgetExhausted)
                    result = result with { ActualContextLength = await inference.LoadedContext(spec.Model.Name, ct) };
            }
            finally
            {
                using var capture = new CancellationTokenSource(TimeSpan.FromSeconds(15));
                try
                {
                    using var memory = CancellationTokenSource.CreateLinkedTokenSource(capture.Token);
                    memory.CancelAfter(TimeSpan.FromSeconds(2));
                    try { result = result with { PeakSandboxMemoryBytes = await sandbox.PeakMemory(run.Id, memory.Token) }; }
                    catch (Exception ex) when (ex is DevelopmentFailure or OperationCanceledException or System.ComponentModel.Win32Exception) { }
                    await sandbox.Freeze(run.Id, capture.Token);
                    var changes = ReadChanges(await sandbox.Capture(run.Id, capture.Token));
                    var rejected = BenchmarkEvaluation.Prohibited(spec.Benchmark, changes);
                    if (rejected.Length > 0)
                        submissionRejection = BenchmarkEvaluation.RejectionReason(spec.Benchmark, changes);
                    result = result with { Changes = changes with { Prohibited = rejected } };
                    await Publish("Workspace captured", $"Captured {changes.Files.Length} changed files.");
                }
                catch (Exception) when (ct.IsCancellationRequested) { }
                catch (OperationCanceledException) { throw new DevelopmentFailure("The workspace capture exceeded its deadline."); }
            }

            ct.ThrowIfCancellationRequested();
            var captured = result.Changes!;
            if (coding.AcceptedWorkspace is { } verifiedWorkspace &&
                (verifiedWorkspace != LocalCodingSession.SnapshotKey(captured) || captured.Prohibited.Length > 0))
            {
                result = result with { CodingTermination = CodingTermination.VerificationInvalidated };
                await Publish(message: "The final captured workspace differs from the candidate verification snapshot.");
            }
            var checks = new List<VerificationCheck>();
            var skip = submissionRejection ?? (spec.Benchmark is not null && captured.Files.Length == 0
                ? "The captured workspace has no changes and the benchmark requires changes." : null);
            if (skip is not null && spec.Verification.Length > 0)
            {
                result = result with { VerificationSkippedReason = skip };
                await Publish("Verification skipped", $"Independent verification skipped. {skip}");
            }
            if (skip is null)
            {
                foreach (var check in spec.Verification)
                {
                    ct.ThrowIfCancellationRequested();
                    await Publish("Independent verification", $"Running {check} in a fresh evaluator sandbox.");
                    var output = await sandbox.Verify(run.Id, spec, archive, check, ct);
                    if (output.ExitCode != 0 || output.Truncated)
                        throw new DevelopmentFailure($"The independent {check} evaluator could not report a result.");
                    if (check == "functional")
                    {
                        var functional = JsonSerializer.Deserialize<FunctionalChecks>(output.Output, DevelopmentCatalog.Json);
                        checks.AddRange(functional?.Checks ?? throw new DevelopmentFailure("The evaluator returned no functional checks."));
                    }
                    else
                        checks.Add(JsonSerializer.Deserialize<VerificationCheck>(output.Output, DevelopmentCatalog.Json)
                            ?? throw new DevelopmentFailure("The evaluator returned no verification result."));
                    result = result with { Checks = checks.ToArray() };
                    await Publish("Independent verification");
                }
            }
            var (outcome, reason) = BenchmarkEvaluation.Evaluate(spec.Benchmark, captured, checks, result.CodingTermination!.Value, readOnly);
            reason = submissionRejection ?? reason;
            result = result with { Outcome = outcome, ReviewReason = reason };
            var successful = outcome is DevelopmentOutcome.Passed or DevelopmentOutcome.ManualReviewRequired;
            return new(result.Output ?? "", spec.Model.Name, Successful: successful, Error: successful ? null : reason);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            result = result with { CodingTermination = result.CodingTermination ?? CodingTermination.InfrastructureError,
                Outcome = DevelopmentOutcome.InfrastructureError, ReviewReason = "The local sandbox, inference or evaluator could not complete." };
            if (ex is DevelopmentFailure)
                throw;
            throw new DevelopmentFailure("The local sandbox, inference or evaluator could not complete.");
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            result = result with { CodingTermination = result.CodingTermination ?? CodingTermination.Interrupted };
            throw;
        }
        finally
        {
            await telemetryDeadline.CancelAsync();
            await sample;
            result = result with { PeakVramMiB = telemetry.Peak, Gpu = telemetry.Name, GpuTotalMiB = telemetry.Total };
            try { await Publish(message: result.CodingTermination is { } stop ? $"Coding loop ended with {stop}." : null); }
            finally
            {
                if (admitted && !await Stop(run, CancellationToken.None))
                    throw new DevelopmentFailure("Sandbox cleanup could not be confirmed. The queue is paused until settlement.");
            }
        }

        Task UpdateCoding(DevelopmentResult update, string? phase, string? message)
        {
            result = update;
            return Publish(phase, message);
        }

        Task Publish(string? phase = null, string? message = null, bool cancelBatch = false) =>
            progress(new(message, Phase: phase, Result: JsonSerializer.Serialize(result, DevelopmentCatalog.Json),
                Summary: JsonSerializer.Serialize(DevelopmentSummary.From(result), DevelopmentCatalog.Json),
                CancelQueuedDevelopmentBatch: cancelBatch));
    }

    public async Task<bool> Stop(AutomationExecution run, CancellationToken ct)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(9));
        try
        {
            if (!await sandbox.Stop(run.Id, deadline.Token))
                return false;
            var spec = JsonSerializer.Deserialize<DevelopmentSpec>(run.DeveloperSpec!, DevelopmentCatalog.Json);
            if (spec?.Codex is not null)
                codex?.Cleanup(run.Id);
            return true;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return false; }
    }

    public async Task RecoverArtifacts(AutomationExecution run, Func<ProviderProgress, Task> progress, CancellationToken ct)
    {
        var previous = run.DeveloperResult is null ? new DevelopmentResult() :
            JsonSerializer.Deserialize<DevelopmentResult>(run.DeveloperResult, DevelopmentCatalog.Json)!;
        if (previous.Changes is not null)
            return;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(12));
        WorkspaceChanges changes;
        try
        {
            await sandbox.Freeze(run.Id, deadline.Token);
            changes = ReadChanges(await sandbox.Capture(run.Id, deadline.Token));
        }
        catch (Exception ex) when (!ct.IsCancellationRequested &&
            ex is DevelopmentFailure or OperationCanceledException or System.ComponentModel.Win32Exception or JsonException)
        {
            return;
        }
        var spec = JsonSerializer.Deserialize<DevelopmentSpec>(run.DeveloperSpec!, DevelopmentCatalog.Json)!;
        var result = previous with { Outcome = DevelopmentOutcome.InfrastructureError,
            CodingTermination = previous.CodingTermination ?? CodingTermination.Interrupted,
            Changes = changes with { Prohibited = BenchmarkEvaluation.Prohibited(spec.Benchmark, changes) } };
        await progress(new(Message: "Captured the interrupted workspace during recovery.",
            Result: JsonSerializer.Serialize(result, DevelopmentCatalog.Json),
            Summary: JsonSerializer.Serialize(DevelopmentSummary.From(result), DevelopmentCatalog.Json)));
    }

    internal static WorkspaceChanges ReadChanges(string json) =>
        JsonSerializer.Deserialize<WorkspaceChanges>(json, DevelopmentCatalog.Json) is { Files: not null, Prohibited: not null, Diff: not null } changes
            ? changes : throw new DevelopmentFailure("The workspace capture returned invalid evidence.");

    private sealed class GpuTelemetry
    {
        public long? Peak { get; private set; }
        public string? Name { get; private set; }
        public int? Total { get; private set; }

        public async Task Sample(CancellationToken ct)
        {
            try
            {
                while (!ct.IsCancellationRequested)
                {
                    if (await SystemStatus.Gpu(ct) is { } gpu)
                    {
                        Name = gpu.Name;
                        Total = gpu.TotalMiB;
                        if (gpu.UsedMiB is { } used)
                            Peak = Math.Max(Peak ?? 0, used);
                    }
                    await Task.Delay(TimeSpan.FromSeconds(2), ct);
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        }
    }
}
