# Local development and benchmarks

ORION V0.2 runs repository-level development through installed Ollama models. Qwen 3.5 9B in Q4_K_M was verified through the authenticated Developer API with Ollama 0.40.18 and Docker Desktop 4.100.1 on Windows. It explored the pinned ORION tree, edited a README in its workspace, and returned its patch. The separate evaluator built .NET, ran the existing test project with a temporary PostgreSQL database, and built Vite. The dashboard reads the same persisted results exposed by the API.

## Framework choice

| Candidate | Fit | Decision |
| --- | --- | --- |
| Hermes Agent | Ollama support, tool execution and Docker terminal backend. Profiles separate state. Tool isolation depends on the execution backend and configuration. | Retain the installed Hermes integration for reports. A development profile would require separate validation of toolsets, process mounts and session cleanup. [Profiles](https://hermes-agent.nousresearch.com/docs/user-guide/profiles) · [Docker setup](https://hermes-agent.nousresearch.com/docs/user-guide/docker) |
| OpenCode | Local Ollama model discovery, repository read/edit/shell tools and a headless JSON CLI. Process-level containment still needs a sandbox outside the CLI permissions configuration. | Viable if a future version needs richer editing or context management. OpenCode was absent from the workstation and this integration was not exercised. [Models](https://opencode.ai/docs/models/) · [CLI](https://opencode.ai/docs/cli/commands) · [Permissions](https://opencode.ai/docs/permissions) |
| Aider | Ollama support, repository maps, patch-oriented editing and a scripting interface. It includes test commands and exposes a fixed-context setting. | Viable for a supervised editing workflow. Aider was absent from the workstation and this integration was not exercised. [Ollama](https://aider.chat/docs/llms/ollama.html) · [Scripting](https://aider.chat/docs/scripting.html) · [Options](https://aider.chat/docs/config/options.html) |
| ORION Ollama tools/2 | Native chat tool calls, bounded iterative shell exploration and editing, build/test commands and native token and timing counters. Linux Docker provides the execution boundary on Windows. | Selected. Inference stays on host loopback, so the isolated command process needs no network forwarding or model credentials. ORION owns the turn limits, progress capture and cancellation. [Ollama chat](https://docs.ollama.com/api/chat) · [Tool calling](https://docs.ollama.com/capabilities/tool-calling) · [Network isolation](https://docs.docker.com/engine/network/drivers/none/) |

The runner retains the system instructions and task, the latest continuation instruction, and recent complete turns that fit its estimated context budget. Logs report token counts, Ollama's finish reason, tool-call counts and exit codes, omitted context rounds, continuation requests and coding termination. Raw thinking and shell output stay out of the execution logs.

The agent signals completion with `ORION_COMPLETE` followed by a summary. The runner checks the workspace before accepting that signal. If the model stops at a plan, hits the generation limit, or sends a malformed tool batch, the runner gives it another turn when budgets allow. It allows three continuation requests against the same observed workspace state and checks for repeated shell exchanges. All requests count against the same execution timeout and turn budget.

## Enable and configure

Run `scripts/Prepare-OrionDeveloper.ps1` from Windows PowerShell with Docker Desktop running Linux containers. The script stages the trusted benchmark commit in a temporary build context and caches dependencies for its .NET and Vite projects. The build can access package repositories. Runtime containers have no network access. Re-run setup after changing the baseline or evaluator. The script prints the resulting image IDs. Retain the images while attempts that reference them are queued.

Settings go in the ignored `.env` or the environment of the process launching ORION.

| Setting | Purpose |
| --- | --- |
| `Developer__Enabled=true` | Enables new local tasks. The Windows launcher approves the current ORION repository as `orion` when no first repository is specified. |
| `Developer__Repositories__0__Id`, `__Name`, `__Path` | Explicit first repository ID, display name and absolute filesystem path. Use additional zero-based indexes for other approved local repositories. The suite expects the local baseline in repository ID `orion`. |
| `Developer__Repositories__0__Verification__0` | Trusted verification configuration for a custom repository. Add indexed entries for `backend-build`, `candidate-tests`, `baseline-tests` or `frontend-build`. These commands target ORION's project layout. Repositories with a different layout can use the agent's shell and manual review. |
| `Ollama__BaseUrl` | Host-loopback HTTP(S) origin, default `http://127.0.0.1:11434/`. The model picker reads installed local Ollama tags. Pull any compatible tool-calling model into Ollama before selection. |
| `Developer__Image`, `Developer__EvaluatorImage` | Local image tags or IDs. Defaults are `orion-developer:0.2` and `orion-developer-evaluator:0.2`. Runs record resolved content IDs; runtime never pulls an image. |
| `Developer__DockerContext` | Local Linux Docker context, default `desktop-linux` on Windows. |
| `Developer__ContextLength` | Requested context for custom tasks, default 65,536. Benchmark context is defined in the catalog. |
| `Developer__Limits__Cpus`, `__MemoryMiB`, `__WorkspaceMiB`, `__Pids`, `__Turns`, `__OutputTokens` | Custom task limits. When setting these, supply the full group. Benchmark runs use the catalog's fixed budgets. |

From **Developer → Development tasks**, select a repository, enter its full Git commit ID and instructions, choose a model and set a timeout. Select **Read-only investigation** for a report that should leave the workspace unchanged. API callers can send `readOnly: true` on custom development requests. The commit must exist locally. The runner exports tracked content for the specified commit. Review the selected commit for any sensitive content before approving a repository. Use **Developer → Benchmarks** to start an individual attempt or queue all six in order. The shared queue admits one attempt at a time. You can cancel an individual attempt or the remaining suite from its detail view.

## Isolation and artifacts

- The worker requires a local Docker Linux engine with its built-in seccomp profile. It uses a non-root UID, dropped capabilities, read-only root filesystem, no privilege escalation, a private process namespace, and capped CPU, memory, PID, workspace and temporary storage. Shell calls are bounded to 90 seconds. Network mode is `none`. The trusted host makes all Ollama requests.
- Images receive a bounded Git archive through stdin. The checkout is initialized with a local Git index for diffing. It has no configured remotes, checkout hooks, host directories, Docker socket, SSH keys, GitHub tokens, ORION database connection or original working tree. The exporter rejects symlinks, submodules, obvious credential files and traversal paths. It cannot identify arbitrary secrets in otherwise ordinary source files.
- The trusted capture container inspects the workspace while the agent is paused. The agent container is removed before final capture and independent verification. Fresh evaluator containers mount the submission workspace read-only and copy eligible files to scratch storage. Evaluator code, its pinned baseline tests and package cache live in the read-only evaluator image and are absent from the agent image. Tests that need PostgreSQL use a new loopback-only instance within the evaluator. Existing tests run from the evaluator's baseline copy before a separate run of the candidate tests.
- The execution detail stores the patch, changed files, independent build and test outputs, and bounded turn diagnostics in PostgreSQL. Use **Download diff** to export a patch for review. Capture excludes generated folders such as `bin`, `obj`, `node_modules` and `dist`, and rejects special files and symlinks. Input and capture are bounded to 32 MiB and 40 MiB, with the persisted patch capped at 1.2 MB. Timed-out and cancelled executions keep captured changes when the Docker daemon is reachable. Daemon failure or sandbox restart can discard a tmpfs that has not been captured.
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

Comparisons group attempts by task, definition hash, commit, sandbox image IDs, agent version, runtime and loaded context when available, hardware metadata and budget. Attempts with changed definitions or build images appear in separate groups. The same attempt can be repeated with the same model or a different model. Completion rate here measures attempts that returned an evaluation outcome, including failure and manual review, over recorded comparable attempts. A review result is displayed separately from an automatic pass.

Token counts sum Ollama's measured counters for each reported turn. Generation speed divides output tokens by generation time. Whole-GPU peak VRAM is sampled through NVIDIA telemetry and can include other host processes. Agent sandbox memory is the container's measured cgroup peak. Per-model peak VRAM, overall Ollama process peak RAM and values unavailable from the local runtime are shown as unavailable.

To add a benchmark, define the instructions, acceptance criteria, observable behavior and fixed limits in `developer/benchmarks.json`. Add independent evidence to `developer/checks.py` and extend `BenchmarkEvaluation.cs` as needed. Use only fixtures in disposable stores. Keep the baseline pinned, increment the definition version, prepare both images, verify the new checks against the unsolved baseline, and keep runs on different definition hashes separate.
