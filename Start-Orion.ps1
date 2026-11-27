[CmdletBinding()]
param(
    [switch]$NoHermes,
    [switch]$SkipFrontendBuild
)
$ErrorActionPreference = 'Stop'
. "$PSScriptRoot\scripts\OrionEnvironment.ps1"
Set-Location -LiteralPath $OrionRoot

function Invoke-OrionStep {
    param([string]$Executable, [string[]]$Arguments)
    & $Executable @Arguments
    if ($LASTEXITCODE -ne 0) { throw "$Executable failed with exit code $LASTEXITCODE." }
}

Invoke-OrionStep docker @('compose','up','-d','--wait','postgres')
Invoke-OrionStep dotnet @('build','src/Orion/Orion.csproj')
if (-not $SkipFrontendBuild) {
    $OrionNpm = (Get-Command npm.cmd -ErrorAction Stop).Source
    Push-Location -LiteralPath (Join-Path $OrionRoot 'web')
    try {
        Invoke-OrionStep $OrionNpm @('ci','--no-audit','--no-fund')
        Invoke-OrionStep $OrionNpm @('run','build')
    } finally { Pop-Location }
}
$OrionGatewayProcess = $null
try {
    if (-not $NoHermes) {
        $OrionGatewayScript = Join-Path $OrionRoot 'scripts\Start-OrionHermes.ps1'
        $OrionGatewayProcess = Start-Process -FilePath powershell.exe -WindowStyle Hidden -PassThru -WorkingDirectory $OrionRoot `
            -ArgumentList "-NoProfile -ExecutionPolicy Bypass -File `"$OrionGatewayScript`"" `
            -RedirectStandardOutput (Join-Path $OrionRuntime 'hermes-stdout.log') `
            -RedirectStandardError (Join-Path $OrionRuntime 'hermes-stderr.log')
        $OrionHealthUrl = ([Uri]::new([Uri]$env:Hermes__BaseUrl, 'health')).AbsoluteUri
        $OrionReady = $false
        for ($OrionWait = 0; $OrionWait -lt 35; $OrionWait++) {
            if ($OrionGatewayProcess.HasExited) { break }
            try {
                Invoke-WebRequest -Uri $OrionHealthUrl -UseBasicParsing -TimeoutSec 2 | Out-Null
                $OrionReady = $true
                break
            } catch { Start-Sleep -Seconds 1 }
        }
        if (-not $OrionReady) {
            Write-Warning 'ORION Hermes did not become ready. See .orion/hermes-stderr.log and the System page.'
        }
    }
    Write-Host "ORION dashboard at $env:Orion__Listen"
    Write-Host 'Use Orion__DashboardKey from the local .env file to sign in.'
    Invoke-OrionStep dotnet @($OrionDll)
} finally {
    if ($OrionGatewayProcess -and -not $OrionGatewayProcess.HasExited) {
        # Target the process tree created by this script, including the isolated gateway.
        & taskkill.exe /PID $OrionGatewayProcess.Id /T /F | Out-Null
        $OrionGatewayProcess.Dispose()
    }
}
