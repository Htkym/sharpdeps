param(
    [Parameter(Mandatory)][ValidateSet('writers')][string] $Session,
    [Parameter(Mandatory)][string] $Baseline,
    [Parameter(Mandatory)][string] $Candidate,
    [Parameter(Mandatory)][string] $Output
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
$projectName = 'Writers.csproj'
$hosts = @{}
foreach ($variant in 'before', 'candidate') {
    $revision = if ($variant -eq 'before') { $Baseline } else { $Candidate }
    $variantDir = Join-Path $root $variant
    $source = Join-Path $variantDir 'src'
    $null = New-Item -ItemType Directory -Path $source
    $archive = Join-Path $variantDir 'source.zip'
    & git -C $repo archive --format=zip "--output=$archive" $revision
    if ($LASTEXITCODE -ne 0) { throw "git archive failed for $revision." }
    [IO.Compression.ZipFile]::ExtractToDirectory($archive, $source)
    Remove-Item -LiteralPath $archive
    $driver = Join-Path $variantDir 'driver'
    $null = New-Item -ItemType Directory -Path $driver
    Copy-Item -LiteralPath (Join-Path $PSScriptRoot $projectName), (Join-Path $PSScriptRoot 'Program.cs') -Destination $driver
    Copy-Item -LiteralPath (Join-Path $source 'global.json') -Destination $variantDir
    Push-Location $variantDir
    try {
        & $wrapper -Action build -Arguments @((Join-Path $driver $projectName), '-c', 'Release', '-m:1',
            '-o', (Join-Path $variantDir 'bin'), "-p:SharpDepsRoot=$source") | Tee-Object -FilePath (Join-Path $variantDir 'build.log') | Out-Host
        if ($LASTEXITCODE -ne 0) { throw "Benchmark driver failed to build for $revision." }
    } finally { Pop-Location }
    $hosts[$variant] = Join-Path $variantDir 'bin/Writers.dll'
}

$workloads = [ordered]@{}
foreach ($name in 'quick-declarations', 'quick-evidence', 'semantic-declarations', 'semantic-evidence') {
    $inputHash = $null
    $samples = @(foreach ($round in 0..4) {
        $order = if ($round % 2 -eq 0) { @('before', 'candidate') } else { @('candidate', 'before') }
        foreach ($variant in $order) {
            $prefix = Join-Path $root "$name-$round-$variant"
            $arguments = @($hosts[$variant], $variant, $name, "$prefix.ndjson")
            if ($IsWindows) {
                $spec = "$prefix.json"
                @{ command = $dotnet; arguments = $arguments; cwd = $repo; output = $prefix } |
                    ConvertTo-Json | Set-Content -LiteralPath $spec -Encoding utf8
                & $pwsh -NoProfile -File (Join-Path $repo 'scripts/measure-analyzer.ps1') -Specification $spec
                if ($LASTEXITCODE -ne 0) { throw "Writer measurement failed; see $prefix.stderr.log." }
                $measurement = Get-Content -Raw -LiteralPath "$prefix.stdout.log" | ConvertFrom-Json
            } else {
                & $dotnet @arguments > "$prefix.stdout.log" 2> "$prefix.stderr.log"
                if ($LASTEXITCODE -ne 0) { throw "Writer measurement failed; see $prefix.stderr.log." }
                $measurement = Get-Content -Raw -LiteralPath "$prefix.stdout.log" | ConvertFrom-Json
            }
            if (!$inputHash) { $inputHash = $measurement.inputSha256 }
            if ($measurement.runtime -cne '11.0.0' -or $inputHash -cne $measurement.inputSha256 -or $measurement.records -ne 16384) {
                throw "Writer inputs or runtime differed for $name."
            }
            [ordered]@{ variant = $variant; milliseconds = $measurement.milliseconds;
                allocatedBytes = $measurement.allocatedBytes; peakBytes = $measurement.peakBytes;
                outputSha256 = $measurement.outputSha256 }
        }
    })
    $workloads[$name] = @{ inputSha256 = $inputHash; equivalent = $true; samples = $samples }
}
@{ baseline = $Baseline; candidate = $Candidate; sdk = $sdk; runtime = '11.0.0'; workloads = $workloads } |
    ConvertTo-Json -Depth 8 | Set-Content -LiteralPath $Output -Encoding utf8
