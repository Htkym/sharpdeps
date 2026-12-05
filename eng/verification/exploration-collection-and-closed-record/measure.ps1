[CmdletBinding()]
param(
    [Parameter(Mandatory)][ValidateSet('replay')][string] $Session,
    [Parameter(Mandatory)][ValidatePattern('^[0-9a-f]{40}$')][string] $Baseline,
    [Parameter(Mandatory)][ValidatePattern('^[0-9a-f]{40}$')][string] $Candidate,
    [Parameter(Mandatory)][string] $Output
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
$Output = [IO.Path]::GetFullPath($Output)
$checkout = [IO.Path]::TrimEndingDirectorySeparator((Get-Location).Path)
$comparison = if ($IsWindows) { [StringComparison]::OrdinalIgnoreCase } else { [StringComparison]::Ordinal }
if ($Output.Equals($checkout, $comparison) -or $Output.StartsWith($checkout + [IO.Path]::DirectorySeparatorChar, $comparison)) {
    throw 'Benchmark output must be outside the checkout.'
}
$scratch = Join-Path (Split-Path -Parent $Output) "replay-$([guid]::NewGuid().ToString('N').Substring(0, 8))"
$null = New-Item -ItemType Directory -Path $scratch
$commands = Join-Path $scratch 'commands.jsonl'
$driverPath = 'eng/verification/exploration-collection-and-closed-record'
$testPath = 'analyzer/tests/SharpDeps.Query.Tests'
$rtk = if ($env:HARNESS_REFERENCE_DIR) { Join-Path $env:HARNESS_REFERENCE_DIR 'Invoke-RtkDotNet.ps1' }
    else { Join-Path $HOME '.agents/skills/rtk-dotnet-verify/scripts/Invoke-RtkDotNet.ps1' }

function Record-Command([string] $Program, [string[]] $Arguments) {
    @{ program = $Program; arguments = $Arguments; cwd = (Get-Location).Path } |
        ConvertTo-Json -Depth 4 -Compress | Add-Content -LiteralPath $commands -Encoding utf8
}

function Run([string] $Program, [string[]] $Arguments) {
    Record-Command $Program $Arguments
    & $Program @Arguments
    if ($LASTEXITCODE -ne 0) { throw "$Program failed ($LASTEXITCODE)." }
}

if ((Run git @('rev-parse', "$Candidate^")) -cne $Baseline) { throw 'Expected the direct candidate parent.' }
if ((Run git @('rev-parse', 'HEAD')) -cne $Candidate -or (Run git @('status', '--porcelain'))) {
    throw 'Benchmark requires the clean candidate checkout.'
}
$sdk = Run dotnet @('--version')
if ($sdk -cne '11.0.100') { throw "Unexpected SDK: $sdk" }
$variants = [ordered]@{ before = $Baseline; candidate = $Candidate }
$dirs = @{}
foreach ($variant in $variants.Keys) {
    $dir = Join-Path $scratch $variant
    $archive = "$dir.zip"
    Run git @('archive', '--format=zip', "--output=$archive", $variants[$variant]) | Out-Host
    [IO.Compression.ZipFile]::ExtractToDirectory($archive, $dir)
    $null = New-Item -ItemType Directory -Path (Join-Path $dir $driverPath) -Force
    foreach ($path in "$driverPath/Replay.csproj", "$driverPath/Program.cs",
        "$testPath/ExplorationTests.cs", "$testPath/ExplorationCollectionAcceptanceTests.cs") {
        Copy-Item -LiteralPath $path -Destination (Join-Path $dir $path) -Force
    }
    Push-Location -LiteralPath $dir
    try {
        $argsForBuild = @("$driverPath/Replay.csproj", '-c', 'Release', '-m:1', '--artifacts-path', (Join-Path $dir 'build'))
        Record-Command $rtk (@('-Action', 'build') + $argsForBuild)
        & $rtk -Action build -Arguments $argsForBuild | Tee-Object -FilePath (Join-Path $scratch "$variant-build.log") | Out-Host
        if ($LASTEXITCODE -ne 0) { throw "Build failed for $variant ($LASTEXITCODE)." }
    }
    finally { Pop-Location }
    $dirs[$variant] = $dir
}

$env:DOTNET_TieredCompilation = '0'
$samples = [System.Collections.Generic.List[object]]::new()
$inputHashes = [System.Collections.Generic.HashSet[string]]::new()
$outputHashes = [System.Collections.Generic.HashSet[string]]::new()
for ($round = 0; $round -lt 5; $round++) {
    for ($offset = 0; $offset -lt 2; $offset++) {
        $variant = @('before', 'candidate')[($round + $offset) % 2]
        $prefix = Join-Path $scratch "$round-$variant"
        $dir = $dirs[$variant]
        $dll = Join-Path $dir 'build/bin/Replay/release/Replay.dll'
        $inputPath = "$prefix-input.json"
        $replyPath = "$prefix-replies.json"
        $raw = Run dotnet @('--fx-version', '11.0.0', $dll, $inputPath, $replyPath)
        $raw | Set-Content -LiteralPath "$prefix-sample.json" -Encoding utf8NoBOM
        $sample = $raw | ConvertFrom-Json
        if ($sample.runtime -cne '.NET 11.0.0') { throw "Unexpected runtime: $($sample.runtime)" }
        $null = $inputHashes.Add((Get-FileHash -LiteralPath $inputPath -Algorithm SHA256).Hash.ToLowerInvariant())
        $null = $outputHashes.Add((Get-FileHash -LiteralPath $replyPath -Algorithm SHA256).Hash.ToLowerInvariant())
        $samples.Add(@{ variant = $variant; allocatedBytes = $sample.allocatedBytes })
    }
}
$report = [ordered]@{
    baseline = $Baseline
    candidate = $Candidate
    runtime = '11.0.0'
    sdk = $sdk
    evidence = $scratch
    tieredCompilation = $env:DOTNET_TieredCompilation
    workloads = @{
        'exploration-replay' = @{
            inputSha256 = @($inputHashes)[0]
            equivalent = ($inputHashes.Count -eq 1 -and $outputHashes.Count -eq 1)
            samples = $samples.ToArray()
        }
    }
}
$report | ConvertTo-Json -Depth 8 | Set-Content -LiteralPath $Output -Encoding utf8NoBOM
if (!$report.workloads['exploration-replay'].equivalent) { throw "Replay results or inputs differ; see $scratch." }
