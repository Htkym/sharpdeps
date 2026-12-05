$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $false
Set-StrictMode -Version Latest

function Invoke-Checked([string] $Program, [string[]] $ArgumentList) {
    & $Program @ArgumentList
    if ($LASTEXITCODE -ne 0) {
        throw "$Program failed with exit code $LASTEXITCODE."
    }
}

function Read-JsonFile([string] $Path) {
    Get-Content -Raw -LiteralPath $Path | ConvertFrom-Json -AsHashtable
}

function Get-Sha256([string] $Path) {
    (Get-FileHash -LiteralPath $Path -Algorithm SHA256).Hash.ToLowerInvariant()
}

function Start-FeatureCheck([string] $Name) {
    if (-not $env:HARNESS_EVIDENCE_DIR -or -not $env:HARNESS_CANDIDATE) {
        throw 'The checker requires HARNESS_EVIDENCE_DIR and HARNESS_CANDIDATE.'
    }
    $head = Invoke-Checked git @('rev-parse', 'HEAD')
    if ($head -cne $env:HARNESS_CANDIDATE -or (Invoke-Checked git @('--no-optional-locks', 'status', '--porcelain'))) {
        throw 'The checkout must be clean and match HARNESS_CANDIDATE.'
    }
    $scratch = Join-Path $env:HARNESS_EVIDENCE_DIR "$Name-$([guid]::NewGuid().ToString('N').Substring(0, 8))"
    $null = New-Item -ItemType Directory -Path $scratch
    $env:DOTNET_CLI_HOME = Join-Path $scratch 'dotnet-home'
    $env:DOTNET_SKIP_FIRST_TIME_EXPERIENCE = '1'
    $env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
    $env:DOTNET_NOLOGO = '1'
    $env:MSBUILDDISABLENODEREUSE = '1'
    $env:npm_config_cache = Join-Path $scratch 'npm-cache'
    $scratch
}

function Complete-FeatureCheck([string] $Name, [hashtable] $Observations) {
    if ((Invoke-Checked git @('rev-parse', 'HEAD')) -cne $env:HARNESS_CANDIDATE -or
        (Invoke-Checked git @('--no-optional-locks', 'status', '--porcelain'))) {
        throw 'The verification checkout changed during the check.'
    }
    $Observations.candidate = $env:HARNESS_CANDIDATE
    $Observations | ConvertTo-Json -Depth 16 |
        Set-Content -LiteralPath (Join-Path $env:HARNESS_EVIDENCE_DIR $Name) -Encoding utf8
}

function Invoke-Rtk([string] $Action, [string[]] $ArgumentList) {
    $wrapper = Join-Path $env:HARNESS_REFERENCE_DIR 'Invoke-RtkDotNet.ps1'
    $localAppDataBefore = $env:LOCALAPPDATA
    try {
        $env:LOCALAPPDATA = $env:DOTNET_CLI_HOME
        & $wrapper -Action $Action -Arguments $ArgumentList
        if ($LASTEXITCODE -ne 0) {
            throw "dotnet $Action failed with exit code $LASTEXITCODE."
        }
    }
    finally {
        $env:LOCALAPPDATA = $localAppDataBefore
    }
}

function Test-DotNetCases(
    [string] $ProjectName,
    [string] $Scratch,
    [string] $Run,
    [string[]] $RequiredCases,
    [string[]] $Properties = @()
) {
    $project = "analyzer/tests/$ProjectName/$ProjectName.csproj"
    $results = Join-Path $Scratch 'results'
    $filter = ($RequiredCases | ForEach-Object { "FullyQualifiedName~$_" }) -join '|'
    $arguments = @($project, '-c', 'Release', '-m:1', '-p:UseArtifactsOutput=true',
        "-p:ArtifactsPath=$Scratch/artifacts", '--filter', $filter,
        '--results-directory', $results, '--logger', "trx;LogFileName=$Run.trx") + $Properties
    Invoke-Rtk test $arguments | Out-Host
    [xml] $trx = Get-Content -Raw -LiteralPath (Join-Path $results "$Run.trx")
    $cases = @($trx.TestRun.Results.UnitTestResult)
    foreach ($required in $RequiredCases) {
        $matched = @($cases | Where-Object { $_.testName -like "*$required*" })
        if ($matched.Count -eq 0 -or @($matched | Where-Object outcome -ne 'Passed').Count -ne 0) {
            throw "Required .NET test did not pass: $required"
        }
    }
    @($cases | ForEach-Object { $_.testName })
}

function Test-VitestCases([string] $Path, [string] $Scratch, [string] $Title, [string[]] $RequiredTitles) {
    $report = Join-Path $Scratch 'vitest.json'
    $npm = if ($IsWindows) { 'npm.cmd' } else { 'npm' }
    Invoke-Checked $npm @('ci', '--no-audit', '--no-fund') | Out-Host
    Invoke-Checked $npm @('exec', '--', 'vitest', 'run', $Path, '-t', $Title, '--reporter=json', "--outputFile=$report") | Out-Host
    $results = Read-JsonFile $report
    $cases = @($results.testResults | ForEach-Object { $_.assertionResults })
    foreach ($required in $RequiredTitles) {
        $matched = @($cases | Where-Object { $_.fullName -like "*$required*" })
        if ($matched.Count -ne 1 -or $matched[0].status -ne 'passed') {
            throw "Required extension test did not pass: $required"
        }
    }
    @($cases | Where-Object status -eq 'passed' | ForEach-Object fullName)
}

function Build-FeatureHost([string] $Project, [string] $Dll, [string] $Scratch) {
    $artifacts = Join-Path $Scratch 'artifacts'
    Invoke-Rtk build @("analyzer/src/$Project/$Project.csproj", '-c', 'Release', '-m:1',
        '-p:UseArtifactsOutput=true', "-p:ArtifactsPath=$artifacts") | Out-Host
    $outputs = @(Get-ChildItem -LiteralPath (Join-Path $artifacts 'bin') -Recurse -Filter $Dll -File |
        Where-Object { $_.FullName -match "[/\\]$([regex]::Escape($Project))[/\\]" })
    if ($outputs.Count -ne 1) {
        throw "Expected one build output for $Dll, found $($outputs.Count)."
    }
    $outputs[0].FullName
}

function Set-Sdk([string] $Directory, [string] $Version) {
    @{ sdk = @{ version = $Version; rollForward = 'disable' } } | ConvertTo-Json -Depth 3 |
        Set-Content -LiteralPath (Join-Path $Directory 'global.json') -Encoding utf8
}

function Restore-Fixture([string] $Directory, [string] $Target, [string] $Version) {
    Push-Location -LiteralPath $Directory
    try {
        if ((Invoke-Checked dotnet @('--version')) -ne $Version) { throw "Expected SDK $Version." }
        Invoke-Checked dotnet @('restore', $Target, '--ignore-failed-sources', '-p:NuGetAudit=false') | Out-Host
    }
    finally {
        Pop-Location
    }
}

function Copy-Runtime11Host([string] $Scratch) {
    $dotnet = Get-Command dotnet -CommandType Application | Select-Object -First 1
    $dotnetFile = Get-Item -LiteralPath $dotnet.Source
    if ($dotnetFile.LinkType -eq 'SymbolicLink') { $dotnetFile = $dotnetFile.ResolveLinkTarget($true) }
    $source = Split-Path $dotnetFile.FullName
    $target = Join-Path $Scratch 'runtime-only'
    $null = New-Item -ItemType Directory -Path (Join-Path $target 'host/fxr'), (Join-Path $target 'shared/Microsoft.NETCore.App')
    $name = if ($IsWindows) { 'dotnet.exe' } else { 'dotnet' }
    Copy-Item -LiteralPath (Join-Path $source $name) -Destination $target
    Copy-Item -LiteralPath (Join-Path $source 'host/fxr/11.0.0') -Destination (Join-Path $target 'host/fxr') -Recurse
    Copy-Item -LiteralPath (Join-Path $source 'shared/Microsoft.NETCore.App/11.0.0') -Destination (Join-Path $target 'shared/Microsoft.NETCore.App') -Recurse
    $hostPath = Join-Path $target $name
    if ((Invoke-Checked $hostPath @('--list-sdks')) -or
        ((Invoke-Checked $hostPath @('--list-runtimes')) -notmatch '^Microsoft\.NETCore\.App 11\.0\.0 ')) {
        throw 'The separate Quick host must see only .NET Runtime 11.0.0 and no SDK.'
    }
    $hostPath
}

