param(
    [Parameter(Mandatory)][ValidateSet('writers')][string] $Session,
    [Parameter(Mandatory)][string] $Baseline,
    [Parameter(Mandatory)][string] $Candidate,
    [Parameter(Mandatory)][string] $Output,
    [switch] $MeasureGroupDrain
)

$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $false
$repo = (Resolve-Path (Join-Path $PSScriptRoot '../../..')).Path
$dotnet = (Get-Command dotnet -CommandType Application | Select-Object -First 1).Source
$sdk = & $dotnet --version
if ($LASTEXITCODE -ne 0 -or $sdk -cne '11.0.100') { throw 'Expected .NET SDK 11.0.100.' }
$pwsh = (Get-Process -Id $PID).Path
$wrapper = if ($env:HARNESS_REFERENCE_DIR) { Join-Path $env:HARNESS_REFERENCE_DIR 'Invoke-RtkDotNet.ps1' }
    else { Join-Path $HOME '.agents/skills/rtk-dotnet-verify/scripts/Invoke-RtkDotNet.ps1' }
$root = Join-Path (Split-Path -Parent $Output) ('writers-' + [guid]::NewGuid().ToString('N').Substring(0, 6))
$null = New-Item -ItemType Directory -Path $root

function Build-Driver([string] $Variant, [string] $Revision) {
    $variantDir = Join-Path $root $Variant
    $source = Join-Path $variantDir 'src'
    $null = New-Item -ItemType Directory -Path $source
    $archive = Join-Path $variantDir 'source.zip'
    & git -C $repo archive --format=zip "--output=$archive" $Revision
    if ($LASTEXITCODE -ne 0) { throw "git archive failed for $Revision." }
    [IO.Compression.ZipFile]::ExtractToDirectory($archive, $source)
    Remove-Item -LiteralPath $archive
    if ($Variant -eq 'no-drain') {
        $path = Join-Path $source 'analyzer/src/SharpDeps.Analysis.Contracts/ReportJsonl.cs'
        $body = [IO.File]::ReadAllText($path)
        $drain = '(?m)^ +await destination\.FlushAsync\(cancellationToken\)\.ConfigureAwait\(false\);\r?\n'
        if ([regex]::Matches($body, $drain).Count -ne 1) { throw 'Cannot isolate the group drain.' }
        [IO.File]::WriteAllText($path, ([regex]::Replace($body, $drain, '')))
        & git diff --no-index -- (Join-Path $repo 'analyzer/src/SharpDeps.Analysis.Contracts/ReportJsonl.cs') $path > (Join-Path $variantDir 'ablation.diff')
        if ($LASTEXITCODE -ne 1) { throw 'Could not record the ablation diff.' }
    }
    $driver = Join-Path $variantDir 'driver'
    $null = New-Item -ItemType Directory -Path $driver
    Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'Writers.csproj'), (Join-Path $PSScriptRoot 'Program.cs') -Destination $driver
    Copy-Item -LiteralPath (Join-Path $source 'global.json') -Destination $variantDir
    Push-Location $variantDir
    try {
        & $wrapper -Action build -Arguments @((Join-Path $driver 'Writers.csproj'), '-c', 'Release', '-m:1',
            '-o', (Join-Path $variantDir 'bin'), "-p:SharpDepsRoot=$source") | Tee-Object -FilePath (Join-Path $variantDir 'build.log') | Out-Host
        if ($LASTEXITCODE -ne 0) { throw "Benchmark driver failed to build for $Revision." }
    } finally { Pop-Location }
    Join-Path $variantDir 'bin/Writers.dll'
}

function Measure-Pair([string] $Comparison, [int] $Round, [string] $Name, [hashtable] $Hosts, $Proof) {
    $order = if ($Round % 2 -eq 0) { @('before', 'candidate') } else { @('candidate', 'before') }
    foreach ($variant in $order) {
        $prefix = Join-Path $root "$Name-$Comparison-$Round-$variant"
        $arguments = @($Hosts[$variant], $Name, "$prefix-report")
        if ($IsWindows) {
            $spec = "$prefix.json"
            @{ command = $dotnet; arguments = $arguments; cwd = $repo; output = $prefix } |
                ConvertTo-Json | Set-Content -LiteralPath $spec -Encoding utf8
            & $pwsh -NoProfile -File (Join-Path $repo 'scripts/measure-analyzer.ps1') -Specification $spec
        } else {
            & $dotnet @arguments > "$prefix.stdout.log" 2> "$prefix.stderr.log"
        }
        if ($LASTEXITCODE -ne 0) { throw "Writer measurement failed; see $prefix.stderr.log." }
        $sample = Get-Content -Raw -LiteralPath "$prefix.stdout.log" | ConvertFrom-Json
        if (!$Proof.inputSha256) {
            $Proof.inputSha256 = $sample.inputSha256
            $Proof.decodedOutputSha256 = $sample.decodedOutputSha256
        }
        if ($sample.runtime -cne '11.0.0' -or $sample.records -ne 16384 -or
            $sample.inputSha256 -cne $Proof.inputSha256 -or $sample.decodedOutputSha256 -cne $Proof.decodedOutputSha256) {
            throw "Writer inputs, decoded outputs, or runtime differed for $Name ($prefix)."
        }
        [ordered]@{ variant = $variant; milliseconds = $sample.milliseconds;
            allocatedBytes = $sample.allocatedBytes; peakBytes = $sample.peakBytes;
            outputSha256 = $sample.outputSha256 }
    }
}

function Get-PairedDeltas([object[]] $Samples) {
    for ($i = 0; $i -lt $Samples.Count; $i += 2) {
        $pair = $Samples[$i], $Samples[$i + 1]
        ($pair | Where-Object variant -EQ 'candidate').milliseconds - ($pair | Where-Object variant -EQ 'before').milliseconds
    }
}

$fixed = Build-Driver 'candidate' $Candidate
$production = @{ before = Build-Driver 'before' $Baseline; candidate = $fixed }
$control = @{ before = $fixed; candidate = $fixed }
$ablated = $null
$workloads = [ordered]@{}
foreach ($name in 'quick-declarations', 'quick-evidence', 'semantic-declarations', 'semantic-evidence') {
    $proof = [ordered]@{ inputSha256 = $null; decodedOutputSha256 = $null }
    $samples = [Collections.Generic.List[object]]::new()
    $aa = [Collections.Generic.List[object]]::new()
    foreach ($round in 0..4) {
        if ($round % 2 -eq 0) {
            $samples.AddRange(@(Measure-Pair 'ab' $round $name $production $proof))
            $aa.AddRange(@(Measure-Pair 'aa' $round $name $control $proof))
        } else {
            $aa.AddRange(@(Measure-Pair 'aa' $round $name $control $proof))
            $samples.AddRange(@(Measure-Pair 'ab' $round $name $production $proof))
        }
    }
    $pairedDelta = @(Get-PairedDeltas $samples | Sort-Object)[2]
    $band = @(Get-PairedDeltas $aa | ForEach-Object { [Math]::Abs($_) } | Sort-Object)[-1]
    $result = [ordered]@{ inputSha256 = $proof.inputSha256; decodedOutputSha256 = $proof.decodedOutputSha256;
        equivalent = $true; samples = $samples; controlSamples = $aa; pairedDeltaMilliseconds = $pairedDelta;
        noiseBandMilliseconds = $band }
    if ($MeasureGroupDrain -and $name.EndsWith('-declarations') -and $pairedDelta -gt $band) {
        if (!$ablated) { $ablated = Build-Driver 'no-drain' $Candidate }
        $drain = @{ before = $fixed; candidate = $ablated }
        $result.drainSamples = @(foreach ($round in 0..4) { Measure-Pair 'drain' $round $name $drain $proof })
        $result.drainPairedDeltaMilliseconds = @(Get-PairedDeltas $result.drainSamples | Sort-Object)[2]
    }
    $workloads[$name] = $result
}
@{ baseline = $Baseline; candidate = $Candidate; sdk = $sdk; runtime = '11.0.0'; workloads = $workloads } |
    ConvertTo-Json -Depth 8 | Set-Content -LiteralPath $Output -Encoding utf8
