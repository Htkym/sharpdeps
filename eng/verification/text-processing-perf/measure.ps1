[CmdletBinding()]
param(
    [Parameter(Mandatory)][ValidateSet('validation')][string] $Session,
    [Parameter(Mandatory)][ValidatePattern('^[0-9a-f]{40}$')][string] $Baseline,
    [Parameter(Mandatory)][ValidatePattern('^[0-9a-f]{40}$')][string] $Candidate,
    [Parameter(Mandatory)][string] $Output
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
$Output = [IO.Path]::GetFullPath($Output)
$checkout = [IO.Path]::TrimEndingDirectorySeparator((Get-Location).Path)
$relative = [IO.Path]::GetRelativePath($checkout, $Output)
if (![IO.Path]::IsPathRooted($relative) -and !$relative.StartsWith('..' + [IO.Path]::DirectorySeparatorChar)) {
    throw 'Benchmark output must be outside the checkout.'
}
$directory = Split-Path -Parent $Output
$scratch = Join-Path $directory "text-$Session-$([guid]::NewGuid().ToString('N').Substring(0, 8))"
$builds = Join-Path $directory "text-builds-$($Candidate.Substring(0,12))"
$null = New-Item -ItemType Directory -Path $scratch, $builds -Force
$commands = Join-Path $scratch 'commands.jsonl'
$driver = 'eng/verification/text-processing-perf'
$rtk = if ($env:HARNESS_REFERENCE_DIR) { Join-Path $env:HARNESS_REFERENCE_DIR 'Invoke-RtkDotNet.ps1' }
    else { Join-Path $HOME '.agents/skills/rtk-dotnet-verify/scripts/Invoke-RtkDotNet.ps1' }

function Record([string] $Program, [string[]] $Arguments) {
    @{ program = $Program; arguments = $Arguments; cwd = (Get-Location).Path } |
        ConvertTo-Json -Depth 4 -Compress | Add-Content -LiteralPath $commands -Encoding utf8
}

function Run([string] $Program, [string[]] $Arguments) {
    Record $Program $Arguments
    & $Program @Arguments
    if ($LASTEXITCODE -ne 0) { throw "$Program failed with exit code $LASTEXITCODE." }
}

function Hash([string] $Path) { (Get-FileHash -LiteralPath $Path -Algorithm SHA256).Hash.ToLowerInvariant() }

function Read-Json([string] $Path) { Get-Content -Raw -LiteralPath $Path | ConvertFrom-Json -AsHashtable }

if ((Run git @('rev-parse', 'HEAD')) -cne $Candidate -or (Run git @('status', '--porcelain')) -or
    (Run git @('rev-parse', "$Candidate^")) -cne $Baseline) { throw 'Expected the clean candidate and its exact parent.' }
$sdk = Run dotnet @('--version')
if ($sdk -cne '11.0.100') { throw "Unexpected SDK: $sdk" }
$variants = @('before','candidate')
$executables = @{}
foreach ($variant in $variants) {
    $revision = if ($variant -eq 'before') { $Baseline } else { $Candidate }
    $dest = Join-Path $builds $variant
    $dll = Join-Path $dest 'build/bin/TextReplay/release/SharpDeps.Query.Tests.dll'
    $stamp = Join-Path $dest 'build-provenance'
    if (!(Test-Path -LiteralPath $stamp) -or (Get-Content -Raw -LiteralPath $stamp).Trim() -cne "$variant $revision" -or
        !(Test-Path -LiteralPath $dll)) {
        if (Test-Path -LiteralPath $dest) { throw "Incomplete benchmark build at $dest; use a fresh output directory." }
        Run git @('archive', '--format=zip', "--output=$dest.zip", $revision) | Out-Host
        [IO.Compression.ZipFile]::ExtractToDirectory("$dest.zip", $dest)
        $null = New-Item -ItemType Directory -Path "$dest/$driver" -Force
        foreach ($file in 'Program.cs','TextReplay.csproj') {
            Copy-Item -LiteralPath "$driver/$file" -Destination "$dest/$driver/$file" -Force
        }

        Push-Location -LiteralPath $dest
        try {
            $buildArgs = @("$driver/TextReplay.csproj", '-c', 'Release', '-m:1', '--artifacts-path', (Join-Path $dest 'build'))
            Record $rtk (@('-Action','build') + $buildArgs)
            & $rtk -Action build -Arguments $buildArgs | Tee-Object -FilePath "$dest-build.log" | Out-Host
            if ($LASTEXITCODE -ne 0) { throw "Build failed for $variant ($LASTEXITCODE)." }
        }
        finally { Pop-Location }
        if (!(Test-Path -LiteralPath $dll)) { throw "Missing build output: $dll" }
        Set-Content -LiteralPath $stamp -Value "$variant $revision"
    }
    $executables[$variant] = $dll
}

$env:DOTNET_TieredCompilation = '0'
$workloads = [ordered]@{}
for ($round = 0; $round -lt 5; $round++) {
    for ($offset = 0; $offset -lt $variants.Count; $offset++) {
        $variant = $variants[($round + $offset) % $variants.Count]
        $prefix = Join-Path $scratch "$round-$variant"
        $raw = Run dotnet @('--fx-version','11.0.0',$executables[$variant],$Session,$prefix)
        $raw | Set-Content -LiteralPath "$prefix-sample.json" -Encoding utf8NoBOM
        $result = $raw | ConvertFrom-Json -AsHashtable
        if ($result.runtime -cne '.NET 11.0.0') { throw "Unexpected runtime: $($result.runtime)" }
        foreach ($key in $result.measurements.Keys) {
            $inputHash = Hash "$prefix-$key-input.json"
            $outputHash = Hash "$prefix-$key-output.json"
            if (!$workloads.Contains($key)) {
                $workloads[$key] = @{ inputSha256 = $inputHash; equivalent = $true; outputHashes = @{};
                    samples = [System.Collections.Generic.List[object]]::new() }
            }
            $work = $workloads[$key]
            if ($work.inputSha256 -cne $inputHash -or ($work.outputHashes.ContainsKey($variant) -and
                $work.outputHashes[$variant] -cne $outputHash)) { $work.equivalent = $false }
            $work.outputHashes[$variant] = $outputHash
            $sample = $result.measurements[$key]
            $work.samples.Add(@{ variant = $variant; allocatedBytes = $sample.allocatedBytes; milliseconds = $sample.milliseconds })
        }
    }
}

foreach ($key in $workloads.Keys) {
    $work = $workloads[$key]
    $work.medians = [ordered]@{}
    foreach ($variant in $variants) {
        $samples = @($work.samples | Where-Object variant -CEQ $variant)
        $middle = [int][Math]::Floor($samples.Count / 2)
        $work.medians[$variant] = @{
            milliseconds = ($samples.milliseconds | Sort-Object)[$middle]
            allocatedBytes = ($samples.allocatedBytes | Sort-Object)[$middle]
        }
    }
    $work.equivalent = $work.equivalent -and @($work.outputHashes.Values | Sort-Object -Unique).Count -eq 1
}
[ordered]@{ baseline = $Baseline; candidate = $Candidate; sdk = $sdk; runtime = '11.0.0'; evidence = $scratch;
    builds = $builds; tieredCompilation = $env:DOTNET_TieredCompilation; workloads = $workloads } |
    ConvertTo-Json -Depth 10 | Set-Content -LiteralPath $Output -Encoding utf8NoBOM
if ($workloads.Values | Where-Object { !$_.equivalent }) { throw "Non-equivalent replay; see $scratch." }
