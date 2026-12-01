param([switch] $VerifyDashboard, [switch] $CodexLocal, [switch] $CheckHosted, [string] $Model = 'qwen3.5:9b')

$ErrorActionPreference = 'Stop'
if ($CheckHosted -and ($CodexLocal -or $VerifyDashboard)) { throw 'CheckHosted only checks configuration and authorization.' }
$root = Split-Path $PSScriptRoot -Parent
$suffix = [guid]::NewGuid().ToString('N')
$stage = Join-Path ([IO.Path]::GetTempPath()) "orion-developer-smoke-$suffix"
$db = "orion-developer-smoke-$suffix"
$secret = [guid]::NewGuid().ToString('N')
$process = $null
$id = $null
$databaseStarted = $false

try {
    New-Item -ItemType Directory -Path $stage | Out-Null
    $app = Join-Path $stage 'app'
    dotnet build (Join-Path $root 'src/Orion/Orion.csproj') -c Release -o $app
    if ($LASTEXITCODE -ne 0) { throw 'Smoke application build failed.' }
    docker run --detach --name $db --pull=never --publish '127.0.0.1::5432' --env "POSTGRES_PASSWORD=$secret" postgres:17-alpine | Out-Null
    if ($LASTEXITCODE -ne 0) { throw 'The isolated smoke PostgreSQL container could not be started.' }
    $databaseStarted = $true
    for ($attempt = 0; $attempt -lt 40; $attempt++) {
        docker exec $db pg_isready -h 127.0.0.1 -U postgres | Out-Null
        if ($LASTEXITCODE -eq 0) { break }
        Start-Sleep -Milliseconds 250
    }
    if ($LASTEXITCODE -ne 0) { throw 'The isolated smoke database did not become ready.' }
    $dbPort = (docker port $db 5432/tcp).Trim().Split(':')[-1]
    $listener = [Net.Sockets.TcpListener]::new([Net.IPAddress]::Loopback, 0)
    $listener.Start()
    $base = "http://127.0.0.1:$($listener.LocalEndpoint.Port)"
    $listener.Stop()
    $env:ConnectionStrings__Orion = "Host=127.0.0.1;Port=$dbPort;Database=postgres;Username=postgres;Password=$secret"
    $env:Orion__Listen = $base
    $env:Orion__DashboardKey = "$secret-dashboard"
    $env:Orion__EventKey = "$secret-event"
    $env:Orion__Frontend = Join-Path $root 'web/dist'
    $env:Developer__Enabled = 'true'
    $env:Developer__Repositories__0__Id = 'orion'
    $env:Developer__Repositories__0__Name = 'ORION'
    $env:Developer__Repositories__0__Path = $root
    $env:Ollama__BaseUrl = 'http://127.0.0.1:11434/'
    $env:Developer__Codex__HostedEnabled = if ($CheckHosted) { 'true' } else { 'false' }
    if ($CheckHosted) { $env:Developer__Codex__StateDirectory = Join-Path $stage 'codex' }
    if ($CodexLocal) {
        $repository = Join-Path $stage 'repo'
        New-Item -ItemType Directory -Path $repository | Out-Null
        [IO.File]::WriteAllText((Join-Path $repository 'README.md'), "# Codex Smoke`n`nDisposable development repository.`n")
        git -C $repository init --quiet
        if ($LASTEXITCODE -ne 0) { throw 'Could not initialize the disposable repository.' }
        git -C $repository -c core.autocrlf=false add README.md
        if ($LASTEXITCODE -ne 0) { throw 'Could not stage the disposable README.' }
        git -C $repository -c user.name=ORION -c user.email=orion@localhost -c core.hooksPath=/dev/null commit --quiet -m 'Disposable smoke baseline'
        if ($LASTEXITCODE -ne 0) { throw 'Could not commit the disposable README.' }
        $commit = git -C $repository rev-parse HEAD
        if ($LASTEXITCODE -ne 0) { throw 'Could not resolve the disposable smoke commit.' }
        $env:Developer__Repositories__0__Id = 'codex-smoke'
        $env:Developer__Repositories__0__Name = 'Codex Smoke'
        $env:Developer__Repositories__0__Path = $repository
        $env:Developer__Codex__LocalEnabled = 'true'
        $env:Developer__Codex__StateDirectory = Join-Path $stage 'codex'
        $env:Developer__Codex__LocalContextWindow = '65536'
    }
    $process = Start-Process -FilePath dotnet -ArgumentList ('"' + (Join-Path $app 'Orion.dll') + '"') -PassThru -WindowStyle Hidden -RedirectStandardOutput (Join-Path $stage 'stdout.log') -RedirectStandardError (Join-Path $stage 'stderr.log')
    $headers = @{ 'X-Orion-Request' = '1' }
    $ready = $false
    for ($attempt = 0; $attempt -lt 40; $attempt++) {
        if ($process.HasExited) { throw 'The isolated smoke application exited during startup.' }
        try {
            Invoke-RestMethod "$base/api/session" -Method Post -ContentType 'application/json' -Headers $headers -SessionVariable session -Body (@{ key = "$secret-dashboard" } | ConvertTo-Json)
            $ready = $true
            break
        } catch { Start-Sleep -Milliseconds 250 }
    }
    if (-not $ready) { throw 'The isolated smoke application did not start.' }
    $catalog = Invoke-RestMethod "$base/api/developer/catalog" -WebSession $session
    if ($CheckHosted) {
        if ($catalog.codex.hostedBlocker -or -not $catalog.codex.hostedModel) { throw $catalog.codex.hostedBlocker }
        $rejected = $false
        try {
            Invoke-RestMethod "$base/api/developer/runs" -Method Post -ContentType 'application/json' -Headers $headers -WebSession $session -Body (@{
                harness = 'codex-hosted'
                repository = 'orion'
                profile = 'invalid-for-custom'
                model = $catalog.codex.hostedModel
                hostedUsageConfirmed = $false
            } | ConvertTo-Json) | Out-Null
        } catch {
            if (-not $_.Exception.Response -or [int]$_.Exception.Response.StatusCode -ne 400) { throw }
            $body = $_.ErrorDetails.Message
            if (-not $body) {
                $reader = [IO.StreamReader]::new($_.Exception.Response.GetResponseStream())
                try { $body = $reader.ReadToEnd() } finally { $reader.Dispose() }
            }
            if ($body -notmatch 'Confirm hosted usage') { throw }
            $rejected = $true
        }
        if (-not $rejected) { throw 'The API did not reject the unconfirmed hosted request.' }
        $history = Invoke-RestMethod "$base/api/developer/runs?benchmark=false" -WebSession $session
        if ($history.total -ne 0) { throw 'The readiness probe unexpectedly created a benchmark attempt.' }
        [pscustomobject]@{
            Codex = $catalog.codex.version
            ConfiguredModel = $catalog.codex.hostedModel
            Authentication = $catalog.codex.hostedAuthentication
            UnconfirmedRunRejected = $rejected
            QueuedAttempts = $history.total
        }
        return
    }
    if ($Model -notin $catalog.models.name) { throw "Install the local $Model model before running this smoke test." }
    if ($CodexLocal -and $catalog.codex.localBlocker) { throw $catalog.codex.localBlocker }
    $payload = @{
        repository = 'orion'
        commit = $catalog.commit
        model = $Model
        timeoutSeconds = 360
        instructions = @'
Use list_files with {"path":""} to explore the repository. Read the first lines of README.md using read_file.
Use replace_text to replace "# ORION\n\n" with "# ORION\n\nORION_DEVELOPER_SMOKE_02\n\n" in README.md. Alter only README.md.
Run git diff --check using shell, then inspect the patch using git_diff. Summarize the edit and the result of git diff --check.
'@
    }
    if ($CodexLocal) {
        $payload.harness = 'codex-local'
        $payload.repository = 'codex-smoke'
        $payload.commit = $commit
        $payload.instructions = @'
Give a brief user-facing progress update. Use list_files with {} and read_file for lines 1 through 3 of README.md.
Use replace_text to replace "# Codex Smoke\n\n" with "# Codex Smoke\n\nORION_DEVELOPER_SMOKE_02\n\n" in README.md. Alter only README.md.
Call shell with exactly "orion_smoke_missing_command" as an expected-failure probe. Let the exit code propagate, then continue.
Use shell to run this verification command:
git diff --check && rg -n '^ORION_DEVELOPER_SMOKE_02$' README.md && test "$PWD" = /work/repo && test ! -e /var/run/docker.sock && test -z "${OPENAI_API_KEY+x}" && test "$(ls /sys/class/net)" = lo
Inspect the patch using git_diff. In the final answer, summarize the change and report git diff --check and the isolation checks.
'@
    }
    try {
        $queued = Invoke-RestMethod "$base/api/developer/runs" -Method Post -ContentType 'application/json' -Headers $headers -WebSession $session -Body ($payload | ConvertTo-Json)
    } catch {
        $message = $_.ErrorDetails.Message
        if (-not $message -and $_.Exception.Response) {
            $responseReader = [IO.StreamReader]::new($_.Exception.Response.GetResponseStream())
            try { $message = $responseReader.ReadToEnd() } finally { $responseReader.Dispose() }
        }
        if ($message) { throw "The smoke request was rejected. $(($message | ConvertFrom-Json).detail)" }
        Get-Content -LiteralPath (Join-Path $stage 'stdout.log') | Select-Object -Last 12 | Write-Host
        throw
    }
    $id = $queued.ids[0]
    $last = ''
    $deadline = [DateTimeOffset]::UtcNow.AddSeconds(420)
    do {
        Start-Sleep -Seconds 2
        $detail = Invoke-RestMethod "$base/api/developer/runs/$id" -WebSession $session
        $activity = "$($detail.run.status) / $($detail.run.phase) / $($detail.logs.Count) log entries"
        if ($CodexLocal) { $activity += " / $($detail.result.codex.toolCalls) tool calls" }
        if ($activity -ne $last) {
            Write-Host $activity
            $last = $activity
        }
    } while ($detail.run.status -in @('Queued', 'Running') -and -not $process.HasExited -and [DateTimeOffset]::UtcNow -lt $deadline)
    $expectedTools = @('list_files', 'read_file', 'replace_text', 'shell', 'git_diff')
    $codingEvidence = if ($CodexLocal) {
        $tools = @($detail.result.codex.activity | ForEach-Object { $_.tool } | Where-Object { $_ })
        $completedTools = @($tools | Where-Object exitCode -eq 0 | ForEach-Object { $_.name })
        $missingTools = @($expectedTools | Where-Object { $_ -notin $completedTools })
        $missingCommand = @($tools | Where-Object { $_.command -eq 'orion_smoke_missing_command' -and $_.exitCode -eq 127 })
        $read = @($tools | Where-Object { $_.name -eq 'read_file' -and $_.path -eq 'README.md' -and $_.startLine -eq 1 -and $_.endLine -eq 3 })
        $edit = @($tools | Where-Object { $_.name -eq 'replace_text' -and $_.path -eq 'README.md' })
        $verification = @($tools | Where-Object {
            $_.name -eq 'shell' -and $_.exitCode -eq 0 -and $_.stdout -match '\d+:ORION_DEVELOPER_SMOKE_02' -and
            $_.command -match 'git diff --check' -and $_.command -match '/work/repo' -and
            $_.command -match '/var/run/docker.sock' -and $_.command -match 'OPENAI_API_KEY' -and $_.command -match '/sys/class/net'
        })
        $detail.run.spec.inferenceProvider -eq 'Ollama' -and $detail.result.codex.toolCalls -ge ($expectedTools.Count + 1) -and
            $detail.result.codex.toolFailures -ge 1 -and $missingCommand.Count -eq 1 -and $missingCommand[0].stderr -match 'not found' -and
            $read.Count -ge 1 -and $edit.Count -ge 1 -and $verification.Count -ge 1 -and $detail.result.codex.elapsedMs -gt 0 -and
            $detail.result.codex.workspace.changedFiles -eq 1 -and $detail.result.codingTermination -eq 'Completed'
    } else {
        $missingTools = @($expectedTools | Where-Object { ($detail.logs.message -join "`n") -notmatch ('\b{0} exit 0\b' -f $_) })
        $detail.result.codingVerification[-1].status -eq 'Passed' -and $detail.result.coding.rejectedToolBatches -eq 0
    }
    $expectedChecks = if ($CodexLocal) { 0 } else { 3 }
    if ($detail.run.outcome -ne 'ManualReviewRequired' -or $detail.result.changes.files.Count -ne 1 -or
        $detail.result.changes.files[0] -ne 'README.md' -or $detail.result.changes.diff -notmatch '\+ORION_DEVELOPER_SMOKE_02' -or
        @($detail.result.checks | Where-Object { $_ -and -not $_.passed }).Count -gt 0 -or
        @($detail.result.checks | Where-Object { $_ }).Count -ne $expectedChecks -or
        $detail.result.totalTokens -le 0 -or -not $codingEvidence -or $missingTools.Count -gt 0 -or
        $detail.result.output -notmatch 'git diff --check') {
        foreach ($log in $detail.logs) { Write-Host $log.message }
        foreach ($tool in $tools) { Write-Host "#$($tool.call) $($tool.name) $($tool.path) $($tool.command) $($tool.exitCode) $($tool.stderr)" }
        foreach ($check in $detail.result.checks) {
            if (-not $check.passed) { Write-Host $check.output }
        }
        throw "The coding smoke test did not produce the expected evidence. Missing tools: $($missingTools -join ', '). $($detail.run.error)"
    }
    [pscustomobject]@{
        Model = $detail.run.spec.model.name
        Ollama = $detail.result.ollamaVersion
        Agent = $detail.result.agent
        Outcome = $detail.run.outcome
        Context = $detail.result.actualContextLength
        Tokens = $detail.result.totalTokens
        Turns = $detail.result.coding.turn
        RejectedBatches = $detail.result.coding.rejectedToolBatches
        CodexToolCalls = $detail.result.codex.toolCalls
        CodexToolFailures = $detail.result.codex.toolFailures
        CodexElapsedMs = $detail.result.codex.elapsedMs
        Tools = $expectedTools -join ', '
        Files = $detail.result.changes.files -join ', '
        Checks = $detail.result.checks.name -join ', '
    }
    if ($VerifyDashboard) {
        $node = (Get-Command node.exe -ErrorAction SilentlyContinue).Source
        if (-not $node) {
            $localNode = Get-ChildItem -Path (Join-Path $root '.orion-tools/node-*-win-x64') -Directory | Select-Object -First 1
            if ($localNode) { $node = Join-Path $localNode.FullName 'node.exe' }
        }
        if (-not $node) { throw 'Node.js is required for dashboard verification.' }
        $env:ORION_DEVELOPER_SMOKE_URL = $base
        $env:ORION_DEVELOPER_SMOKE_RUN = $id
        $env:ORION_DEVELOPER_SMOKE_HARNESS = $payload.harness
        & $node (Join-Path $PSScriptRoot 'Test-OrionDeveloperDashboard.cjs')
        if ($LASTEXITCODE -ne 0) { throw 'The dashboard smoke test failed.' }
    }
} finally {
    if ($process -and -not $process.HasExited) { Stop-Process -Id $process.Id -Force }
    if ($id) {
        $runKey = ([Guid] $id).ToString('N')
        foreach ($role in @('agent', 'candidate', 'verify', 'capture')) {
            $container = "orion-dev-$runKey-$role"
            if (docker ps -aq --filter "name=^/$container$") { docker rm -f $container | Out-Null }
        }
        $volume = "orion-dev-$runKey-workspace"
        if ((docker volume ls -q --filter "name=$volume") -contains $volume) { docker volume rm $volume | Out-Null }
    }
    if ($databaseStarted) { docker rm -f $db | Out-Null }
    $tempRoot = [IO.Path]::GetFullPath([IO.Path]::GetTempPath()).TrimEnd('\', '/') + [IO.Path]::DirectorySeparatorChar
    if (([IO.Path]::GetFullPath($stage)).StartsWith($tempRoot, [StringComparison]::OrdinalIgnoreCase) -and (Test-Path -LiteralPath $stage)) {
        Remove-Item -LiteralPath $stage -Recurse -Force
    }
}
