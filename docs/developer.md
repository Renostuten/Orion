# Local development and benchmarks

ORION runs repository-level development through its native Ollama harness or the official Codex CLI harness. The authenticated Developer dashboard shows persisted attempt configuration, diagnostics, and evaluation evidence from the API. All three modes use the same pinned snapshot, Docker limits, prohibited-change policy, and independent evaluator.

## Coding harnesses

| Mode | Inference | Resource profile |
| --- | --- | --- |
| ORION Native | An installed Ollama model by name and digest | Standard or Extended for benchmarks |
| Codex Local | An installed Ollama model through its loopback OpenAI-compatible Responses endpoint | Codex CLI |
| Codex Hosted | One explicitly configured OpenAI model with ChatGPT sign-in or an API key | Codex CLI. Hosted usage approval is required for every request. |

ORION supports the validated Codex CLI **0.172.0** on Windows. It starts `codex --no-daemon app-server --listen stdio://` in an empty host directory with a private Codex home. App-server provides structured progress, model and provider confirmation, token use, and dynamic tool requests. The `exec --oss --local-provider ollama --json` interface can select Ollama, but the tested direct executor path carried the Windows working directory into the Linux environment. App-server lets ORION disable the CLI's built-in execution environment and register the six existing ORION workspace tools. [Codex app-server protocol](https://github.com/openai/codex/blob/rust-v0.172.0/codex-rs/app-server/README.md) · [Codex CLI non-interactive execution](https://learn.chatgpt.com/docs/non-interactive-mode)

The CLI has no shared daemon, personal configuration, local executor, MCP servers, search, plugins, hooks, connectors, or agent delegation. ORION checks the effective model, provider, approval policy and empty environment list before submitting the task. Each workspace tool runs through the same `--network=none` Docker sandbox as ORION Native. The CLI runs on the trusted host and performs inference. Command processes see only the disposable snapshot and dependencies, with no host credentials or network access. A Windows Job Object owns the CLI process tree. Cancellation and expiry close the job before the workspace is frozen and captured.

Codex Local uses an explicit credential-free provider bound to the configured Ollama loopback origin. ORION rechecks the installed model digest at execution time and checks the app-server provider and model before sending the prompt. It has no hosted inference credentials or provider fallback. Use an Ollama model that implements Responses tool calling. Supported installed model tags can still vary in tool performance.

### Configure Codex Local

1. Install or retain Codex CLI 0.172.0 and verify it with `codex --version`. Use `Developer__Codex__Executable` for an absolute executable override.
2. Prepare the existing Docker images with `scripts/Prepare-OrionDeveloper.ps1`. Both Codex modes use the same agent and evaluator images. Start Ollama and install your local model.
3. Enable `Developer__Enabled=true` and `Developer__Codex__LocalEnabled=true` in the ignored `.env`. `Ollama__BaseUrl` must be a loopback HTTP(S) origin. Optionally set `Developer__Codex__LocalContextWindow=65536` to configure the CLI's context budget. Ollama controls the model's actual loaded context.
4. Open **Developer → Benchmarks**, select **Codex Local**, choose an installed model, and use **Run B01** or **Run suite sequentially**. The **Development tasks** view also supports local disposable tasks.

### Configure Codex Hosted

Hosted mode starts disabled. Enable it in the ignored `.env` only for the account and model you intend to benchmark.

| Setting | Value |
| --- | --- |
| `Developer__Codex__HostedEnabled` | `true` to allow explicit hosted requests |
| `Developer__Codex__HostedModel` | The exact hosted Codex model identifier available to the configured account |
| `Developer__Codex__Authentication` | `chatgpt` or `api-key` |
| `Developer__Codex__StateDirectory` | Optional absolute private directory, default `%LOCALAPPDATA%\ORION\Codex` |
| `Developer__Codex__ChatGptAuthFile` | Optional absolute path to explicitly approve an existing file-backed CLI `auth.json` |
| `ORION_CODEX_API_KEY` | API key for `api-key` authentication, installed in ORION's process environment or ignored `.env` |

For a dedicated ChatGPT login, run the following from a new PowerShell session first. Use the same state directory as ORION. Device code sign-in must be available for the account or workspace. A normal browser sign-in with `codex login` is also supported. [Codex authentication and credential storage](https://learn.chatgpt.com/docs/auth)

```powershell
$orionLogin = Join-Path $env:LOCALAPPDATA 'ORION\Codex\login'
New-Item -ItemType Directory -Path $orionLogin -Force | Out-Null
$orionLoginStart = [Diagnostics.ProcessStartInfo]::new((Get-Command codex).Source, 'login -c cli_auth_credentials_store=file --device-auth')
$orionLoginStart.UseShellExecute = $false
$orionLoginStart.EnvironmentVariables['CODEX_HOME'] = $orionLogin
$orionLoginProcess = [Diagnostics.Process]::Start($orionLoginStart)
$orionLoginProcess.WaitForExit()
```

To reuse an existing file-backed ChatGPT sign-in, explicitly configure only its `auth.json` path, usually `%USERPROFILE%\.codex\auth.json`. ORION takes a temporary host-only snapshot of this one file and retains a refreshed version only if the approved source has not changed during the run. It removes the attempt copy after process termination. A keyring-only personal login requires a separate file-backed login. For API keys, ORION supplies the key over stdin to `codex login --with-api-key` before starting app-server. The resulting credential file is private to the host attempt directory. Candidate files and Docker containers receive neither credential.

Restart ORION with the settings, then open **Developer → Benchmarks → Codex Hosted**. Confirm the displayed model and authentication status, read the hosted usage warning, tick the approval, and select **Run B01**. **Run suite sequentially** applies one explicit approval to the listed six attempts. A suite uses the same serial queue as other development work. The first usage-limit or authentication failure stops the active Codex process, preserves its patch, and cancels the queued tasks in that suite. ORION presents provider errors without inferring a remaining quota.

For a configuration-only check using the process environment, run `scripts/Test-OrionDeveloperSmoke.ps1 -CheckHosted`. It checks CLI readiness and rejects an unconfirmed hosted request against a disposable database. It submits zero inference turns. For the local end-to-end check, run `scripts/Test-OrionDeveloperSmoke.ps1 -CodexLocal -VerifyDashboard`.

### Inspect a Codex run

**Codex activity** shows the latest 40 events, including tool calls, public commentary and plan updates. Each tool row shows the command or target, requested line range for file reads, elapsed time, and exit status. Open the row for bounded, redacted stdout and stderr. The run also shows calls, failures, elapsed execution time, and token usage when Codex reports it.

Codex receives up to 16,000 characters of stdout and 4,000 of stderr per call, subject to the sandbox's byte caps and each tool's own limits. The dashboard uses shorter previews and indicates which limits were reached. Narrow a search or request fewer source lines to retrieve the rest. For a verbose build, save the output in the container and inspect the relevant lines.

The workspace count is sampled after explicit edits and at most once per two seconds after shell commands. Comparisons account for file contents, so editing the same file again can advance the workspace state while the count stays the same. Three identical operations within the last twelve accepted calls are marked in the activity. Different commands and line ranges are normal during exploration. Repeating the same calls with the same output and unchanged workspace samples is a stronger sign of a stall. The repeat indicator is advisory and existing execution limits still apply.

The agent image includes ripgrep (`rg`), Git, POSIX shell, Bash, standard text utilities, Python 3, .NET, Node, npm, and PostgreSQL tools. For older prepared images, use the ORION `search` tool, `git grep` for tracked files, or `grep`. Run `scripts/Prepare-OrionDeveloper.ps1` to rebuild the local agent image with ripgrep. Codex uses the supplied tools in the offline Linux workspace with repository-relative paths. Git commands inside the workspace use the snapshot's synthetic `HEAD`.

### Comparing harnesses

The Codex CLI profile enforces the same per-task wall-clock timeout, CPU, RAM, PID and workspace limits as the native benchmarks. It reserves part of the task deadline for independent evaluation. ORION starts one Codex app-server turn, which can contain multiple inference steps. The CLI does not expose equivalent per-generation output and internal turn caps to ORION. These limits are recorded as unsupported. Native context compaction and candidate repair continue to apply to ORION Native. Codex manages its own context and coding loop and submits its patch to the same independent evaluator.

Use the benchmark filters to view one model, harness, harness version, resource profile, or benchmark version. Comparison groups include the harness, provider, profile, effective inference settings, model context when reported, and image identifiers. Hosted inputs, tool results and code excerpts are sent to the approved hosted provider. Keep the pinned benchmark source approved for that use. Codex's app-server protocol and version are pinned, so a CLI version change requires validation before it appears as available.

## Framework choice

| Candidate | Fit | Decision |
| --- | --- | --- |
| Hermes Agent | Ollama support, tool execution and Docker terminal backend. Profiles separate state. Tool isolation depends on the execution backend and configuration. | Retain the installed Hermes integration for reports. A development profile would require separate validation of toolsets, process mounts and session cleanup. [Profiles](https://hermes-agent.nousresearch.com/docs/user-guide/profiles) · [Docker setup](https://hermes-agent.nousresearch.com/docs/user-guide/docker) |
| OpenCode | Local Ollama model discovery, repository read/edit/shell tools and a headless JSON CLI. Process-level containment still needs a sandbox outside the CLI permissions configuration. | Viable if a future version needs richer editing or context management. OpenCode was absent from the workstation and this integration was not exercised. [Models](https://opencode.ai/docs/models/) · [CLI](https://opencode.ai/docs/cli/commands) · [Permissions](https://opencode.ai/docs/permissions) |
| Aider | Ollama support, repository maps, patch-oriented editing and a scripting interface. It includes test commands and exposes a fixed-context setting. | Viable for a supervised editing workflow. Aider was absent from the workstation and this integration was not exercised. [Ollama](https://aider.chat/docs/llms/ollama.html) · [Scripting](https://aider.chat/docs/scripting.html) · [Options](https://aider.chat/docs/config/options.html) |
| ORION Ollama tools/4 | Native chat tool calls, source tools, a bounded shell, candidate verification and native token and timing counters. Linux Docker provides the execution boundary on Windows. | Selected. Inference stays on host loopback, so the isolated command process needs no network forwarding or model credentials. ORION owns the turn limits, progress capture and cancellation. [Ollama chat](https://docs.ollama.com/api/chat) · [Tool calling](https://docs.ollama.com/capabilities/tool-calling) · [Network isolation](https://docs.docker.com/engine/network/drivers/none/) |

## Context and editing

The runner keeps the system instructions and the original task throughout the session. It budgets for the tool schema, message framing, template overhead, and the selected profile's full output allowance. When a prompt extends a measured prompt, it uses Ollama's `prompt_eval_count` as the starting point and budgets newly appended material conservatively. When compaction changes the prefix, an upper estimate learned within the attempt includes extra headroom. Unicode bytes keep their conservative cost. [Ollama runtime token counters and overflow handling](https://github.com/ollama/ollama/blob/v0.40.18/llm/llama_server.go)

Compaction removes whole rounds. Each retained tool call keeps its response and call ID when available. A bounded checkpoint uses the current changed files, recent model notes, outstanding work and recent diagnostics. Historical reasoning is dropped from prompts. ORION requests Ollama with truncation and context shifting disabled. A context rejection can trigger up to two retries with more history removed. A response that exceeds the budget for prompt plus reserved output cannot execute tools or declare completion.

The source tools list tracked files, read numbered line ranges, search for literal text, replace an exact span and show Git changes. ORION validates the entire native tool batch or individual Codex request before dispatch. Targeted replacement requires exactly one match in an existing regular UTF-8 file and writes the new content atomically. Relative paths, file sizes, line counts and tool output are bounded. The shell is available for new files, builds, tests and work outside the source tools. It runs under the same Docker limits.

`list_files`, `search` and `git_diff` interpret an empty or omitted `path` as the whole repository. File reads and replacements require a nonempty file path. Qwen 3.5 9B on Ollama 0.40.19 returned an empty scope on four consecutive turns for the tools/3 B02 prompt. Tools/4 normalizes that scope before dispatch. A rejected batch logs the advertised tool name when known, a bounded list of recognized argument names and types, and a specific validation reason. Argument values and call IDs stay out of these diagnostics. Four consecutive rejected batches end with `ToolCallsRejected`.

## Verification and repair

The completion signal is `ORION_COMPLETE` on the first line, followed by a summary. ORION inspects the workspace before acting on it. For configured change tasks, a fresh candidate container checks a snapshot with the configured .NET build, .NET candidate tests, and Vite build. When only baseline tests are configured, the candidate stage uses the tests in the candidate workspace. Candidate checks use the agent image and read a copied snapshot from a read-only submission mount. A bounded set of failing diagnostics is passed back to the model as tool evidence. A digest covers the actual files and modes checked so a later workspace change invalidates the completion decision.

The runner allows at most three candidate verification attempts and two repair attempts. A repeated declaration against the same failed snapshot ends repair. For larger turn budgets it reserves approximately one eighth of the turns for verification and repair, up to twelve. It also reserves one fifth of the execution time, capped at four minutes, before a separate independent-evaluation allowance of up to three minutes. Candidate attempts are individually capped at three minutes within that time. At the reserved boundary, an eligible patch is checked even if the model has yet to declare completion. A cut-off generation or malformed tool batch is retried within the same total budgets when possible.

The independent evaluator still uses fresh evaluator containers after the agent is removed and the final submission is captured. Its pinned tests, functional checks and mutation tests are absent from the agent and candidate images. Their outputs stay outside the coding conversation. Custom tasks without configured verification require manual review. A good candidate result also leaves any existing benchmark manual review criteria in force.

The dashboard shows the active phase, remaining turns, the latest measured and estimated prompt sizes, actual context utilisation when the loaded window is reported, candidate verdicts and repair attempts. Per-turn logs report Ollama's finish reason, generation-limit hits, tool failures and exit codes, and omitted context rounds. Reasoning and raw shell output stay out of execution logs. Bounded compiler or test diagnostics appear in the relevant check result.

## Enable and configure

Run `scripts/Prepare-OrionDeveloper.ps1` from Windows PowerShell with Docker Desktop running Linux containers. The script stages the trusted benchmark commit in a temporary build context and caches dependencies for its .NET and Vite projects. The build can access package repositories. Runtime containers have no network access. Re-run setup after changing the runner, baseline or evaluator. The script prints the resulting image IDs. Tools/4 uses the same runner image protocol and tags as tools/3. Requeue any pending tools/2 attempts under the new version if needed. Completed historical results retain their original version and limits.

Settings go in the ignored `.env` or the environment of the process launching ORION.

| Setting | Purpose |
| --- | --- |
| `Developer__Enabled=true` | Enables new local tasks. The Windows launcher approves the current ORION repository as `orion` when no first repository is specified. |
| `Developer__Repositories__0__Id`, `__Name`, `__Path` | Explicit first repository ID, display name and absolute filesystem path. Use additional zero-based indexes for other approved local repositories. The suite expects the local baseline in repository ID `orion`. |
| `Developer__Repositories__0__Verification__0` | Trusted verification configuration for a custom repository. Add indexed entries for `backend-build`, `candidate-tests`, `baseline-tests` or `frontend-build`. These commands target ORION's project layout. Repositories with a different layout can use the agent's shell and manual review. |
| `Ollama__BaseUrl` | Host-loopback HTTP(S) origin, default `http://127.0.0.1:11434/`. The model picker reads installed local Ollama tags. Pull any compatible tool-calling model into Ollama before selection. |
| `Developer__Image`, `Developer__EvaluatorImage` | Local image tags or IDs. Defaults are `orion-developer:0.3` and `orion-developer-evaluator:0.3`. Attempts record resolved content IDs. Runtime uses only local images. |
| `Developer__DockerContext` | Local Linux Docker context, default `desktop-linux` on Windows. |
| `Developer__ContextLength` | Requested context for custom tasks, default 65,536. Both benchmark profiles request 65,536. |
| `Developer__Limits__Cpus`, `__MemoryMiB`, `__WorkspaceMiB`, `__Pids`, `__Turns`, `__OutputTokens` | Custom task limits. When setting these, supply the full group. Benchmark runs use their selected profile's budgets. |

From **Developer → Development tasks**, select a repository, enter its full Git commit ID and instructions, choose a model and set a timeout. Select **Read-only investigation** for a report that should leave the workspace unchanged. API callers can send `readOnly: true` on custom development requests. The commit must exist locally. The runner exports tracked content for the specified commit. Review the selected commit for any sensitive content before approving a repository. Use **Developer → Benchmarks** to start an individual attempt or queue all six in order. The shared queue admits one attempt at a time. You can cancel an individual attempt or the remaining suite from its detail view.

## Isolation and artifacts

- The worker requires a local Docker Linux engine with its built-in seccomp profile. It uses a non-root UID, dropped capabilities, read-only root filesystem, no privilege escalation, a private process namespace, and capped CPU, memory, PID, workspace and temporary storage. Shell calls are bounded to 90 seconds. Network mode is `none`. The trusted host makes all Ollama requests.
- Images receive a bounded Git archive through stdin. The checkout is initialized with a local Git index for diffing. It has no configured remotes, checkout hooks, host directories, Docker socket, SSH keys, GitHub tokens, ORION database connection or original working tree. The exporter rejects symlinks, submodules, obvious credential files and traversal paths. It cannot identify arbitrary secrets in otherwise ordinary source files.
- The trusted capture container uses the agent image to inspect the workspace while the agent is paused. The agent container is removed before final capture and independent verification. Fresh evaluator containers mount the submission workspace read-only and copy eligible files to scratch storage. Only the evaluator image contains its pinned baseline tests, mutation tests, and functional checks. Tests that need PostgreSQL use a new loopback-only instance within the evaluator. Existing tests run from the evaluator's baseline copy before a separate run of the candidate tests.
- The execution detail stores the patch, changed files, candidate and independent verification results, and bounded turn diagnostics in PostgreSQL. Use **Download diff** to export a patch for review. Capture excludes generated folders such as `bin`, `obj`, `node_modules` and `dist`, and rejects special files and symlinks. Input and capture are bounded to 32 MiB and 40 MiB, with the persisted patch capped at 1.2 MB. Budget exhaustion, timeouts, and cancellation preserve the patch when the Docker daemon remains reachable. A daemon failure or restart can discard a tmpfs before capture.
- The sandbox contains arbitrary local build and test processes using Docker Desktop's Linux VM. ORION trusts the local daemon and the operator-prepared images. Use commits approved for local execution. Model memory is governed by Ollama and the host driver. Docker memory limits apply to the agent and evaluator, and the local ORION queue serializes inference with its own Hermes runs.

## Suite and evaluation

The suite starts from `efcbb54ba45df15eb33cbd083be18bb7b95828ab`. A source and test review found missing validation edge cases for B01, no history date parameters, CSV export, duration analytics, notification persistence or retention policy. No benchmark implementation is present in the baseline. The independent evaluator exercises these behaviors as follows.

| Task | Automated evidence | Review where applicable |
| --- | --- | --- |
| B01 | Original and candidate tests pass. Candidate tests detect at least two validation mutations from an independent list. | Evaluate changes outside tests as prohibited. A legitimate edge case outside the current mutation set can require inspection. |
| B02 | Sydney daylight saving boundary, inclusive date bounds, validation, filtering and pagination via HTTP. | Activity controls and candidate regression tests. |
| B03 | Authentication, filtered CSV, quoted multiline data and formula neutralization. | Download control uses active Activity filters and candidate tests. |
| B04 | Empty and seeded persisted analytics with expected summary statistics and a historical series. | Chart behavior and calculation test coverage. |
| B05 | Completion and failure through real queued runs using a local Hermes fixture. Preference round-trip and persisted in-app outcomes. | Delivery failure isolation, durable deduplication and in-app presentation. |
| B06 | Disabled default, authenticated configuration and preview, deletion of an eligible row and its log, protection of queued, running, recent and unsettled rows. | Batch bound, cutoff-specific regression tests and cleanup logs. |

**Passed** requires that the benchmark's acceptance criteria are satisfied. **Manual Review Required** means the work needs owner inspection after any configured checks pass. Custom edits and read-only reports use this outcome. From the detail view, open **Record manual review** to save a verdict and supporting notes alongside the automated evidence. **Partially Passed** identifies an incomplete result with usable evidence. **Failed** includes prohibited changes, an empty patch on a change task, or failed mandatory builds and regression tests. An unchanged benchmark workspace fails and records the independent checks as skipped. The detail view displays the coding termination reason alongside the queue status and evaluation outcome.

Comparisons group attempts by task, definition hash, commit, sandbox image IDs, agent version, resource profile, complete inference settings, runtime and loaded context when available, hardware metadata and time limit. Historical attempts with no stored profile appear as **Legacy profile**. Completion rate measures attempts that returned an evaluation outcome, including failure and manual review, over recorded comparable attempts. The comparison lists owner review outcomes separately from automatically evaluated evidence.

Token counts sum Ollama's measured counters for each reported turn. Generation speed divides output tokens by generation time. Whole-GPU peak VRAM is sampled through NVIDIA telemetry and can include other host processes. Agent sandbox memory is the container's measured cgroup peak. Per-model peak VRAM, overall Ollama process peak RAM and values unavailable from the local runtime are shown as unavailable.

## Rerun B02 with both profiles

| Profile | Context tokens | Output tokens per turn | Turn limit | B02 wall-clock limit |
| --- | ---: | ---: | ---: | ---: |
| Standard | 65,536 | 4,096 | 48 | 30 minutes |
| Extended | 65,536 | 8,192 | 100 | 30 minutes |

1. Run `scripts/Prepare-OrionDeveloper.ps1` and start the updated application with local development enabled.
2. Open **Developer → Benchmarks** and choose the same installed model for each attempt, such as `qwen3.5:9b`.
3. Select **Standard** under **Resource profile** and choose **Run B02**.
4. Return to **Developer → Benchmarks**, select **Extended**, and choose **Run B02** again. Each attempt appears under its own profile in **Model comparisons**.
5. Open each attempt's details to check the model digest, inference settings, context, turn and generation limits, coding termination, candidate verification, patch and independent checks. Record the remaining B02 review criteria in **Record manual review** when offered.

API clients can send `profile: "standard"` or `profile: "extended"` with `benchmark: "B02"` on the authenticated `POST /api/developer/runs` request. A missing profile selects Standard for benchmark requests.

## Remaining limitations

- Prompt estimates depend on Ollama's reported measurements and the model's chat template. The first prompt uses conservative byte budgeting and a guarded probe for small windows. Models or runtimes that omit metrics may compact earlier, and missing loaded-context metadata leaves actual utilisation unavailable. The effective context is capped by the reported loaded length when available.
- Checkpoints contain observed file names, recent model notes and bounded diagnostics. An older decision that appears only in a dropped round may need to be reconstructed from the workspace.
- Verification targets the configured ORION project layout and uses dependencies cached in the local images. A repository with a different build layout or new uncached packages may need manual review or separately prepared images. Candidate build and test commands execute the submitted project's build logic inside the sandbox.
- `scripts/Test-OrionDeveloperSmoke.ps1 -VerifyDashboard` exercises real Ollama inference with repository listing, a file read, exact replacement, a shell diff check, a captured Git diff, and both verification stages. The opt-in Docker regression test exercises a real compiler failure and exact-text repair with scripted model turns. Set `ORION_TEST_DEVELOPER_DOCKER=1` after preparing the images to run it with `scripts/Test-Orion.ps1`. Measure B02 using the individual rerun steps above.

To add a benchmark, define the instructions, acceptance criteria, observable behavior and fixed limits in `developer/benchmarks.json`. Add independent evidence to `developer/checks.py` and extend `BenchmarkEvaluation.cs` as needed. Use only fixtures in disposable stores. Keep the baseline pinned, increment the definition version, prepare both images, verify the new checks against the unsolved baseline, and keep runs on different definition hashes separate.
