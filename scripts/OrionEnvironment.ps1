$ErrorActionPreference = 'Stop'
$OrionRoot = Split-Path $PSScriptRoot -Parent
$OrionRuntime = Join-Path $OrionRoot '.orion'
$OrionEnvFile = Join-Path $OrionRoot '.env'
$OrionEnvironment = [ordered]@{}
$OrionDefaults = Join-Path $OrionRoot '.env.example'
$OrionLocalFiles = @($OrionDefaults, $OrionEnvFile)
foreach ($OrionLocalFile in $OrionLocalFiles) {
    if (Test-Path -LiteralPath $OrionLocalFile) {
        foreach ($OrionLine in Get-Content -LiteralPath $OrionLocalFile) {
            if ($OrionLine -match '^([A-Za-z][A-Za-z0-9_]*)=(.*)$') {
                $OrionEnvironment[$Matches[1]] = $Matches[2]
            }
        }
    }
}
$OrionGenerated = -not (Test-Path -LiteralPath $OrionEnvFile)
foreach ($OrionName in @('POSTGRES_PASSWORD','Orion__DashboardKey','Orion__EventKey','Orion__ToolKey','Hermes__ApiKey')) {
    if (-not $OrionEnvironment[$OrionName]) {
        $OrionBytes = New-Object byte[] 32
        $OrionRng = [Security.Cryptography.RandomNumberGenerator]::Create()
        try { $OrionRng.GetBytes($OrionBytes) } finally { $OrionRng.Dispose() }
        $OrionEnvironment[$OrionName] = [BitConverter]::ToString($OrionBytes).Replace('-', '').ToLowerInvariant()
        $OrionGenerated = $true
    }
}
if ($OrionGenerated) {
    $OrionEnvironment.GetEnumerator() | ForEach-Object { "$($_.Key)=$($_.Value)" } |
        Set-Content -LiteralPath $OrionEnvFile -Encoding Ascii
}
foreach ($OrionVariable in $OrionEnvironment.GetEnumerator()) {
    [Environment]::SetEnvironmentVariable($OrionVariable.Key, $OrionVariable.Value, 'Process')
}
if ($env:POSTGRES_PASSWORD -notmatch '^[A-Za-z0-9_-]{20,128}$') {
    throw 'POSTGRES_PASSWORD must contain 20 to 128 letters, digits, underscores or dashes.'
}
if ($env:ORION_DB_PORT -notmatch '^\d{1,5}$' -or [int]$env:ORION_DB_PORT -notin (1024..65535)) {
    throw 'ORION_DB_PORT must be a port from 1024 through 65535.'
}
New-Item -ItemType Directory -Path $OrionRuntime -Force | Out-Null
$env:ConnectionStrings__Orion = "Host=127.0.0.1;Port=$env:ORION_DB_PORT;Database=orion;Username=orion;Password=$env:POSTGRES_PASSWORD;Timeout=5;Command Timeout=8"
$env:Orion__Frontend = Join-Path $OrionRoot 'web\dist'
$env:Orion__ToolReceipts = Join-Path $OrionRuntime 'receipts'
$env:Orion__DataProtection = Join-Path $OrionRuntime 'data-protection'
$env:Hermes__Model = $env:ORION_MODEL
if ($env:Developer__Enabled -eq 'true' -and -not $env:Developer__Repositories__0__Id) {
    $env:Developer__Repositories__0__Id = 'orion'
    $env:Developer__Repositories__0__Name = 'ORION'
    $env:Developer__Repositories__0__Path = $OrionRoot
}
$env:DOTNET_NOLOGO = '1'
if (-not $env:NODE_USE_SYSTEM_CA) { $env:NODE_USE_SYSTEM_CA = '1' }
if (Test-Path -LiteralPath (Join-Path $OrionRoot '.orion-tools\nuget')) {
    $env:NUGET_PACKAGES = Join-Path $OrionRoot '.orion-tools\nuget'
}
if (Test-Path -LiteralPath (Join-Path $OrionRoot '.orion-tools\dotnet')) {
    $env:DOTNET_CLI_HOME = Join-Path $OrionRoot '.orion-tools\dotnet'
}
if (-not (Get-Command node -ErrorAction SilentlyContinue)) {
    $OrionNode = Get-ChildItem -Path (Join-Path $OrionRoot '.orion-tools\node-*-win-x64') -Directory -ErrorAction SilentlyContinue | Select-Object -First 1
    if ($OrionNode) { $env:PATH = $OrionNode.FullName + ';' + $env:PATH }
}
$OrionDll = Join-Path $OrionRoot 'src\Orion\bin\Debug\net10.0\Orion.dll'
