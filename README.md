# ORION

ORION runs private personal automations through the existing Hermes Agent and Ollama installation. The dashboard tracks queued work, completed reports, events, schedules and local service health.

## Start on Windows

You need the .NET 10 SDK, Docker Desktop running Linux containers, Node.js 22.12+ (24 LTS recommended), and the working Hermes, Ollama and GitHub CLI installations. Run these commands in a regular user terminal from this directory:

```powershell
powershell.exe -NoProfile -ExecutionPolicy Bypass -File .\Start-Orion.ps1
```

Open **http://127.0.0.1:5180** and sign in with `Orion__DashboardKey` from the ignored local `.env` file. The script generates secrets on the first run, starts PostgreSQL, builds the API and dashboard, applies migrations, and starts a separate Hermes gateway on port 8643. It uses the installed `qwen3.5:9b` model with the 65,536-token Hermes context setting. Keep the startup terminal open for unattended work. Ctrl+C stops the foreground application. Docker keeps the database volume, so execution history is available on restart.

Use `.env.example` to see configurable ports, keys and the model. The normal startup command works without copying it. `-SkipFrontendBuild` reuses an existing `web/dist` build. `-NoHermes` starts ORION without launching a gateway, so you can inspect history and connection failures or use an independently started ORION gateway. Supported Hermes versions need the authenticated native runs, tool-inventory and streaming APIs. The initial target is installed Hermes Agent **0.23.3**.

## Try the workflows

- **Automations → GitHub Activity Monitor → Run now** reports on the current month. The recurring schedule runs at 9:00 am on the first of each month in Australia/Sydney and reports on the previous completed month.
- **Events → Send test event** sends `orion.local/test`, matches the seeded Local Event Check and runs it through Hermes. The inspector shows the saved JSON and links to the resulting run.
- **Activity** shows results and progress logs. **System** shows connection checks, loaded models, the worker, uptime and available Windows/NVIDIA telemetry.

GitHub commit search covers indexed default-branch commits visible to the authenticated account. It has limits around other branches, indexing, identity matching and search-date interpretation. The report includes those limits. [GitHub commit search documentation](https://docs.github.com/en/search-github/searching-on-github/searching-commits)

## Build and test

```powershell
dotnet build src/Orion/Orion.csproj -c Release
npm.cmd --prefix web ci
npm.cmd --prefix web run build
powershell.exe -NoProfile -ExecutionPolicy Bypass -File .\scripts\Test-Orion.ps1
```

The test script runs domain, HTTP client and PostgreSQL integration tests. The PostgreSQL test creates and removes a randomly named test database using the Docker-provisioned role. `dotnet test tests/Orion.Tests/Orion.Tests.csproj -c Release` runs without PostgreSQL when `ORION_TEST_CONNECTION` is unset.

With ORION running, exercise the real Hermes gateway and GitHub CLI:

```powershell
powershell.exe -NoProfile -ExecutionPolicy Bypass -File .\scripts\Test-OrionSmoke.ps1
```

The live smoke test creates a GitHub run plus a local test event and checks the persisted results. Its executions appear in Activity.

## Local and remote access

The dashboard always requires its access key. Generic events use the separate `Orion__EventKey`. Keep `.env`, `.orion` and the PostgreSQL volume private. For remote use, route only the dashboard through your existing private HTTPS access, and add its DNS name to `AllowedHosts` if the proxy preserves the external host header. Forward HTTPS scheme information from the local proxy for Secure cookies. The startup script configures loopback listeners and leaves your firewall and Tailscale settings alone.

See [Architecture](docs/architecture.md) for the queue, schedule and permission model and [Automations and integrations](docs/integrations.md) for adding a workflow and sending authenticated events.
