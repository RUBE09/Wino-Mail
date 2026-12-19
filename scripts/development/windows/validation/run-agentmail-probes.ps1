#requires -Version 7.0

$ErrorActionPreference = 'Stop'
$repositoryRoot = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '../../../..'))
$probes = @(
    'QueryParserProbe.cs'
    'AliasSenderProbe.cs'
    'GmailProfileProbe.cs'
)

Push-Location $repositoryRoot
try {
    foreach ($probe in $probes) {
        Write-Host "Running $probe"
        & dotnet run (Join-Path $PSScriptRoot $probe)
        if ($LASTEXITCODE -ne 0) {
            throw "$probe failed with exit code $LASTEXITCODE."
        }
    }
}
finally {
    Pop-Location
}
