[CmdletBinding()]
param(
    [Parameter(Mandatory)][ValidateSet('validation', 'lexical')][string] $Session,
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
$variants = if ($Session -eq 'validation') { @('before','candidate') } else { @('before','candidate','full-rune') }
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
        if ($variant -eq 'full-rune') {
            $file = Join-Path $dest 'analyzer/src/SharpDeps.Query/ExplorationSnapshotCache.cs'
            $source = Get-Content -Raw -LiteralPath $file
            $guard = 'char.IsHighSurrogate(text[index]) && Rune.TryGetRuneAt(text, index, out var rune)'
            if ([regex]::Matches($source, [regex]::Escape($guard)).Count -ne 1) { throw 'Expected one hybrid guard.' }
            [IO.File]::WriteAllText($file, $source.Replace($guard, 'Rune.TryGetRuneAt(text, index, out var rune)'))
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
    if ($key -ceq 'lexical-first-supplementary') {
        $before = Read-Json (Join-Path $scratch "0-before-$key-output.json")
        $after = Read-Json (Join-Path $scratch "0-candidate-$key-output.json")
        $expectedCorrection = @($before.wordHits).Count -eq 0 -and @($after.wordHits).Count -gt 0
        foreach ($row in $after.entries) {
            foreach ($column in 'nameWords','signatureWords','contextWords') {
                $row[$column] = @($row[$column] | ForEach-Object {
                    if ($_ -ceq '𠮷野') { '野' } elseif ($_ -cne '𠮷') { $_ }
                })
            }
        }
        $sameOtherTerms = ($before.entries | ConvertTo-Json -Depth 8 -Compress) -ceq ($after.entries | ConvertTo-Json -Depth 8 -Compress)
        $work.equivalent = $work.equivalent -and $expectedCorrection -and $sameOtherTerms -and
            $work.outputHashes['candidate'] -ceq $work.outputHashes['full-rune']
    }
    elseif ($key -ceq 'search-cached-supplementary') {
        $before = Read-Json (Join-Path $scratch "0-before-$key-output.json")
        $after = Read-Json (Join-Path $scratch "0-candidate-$key-output.json")
        $controlBefore = @($before.exact, $before.ranked) | ConvertTo-Json -Depth 16 -Compress
        $controlAfter = @($after.exact, $after.ranked) | ConvertTo-Json -Depth 16 -Compress
        $work.equivalent = $work.equivalent -and $controlBefore -ceq $controlAfter -and
            $before.correction.text -cnotmatch 'Lookup_𠮷_Adapter' -and $after.correction.succeeded -and
            $after.correction.text -cmatch 'Lookup_𠮷_Adapter' -and
            $work.outputHashes['candidate'] -ceq $work.outputHashes['full-rune']
    }
    else {
        $work.equivalent = $work.equivalent -and @($work.outputHashes.Values | Sort-Object -Unique).Count -eq 1
    }
}
[ordered]@{ baseline = $Baseline; candidate = $Candidate; sdk = $sdk; runtime = '11.0.0'; evidence = $scratch;
    builds = $builds; tieredCompilation = $env:DOTNET_TieredCompilation; workloads = $workloads } |
    ConvertTo-Json -Depth 10 | Set-Content -LiteralPath $Output -Encoding utf8NoBOM
if ($workloads.Values | Where-Object { !$_.equivalent }) { throw "Non-equivalent replay; see $scratch." }
