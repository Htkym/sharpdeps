[CmdletBinding()]
param(
    [Parameter(Mandatory)][ValidateSet('package')][string]$Session,
    [Parameter(Mandatory)][ValidatePattern('^[0-9a-f]{40}$')][string]$Baseline,
    [Parameter(Mandatory)][ValidatePattern('^[0-9a-f]{40}$')][string]$Candidate,
    [Parameter(Mandatory)][string]$Output
)

$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
$repo = (& git rev-parse --show-toplevel).Trim()
if ((& git rev-parse HEAD) -cne $Candidate -or (& git rev-parse "$Candidate^") -cne $Baseline) {
    throw 'Expected the current exact candidate and its parent.'
}
$sdk = (& dotnet --version).Trim()
if ($sdk -cne '11.0.100') { throw "Expected .NET SDK 11.0.100, got $sdk." }
$outputPath = [IO.Path]::GetFullPath($Output)
$parent = Split-Path -Parent $outputPath
$relative = [IO.Path]::GetRelativePath($repo, $parent)
if (-not [IO.Path]::IsPathRooted($relative) -and $relative -notmatch '^\.\.([/\\]|$)') {
    throw 'Benchmark output must be outside the verification checkout.'
}
$work = Join-Path $parent ('pkg-measure-' + [Guid]::NewGuid().ToString('N').Substring(0, 8))
$null = New-Item -ItemType Directory -Path $work
$commands = [Collections.Generic.List[object]]::new()
function Invoke-Logged([string]$Program, [string[]]$Arguments, [string]$Log) {
    $commands.Add(@{ cwd = (Get-Location).Path; argv = @($Program) + $Arguments; log = Split-Path -Leaf $Log })
    & $Program @Arguments > $Log 2>&1
    if ($LASTEXITCODE -ne 0) { throw "$Program failed: $Log" }
}
$before, $after = foreach ($variant in 'before', 'candidate') {
    $commit = if ($variant -eq 'before') { $Baseline } else { $Candidate }
    $zip = Join-Path $work "$variant.zip"
    Invoke-Logged git @('archive', '--format=zip', "--output=$zip", $commit) (Join-Path $work "$variant-archive.log")
    $tree = Join-Path $work $variant
    [IO.Compression.ZipFile]::ExtractToDirectory($zip, $tree)
    $tree
}
$jobs = foreach ($tree in $before, $after) {
    $log = Join-Path $work ((Split-Path -Leaf $tree) + '-build.log')
    $arguments = @('build', 'analyzer/src/SharpDeps.Cli/SharpDeps.Cli.csproj', '-c', 'Release', '-m:1', '-p:NuGetAudit=false')
    $commands.Add(@{ cwd = $tree; argv = @('dotnet') + $arguments; log = Split-Path -Leaf $log })
    Start-ThreadJob -ArgumentList $tree, $log -ScriptBlock {
        param($tree, $log)
        Set-Location -LiteralPath $tree
        $arguments = $using:arguments
        & dotnet @arguments > $log 2>&1
        $LASTEXITCODE
    }
}
try {
    $fixture = Join-Path $work 'fixture.csproj'
    '<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net11.0</TargetFramework></PropertyGroup><ItemGroup><PackageReference Include="Newtonsoft.Json" Version="[13.0.3]" /></ItemGroup></Project>' |
        Set-Content -LiteralPath $fixture -Encoding utf8NoBOM
    $packages = Join-Path $work 'packages'
    Invoke-Logged dotnet @('restore', $fixture, '--packages', $packages, '--source', 'https://api.nuget.org/v3/index.json', '-p:NuGetAudit=false') (Join-Path $work 'restore.log')
    foreach ($job in $jobs) {
        $status = Receive-Job -Job $job -Wait
        if ($job.State -ne 'Completed' -or $status -ne 0) { throw "Variant build failed. See $work/*-build.log." }
    }
} finally {
    $jobs | Remove-Job -Force
}
$probe = Join-Path $work 'Probe.cs'
Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'Probe.cs') -Destination $probe
$dll = 'analyzer/src/SharpDeps.Cli/bin/Release/net11.0/SharpDeps.Cli.dll'
$raw = Join-Path $work 'samples.json'
Invoke-Logged dotnet @('run', '--file', $probe, '--', (Join-Path $packages 'newtonsoft.json/13.0.3'),
    (Join-Path $before $dll), (Join-Path $after $dll), $raw) (Join-Path $work 'probe.log')
$sample = Get-Content -Raw -LiteralPath $raw | ConvertFrom-Json -AsHashtable
if ($sample.runtime -cne '11.0.0') { throw 'Expected .NET runtime 11.0.0.' }
[ordered]@{
    baseline = $Baseline; candidate = $Candidate; runtime = $sample.runtime; sdk = $sdk
    session = $Session; commands = $commands; evidenceDirectory = $work
    workloads = @{ 'restored-nupkg' = $sample }
} | ConvertTo-Json -Depth 20 | Set-Content -LiteralPath $outputPath -Encoding utf8NoBOM
