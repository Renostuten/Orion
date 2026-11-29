param([string] $Image = 'orion-developer:0.3', [string] $EvaluatorImage = 'orion-developer-evaluator:0.3')

$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot -Parent
$catalog = Get-Content (Join-Path $root 'developer/benchmarks.json') -Raw | ConvertFrom-Json
$stage = Join-Path ([IO.Path]::GetTempPath()) ('orion-developer-' + [guid]::NewGuid().ToString('N'))
try {
    New-Item -ItemType Directory -Path $stage | Out-Null
    foreach ($file in @('Dockerfile', 'runner.py', 'workspace.py', 'checks.py')) {
        Copy-Item -LiteralPath (Join-Path $root "developer/$file") -Destination $stage
    }
    New-Item -ItemType Directory -Path (Join-Path $stage 'baseline') | Out-Null
    $archive = Join-Path $stage 'baseline.tar'
    git -C $root -c core.autocrlf=false -c core.eol=lf archive --format=tar -o $archive $catalog.commit
    if ($LASTEXITCODE -ne 0) { throw 'The benchmark baseline commit is unavailable.' }
    tar -xf $archive -C (Join-Path $stage 'baseline')
    if ($LASTEXITCODE -ne 0) { throw 'Could not unpack the trusted benchmark baseline.' }
    Remove-Item -LiteralPath $archive
    docker build --target worker --label "org.orion.developer.baseline=$($catalog.commit)" --label 'org.orion.developer.role=agent' --tag $Image $stage
    if ($LASTEXITCODE -ne 0) { throw 'The developer sandbox image build failed.' }
    docker build --target evaluator --label "org.orion.developer.baseline=$($catalog.commit)" --label 'org.orion.developer.role=evaluator' --tag $EvaluatorImage $stage
    if ($LASTEXITCODE -ne 0) { throw 'The developer evaluator image build failed.' }
    docker image inspect --format '{{.Id}}' $Image $EvaluatorImage
    if ($LASTEXITCODE -ne 0) { throw 'Could not resolve the sandbox image ID.' }
} finally {
    $tempRoot = [IO.Path]::GetFullPath([IO.Path]::GetTempPath()).TrimEnd('\', '/') + [IO.Path]::DirectorySeparatorChar
    if (([IO.Path]::GetFullPath($stage)).StartsWith($tempRoot, [StringComparison]::OrdinalIgnoreCase) -and
        (Test-Path -LiteralPath $stage)) {
        Remove-Item -LiteralPath $stage -Recurse -Force
    }
}
