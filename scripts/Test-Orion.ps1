$ErrorActionPreference = 'Stop'
. "$PSScriptRoot\OrionEnvironment.ps1"
Set-Location -LiteralPath $OrionRoot
docker compose up -d --no-recreate --wait postgres
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
$env:ORION_TEST_CONNECTION = $env:ConnectionStrings__Orion
dotnet test tests/Orion.Tests/Orion.Tests.csproj -c Release
exit $LASTEXITCODE
