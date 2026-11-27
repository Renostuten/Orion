param([int]$TimeoutSeconds = 780)
$ErrorActionPreference = 'Stop'
. "$PSScriptRoot\OrionEnvironment.ps1"
$headers = @{ 'X-Orion-Request' = '1' }
$baseUrl = $env:Orion__Listen
Invoke-RestMethod -Uri "$baseUrl/api/session" -Method Post -Headers $headers -ContentType 'application/json' -Body (
    @{ key = $env:Orion__DashboardKey } | ConvertTo-Json -Compress
) -SessionVariable orionSession | Out-Null

$system = Invoke-RestMethod -Uri "$baseUrl/api/system" -WebSession $orionSession
if (-not $system.hermes.restricted -or -not $system.ollama.connected) {
    throw "The real integration requires Ollama and restricted Hermes. $($system.hermes.detail)"
}
$rows = Invoke-RestMethod -Uri "$baseUrl/api/automations" -WebSession $orionSession
$monitor = ($rows | Where-Object { $_.automation.kind -eq 'GitHubActivity' } | Select-Object -First 1).automation
if (-not $monitor.enabled) { throw 'Enable the GitHub Activity Monitor first.' }
$github = Invoke-RestMethod -Uri "$baseUrl/api/automations/$($monitor.id)/run" -Method Post -Headers $headers -WebSession $orionSession
Write-Host "GitHub execution $($github.id) queued."
$event = Invoke-RestMethod -Uri "$baseUrl/api/events/test" -Method Post -Headers $headers -WebSession $orionSession
if ($event.executionIds.Count -eq 0) { throw 'No automation matched the local event.' }
Write-Host "Test event $($event.id) matched $($event.executionIds.Count) automation(s)."

$expires = (Get-Date).AddSeconds($TimeoutSeconds)
foreach ($id in @($github.id) + @($event.executionIds)) {
    do {
        $state = Invoke-RestMethod -Uri "$baseUrl/api/executions/$id" -WebSession $orionSession
        if ($state.run.status -in @('Failed', 'Interrupted', 'Cancelled')) {
            $state.logs | ForEach-Object { Write-Host $_.message }
            throw "Execution $id ended $($state.run.status). $($state.error)"
        }
        if ($state.run.status -eq 'Completed') {
            if (-not $state.response) { throw "Execution $id has no persisted response." }
            if ($id -eq $github.id -and -not ($state.logs.message -contains 'Verified GitHub CLI lookup for the requested month.')) {
                throw 'GitHub tool receipt was missing.'
            }
            Write-Host "$($state.run.automationName) completed through $($state.model)."
            break
        }
        if ((Get-Date) -ge $expires) { throw "Execution $id exceeded the smoke test deadline." }
        Start-Sleep -Seconds 3
    } while ($true)
}
