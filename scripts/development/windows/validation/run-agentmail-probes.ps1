#requires -Version 7.0

$ErrorActionPreference = 'Stop'
$repositoryRoot = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '../../../..'))
$probes = @(
    'QueryParserProbe.cs'
    'AliasSenderProbe.cs'
    'GmailProfileProbe.cs'
)
$tempRoot = [IO.Path]::GetFullPath([IO.Path]::GetTempPath())
$fixtureRoot = [IO.Path]::GetFullPath((Join-Path $tempRoot "agentmail-archive-probe-$([guid]::NewGuid().ToString('N'))"))
if (-not $fixtureRoot.StartsWith($tempRoot, [StringComparison]::OrdinalIgnoreCase)) {
    throw "Refusing fixture path outside the temporary directory: $fixtureRoot"
}

Push-Location $repositoryRoot
try {
    foreach ($probe in $probes) {
        Write-Host "Running $probe"
        & dotnet run (Join-Path $PSScriptRoot $probe)
        if ($LASTEXITCODE -ne 0) {
            throw "$probe failed with exit code $LASTEXITCODE."
        }
    }

    New-Item -ItemType Directory -Path $fixtureRoot | Out-Null
    & python (Join-Path $PSScriptRoot 'ArchiveProbe/GenerateFixture.py') --output $fixtureRoot
    if ($LASTEXITCODE -ne 0) {
        throw "Archive fixture generation failed with exit code $LASTEXITCODE."
    }
    & dotnet run --project (Join-Path $PSScriptRoot 'ArchiveProbe/ArchiveProbe.csproj') -- $fixtureRoot
    if ($LASTEXITCODE -ne 0) {
        throw "ArchiveProbe failed with exit code $LASTEXITCODE."
    }

    & dotnet run --project (Join-Path $PSScriptRoot 'AutomationProbe/AutomationProbe.csproj')
    if ($LASTEXITCODE -ne 0) {
        throw "AutomationProbe failed with exit code $LASTEXITCODE."
    }
}
finally {
    Pop-Location
    if (Test-Path -LiteralPath $fixtureRoot) {
        Remove-Item -LiteralPath $fixtureRoot -Recurse -Force
    }
}
