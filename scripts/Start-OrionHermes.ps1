$ErrorActionPreference = 'Stop'
. "$PSScriptRoot\OrionEnvironment.ps1"

$OrionHermesHome = Join-Path $OrionRuntime 'hermes'
$OrionMarker = Join-Path $OrionHermesHome 'orion-profile'
if ((Test-Path -LiteralPath $OrionHermesHome) -and -not (Test-Path -LiteralPath $OrionMarker)) {
    throw 'This Hermes directory was not created by ORION. Move it out of the .orion directory before continuing.'
}
if (-not (Test-Path -LiteralPath $OrionDll)) { throw 'Build ORION before starting its Hermes gateway.' }
$OrionHermes = (Get-Command hermes -ErrorAction Stop).Source
$OrionDotnet = (Get-Command dotnet -ErrorAction Stop).Source
$OrionGh = (Get-Command gh -ErrorAction Stop).Source
$OrionApi = [Uri]$env:Hermes__BaseUrl
$OrionOllama = [Uri]$env:Ollama__BaseUrl
if ($OrionApi.Scheme -ne 'http' -or $OrionApi.Host -ne '127.0.0.1' -or $OrionApi.AbsolutePath -ne '/') {
    throw 'The managed Hermes gateway requires an HTTP origin on 127.0.0.1.'
}
if ($OrionOllama.Scheme -ne 'http' -or -not $OrionOllama.IsLoopback -or $OrionOllama.AbsolutePath -ne '/') {
    throw 'Use a local Ollama HTTP origin.'
}
if ($env:ORION_MODEL -notmatch '^[A-Za-z0-9_.:/-]{1,100}$' -or
    $env:ORION_CONTEXT_LENGTH -notmatch '^[0-9]{4,6}$') {
    throw 'Invalid ORION model name or context length.'
}
if (Get-NetTCPConnection -LocalPort $OrionApi.Port -State Listen -ErrorAction SilentlyContinue) {
    throw 'The ORION Hermes port is already in use.'
}
New-Item -ItemType Directory -Path $OrionHermesHome -Force | Out-Null
Set-Content -LiteralPath $OrionMarker -Value 'ORION managed Hermes home' -Encoding Ascii
$OrionProfileConfig = @{
    model = @{ default = $env:ORION_MODEL; provider = 'custom'; base_url = $OrionOllama.AbsoluteUri + 'v1'; context_length = [int]$env:ORION_CONTEXT_LENGTH }
    platform_toolsets = @{ api_server = @('orion-github') }
    plugins = @{ enabled = @('orion-github') }
    memory = @{ memory_enabled = $false; user_profile_enabled = $false }
    auxiliary = @{ title_generation = @{ enabled = $false } }
    agent = @{ max_turns = 12 }
}
$OrionProfileConfig | ConvertTo-Json -Depth 12 | Set-Content -LiteralPath (Join-Path $OrionHermesHome 'config.yaml') -Encoding Ascii
$OrionPlugin = Join-Path $OrionHermesHome 'plugins\orion-github'
New-Item -ItemType Directory -Path $OrionPlugin -Force | Out-Null
Copy-Item -LiteralPath (Join-Path $OrionRoot 'hermes\orion-github\plugin.yaml'), (Join-Path $OrionRoot 'hermes\orion-github\__init__.py') -Destination $OrionPlugin -Force
$env:HERMES_HOME = $OrionHermesHome
$env:ORION_TOOL_DOTNET = $OrionDotnet
$env:ORION_TOOL_DLL = $OrionDll
$env:ORION_TOOL_GH = $OrionGh
$env:API_SERVER_ENABLED = 'true'
$env:API_SERVER_HOST = '127.0.0.1'
$env:API_SERVER_PORT = [string]$OrionApi.Port
$env:API_SERVER_KEY = $env:Hermes__ApiKey
# The custom OpenAI-compatible Ollama endpoint uses a non-secret placeholder.
$env:OPENAI_API_KEY = 'ollama'
Set-Location -LiteralPath $OrionHermesHome
& $OrionHermes gateway run
exit $LASTEXITCODE
