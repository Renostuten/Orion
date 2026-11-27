# Architecture

ORION is a modular ASP.NET Core application. `Domain` defines automations, event envelopes, execution states, and scheduling rules. `Application` manages automation changes and admission into the queue. `Infrastructure` owns PostgreSQL, Hermes HTTP, the read-only GitHub adapter and host telemetry. `Api` exposes authenticated reads, mutations and SignalR updates. `Worker` runs the scheduler and execution consumer in the host process. Vite builds the React dashboard and ASP.NET Core serves it on the same origin.

## Persistence and execution

PostgreSQL holds automations, incoming events, queued and historical executions, and ordered logs. Event payloads and Hermes usage use JSONB. The initial migration is under `src/Orion/Infrastructure/Migrations` and the API applies migrations on startup.

The scheduler, event ingestion and manual enqueue commit state before broadcasting a SignalR invalidation. The scheduler keeps a UTC cursor for each enabled cron automation and uses Australia/Sydney for next-occurrence calculations. If the host missed multiple occurrences, it enqueues the stored due occurrence once and advances to the first future occurrence. Editing unrelated fields preserves the schedule cursor. A unique constraint on automation and scheduled timestamp guards against duplicate occurrences.

Event identity uses the normalized source and type and the exact external identifier. Processing persists the envelope and matching execution rows in one transaction. Duplicate submissions return the original receipt and execution IDs. Runs snapshot instructions, trigger context, timeout and retry limits when enqueued. Disabling an automation prevents future admissions and preserves existing queue entries.

The consumer holds a PostgreSQL advisory lease and admits one execution at a time. It records first-queue latency, elapsed execution time across attempts, retry count, outcome, agent result, and model and token metadata when available. Hermes uses a bounded exponential backoff for transient connectivity checks before submission and explicit retryable admission rejections. On a crash, an in-flight execution becomes Interrupted. The worker pauses further admissions until the owning provider confirms settlement. Ambiguous runs are kept for inspection. If Hermes lost the run ID or reports an unknown outcome, stop the isolated gateway and confirm the Ollama work has ended before clearing that run's `RemoteUnsettled` flag in PostgreSQL. Keep the Interrupted record and its logs.

SignalR sends change notifications. The dashboard fetches updated records after receiving them, uses polling during a reconnect, and polls real host telemetry. The backend is the source of truth.

## Hermes permission boundary

The startup script sets a workspace-local `HERMES_HOME` under `.orion` for ORION's gateway. It uses the locally installed Hermes binary, the existing Ollama endpoint and authenticated `gh`. Native `POST /v1/runs` admits work, SSE reports tool progress, and run status supplies the final result. The isolated gateway uses an authenticated loopback port and a single toolset containing `orion_github_activity`. ORION checks the enabled tool inventory before every task. A missing, incompatible or broader profile blocks execution.

The bundled Hermes plugin exposes one fixed operation. Its model-controlled input is a signed, expiring ticket for an exact reporting month. The executable validates the signature and uses fixed GitHub REST GET operations through the installed CLI. The tool accepts no shell commands, repository targets, URLs or HTTP methods. A GitHub report completes only after ORION finds the receipt for its own ticket. Logs avoid raw tool frames and upstream error bodies. Existing GitHub credentials can have broader scopes, so the fixed executable interface and Hermes tool configuration enforce read-only access.

Ordinary report automations receive owner instructions. Events contribute a validated source and type; their payloads stay in PostgreSQL and the inspector. Future write-capable workflows require an explicit execution permission design and owner approval before enabling them.

[Hermes HTTP API](https://hermes-agent.nousresearch.com/docs/user-guide/features/api-server) · [Hermes plugin API](https://hermes-agent.nousresearch.com/docs/developer-guide/plugins)
## Local development

The same PostgreSQL execution table and worker advisory lock serialize Hermes and developer requests. A provider is selected by task kind. Automation history and Overview continue to query rows owned by an automation. Developer rows have a persisted benchmark or task snapshot and use authenticated Developer routes. All progress and cancellation updates use the existing transaction lock and SignalR invalidation.

Both providers record admission before starting external work. The worker confirms settlement with the owning provider before claiming another task. A local runner cannot clear a Hermes run. On restart the worker interrupts the active attempt, tries to recover its workspace artifacts, and confirms cleanup before proceeding. Local attempts have no automatic retries.

The local provider calls Ollama over host loopback and runs model-selected shell commands in a disposable Linux container. It streams updates to the dashboard between turns and commands. Independent verification uses an evaluator image and fresh containers with a read-only submission mount. Project builds and tests, patch evidence and verifier results are saved with the attempt. See [Local development and benchmarks](developer.md).
