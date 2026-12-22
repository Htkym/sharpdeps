#requires -Version 7.0
[CmdletBinding()]
param([Parameter(Mandatory)][ValidateSet('Stage', 'Plan', 'Package', 'Ordinary', 'OrdinaryCli', 'Web', 'Full', 'Verify')][string]$Phase)

$ErrorActionPreference = 'Stop'
$source = Join-Path $PSScriptRoot 'checkers'
$manifestBytes = [IO.File]::ReadAllBytes((Join-Path $source 'manifest.json'))
function Get-BytesDigest([byte[]]$Bytes) {
    [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($Bytes)).ToLowerInvariant()
}
if ((Get-BytesDigest $manifestBytes) -cne '1b12ccb22984a9b0d077b0933e9a2cb3e312bfed92688a2869d2466cbc79fd1d') {
    throw 'Checker manifest differs from the pinned input.'
}
$manifest = [Text.Encoding]::UTF8.GetString($manifestBytes) | ConvertFrom-Json -AsHashtable
$inputs = [ordered]@{
    'Check-Integrated060.ps1' = 'Check-Integrated060.ps1'
    'Check-Release060.ps1' = 'check-release060.ps1'
    'check-mcpv24.ps1' = 'check-mcpv24.ps1'
    'Check-Syntamark060.ps1' = 'Check-Syntamark.ps1'
    'Feature-CheckCommon.ps1' = 'Feature-CheckCommon.ps1'
    'Invoke-RtkDotNet.ps1' = 'Invoke-RtkDotNet.ps1'
}
$checkerBytes = @{}
foreach ($name in $inputs.Keys) {
    $entry = $manifest.staging[$name]
    $sourceName = if ($entry) { $entry.source } else { $name }
    $bytes = [IO.File]::ReadAllBytes((Join-Path $source $name))
    if ((Get-BytesDigest $bytes) -cne $manifest.scripts[$sourceName]) {
        throw "Checker bytes do not match the pinned manifest: $name"
    }
    $checkerBytes[$name] = $bytes
}
$checker = [Text.Encoding]::UTF8.GetString($checkerBytes['Check-Integrated060.ps1'])

function Select-CheckerSection([string]$First, [string]$Until) {
    $start = $checker.IndexOf($First, [StringComparison]::Ordinal)
    if ($start -lt 0 -or $start -ne $checker.LastIndexOf($First, [StringComparison]::Ordinal)) {
        throw "Ambiguous pinned checker section start: $First"
    }
    if (-not $Until) { return $checker.Substring($start) }
    $end = $checker.IndexOf($Until, [StringComparison]::Ordinal)
    if ($end -le $start -or $end -ne $checker.LastIndexOf($Until, [StringComparison]::Ordinal)) {
        throw "Ambiguous pinned checker section end: $Until"
    }
    $checker.Substring($start, $end - $start)
}

$entryPoint = '$candidate = (Invoke-Checked git'
$firstPackage = 'Invoke-Checked $npm @(''ci'')'
$firstOrdinary = 'foreach ($fixture in @('
$firstWeb = 'Invoke-Checked $npm @(''test'')'
$firstScenarios = '$fixtureReceipt ='
$sections = [ordered]@{
    Common = (Select-CheckerSection '$ErrorActionPreference = ' $entryPoint) +
        (Select-CheckerSection $entryPoint 'if ($Mode -eq ''Reconcile'')') +
        (Select-CheckerSection '$platform = if ($IsWindows)' '$runner = Invoke-Checked dotnet')
    Toolchain = Select-CheckerSection '$runner = Invoke-Checked dotnet' $firstPackage
    Package = Select-CheckerSection $firstPackage $firstOrdinary
    FixturePreparation = Select-CheckerSection $firstOrdinary '$trxDirectory ='
    Web = Select-CheckerSection $firstWeb $firstScenarios
    Scenarios = Select-CheckerSection $firstScenarios '$fixture = Read-Json $fixtureReceipt'
    FixtureValidation = Select-CheckerSection '$fixture = Read-Json $fixtureReceipt' 'if ((Get-Digest (Join-Path $artifacts'
    Summary = Select-CheckerSection '$result = [ordered]@{' ''
}
$program = @{}
foreach ($key in $sections.Keys) { $program[$key] = [scriptblock]::Create($sections[$key]) }

[xml]$solution = Get-Content -LiteralPath 'analyzer/SharpDeps.Analyzer.slnx' -Raw
$projects = [ordered]@{ Ordinary = @(); OrdinaryCli = @() }
foreach ($project in $solution.SelectNodes('/Solution/Folder[@Name="/tests/"]/Project')) {
    $path = $project.Path
    if ($path -cin @('tests/SharpDeps.Index.Tests/WriterLockProbe/WriterLockProbe.csproj',
            'tests/SharpDeps.Lifecycle.WriterProbe/SharpDeps.Lifecycle.WriterProbe.csproj')) { continue }
    if ($path -cnotmatch '^tests/(SharpDeps\.[A-Za-z.]+\.Tests)/\1\.csproj$') { throw "Unassigned test project: $path" }
    $key = if ($Matches[1] -ceq 'SharpDeps.Cli.Tests') { 'OrdinaryCli' } else { 'Ordinary' }
    $projects[$key] += "analyzer/$path"
}
if ($projects.OrdinaryCli.Count -ne 1 -or $projects.Ordinary.Count -eq 0) { throw 'Missing ordinary test project.' }

if ($Phase -eq 'Plan') {
    . ([scriptblock]::Create((Select-CheckerSection 'function Get-ScenarioIds(' 'function Assert-Counts(')))
    if (($sections.Package + $sections.FixturePreparation + $sections.Web) -match 'verify-060-matrix\.ps1' -or
        [regex]::Matches($sections.Scenarios, 'verify-060-matrix\.ps1').Count -ne 1 -or
        -not $sections.Common.Contains('$scope = if ($IsMacOS) { ''Smoke'' } else { ''Full'' }')) {
        throw 'The hosted shard plan must run the full driver exactly once.'
    }
    [ordered]@{
        scenarios = [ordered]@{ Package = @(); Ordinary = @(); OrdinaryCli = @(); Web = @(); Full = @(Get-ScenarioIds 'Linux'); Verify = @() }
        ordinaryProjects = $projects
        npmTestsPhase = 'Web'
    } | ConvertTo-Json -Depth 4
    return
}

foreach ($directory in @($env:HARNESS_EVIDENCE_DIR, $env:HARNESS_REFERENCE_DIR)) {
    if (-not $directory -or -not [IO.Path]::IsPathFullyQualified($directory)) { throw 'Harness paths must be absolute.' }
    [void](New-Item -ItemType Directory -Path $directory -Force)
}
foreach ($name in $inputs.Keys) {
    [IO.File]::WriteAllBytes((Join-Path $env:HARNESS_REFERENCE_DIR $inputs[$name]), $checkerBytes[$name])
}
if ($Phase -eq 'Stage') { return }

$jobs = @{
    Package = 'sd060-matrix-linux-package'; Ordinary = 'sd060-matrix-linux-ordinary'
    OrdinaryCli = 'sd060-matrix-linux-ordinary-cli'; Web = 'sd060-matrix-linux-web'
    Full = 'sd060-matrix-linux-full'; Verify = 'sd060-matrix-linux'
}
if (-not $IsLinux -or $env:GITHUB_ACTIONS -cne 'true' -or $env:GITHUB_JOB -cne $jobs[$Phase]) {
    throw 'A hosted matrix shard must run in its assigned Linux job.'
}
. $program.Common
if ($Phase -ne 'Verify') { . $program.Toolchain }

function Read-Shard([string]$Path, [string]$ExpectedDigest, [string]$Kind) {
    if ($ExpectedDigest -cnotmatch '^[a-f0-9]{64}$' -or (Get-Digest $Path) -cne $ExpectedDigest) {
        throw "$Kind shard receipt does not match the successful job output. Rerun all jobs after a failed attempt."
    }
    $shard = Read-Json $Path
    if ($shard.schema -cne 'sharpdeps-hosted-shard/1' -or $shard.candidate -cne $candidate -or
        $shard.ci.repository -cne $ci.repository -or $shard.ci.runId -cne $ci.runId -or
        $shard.ci.attempt -cne $ci.attempt -or $shard.ci.job -cne $jobs[$Kind]) {
        throw "$Kind shard receipt belongs to a different candidate, run, attempt or job. Rerun all jobs."
    }
    foreach ($tool in ([ordered]@{ buildSdk = '11.0.100'; node = 'v26.14.0'; npm = '12.2.3' }).GetEnumerator()) {
        if ($shard.versions[$tool.Key] -cne $tool.Value) { throw "$Kind shard used a different $($tool.Key)." }
    }
    $shard
}

function Write-Shard([string]$Kind, [System.Collections.IDictionary]$Data) {
    Assert-Clean
    $path = Join-Path $evidence "$Kind-shard.json"
    $shard = [ordered]@{ schema = 'sharpdeps-hosted-shard/1'; candidate = $candidate; ci = $ci; versions = $versions }
    foreach ($key in $Data.Keys) { $shard[$key] = $Data[$key] }
    $shard | ConvertTo-Json -Depth 12 | Set-Content -LiteralPath $path -Encoding utf8
    "sha256=$(Get-Digest $path)" >> $env:GITHUB_OUTPUT
}

function Get-FullTrxFiles {
    $files = [ordered]@{}
    foreach ($directory in (Get-ChildItem -LiteralPath $evidence -Filter 'matrix-work-*' -Directory -Force)) {
        if ($directory.LinkType -or $directory.UnixMode -cnotlike 'd*') {
            throw "Full TRX work directory must be a non-linked directory: $($directory.Name)"
        }
        foreach ($file in (Get-ChildItem -LiteralPath $directory.FullName -Filter '*.trx' -File -Force)) {
            if ($file.LinkType -or $file.UnixMode -cnotlike '-*') {
                throw "Full TRX must be a regular non-linked file: $($directory.Name)/$($file.Name)"
            }
            $files.Add("$($directory.Name)/$($file.Name)", $file)
        }
    }
    $files
}

function New-FullTrxInventory($Fixture) {
    $expected = [ordered]@{}
    foreach ($id in @('reuse-equivalence', 'reuse-generation-fallback', 'reuse-file-proof', 'controlled-sdk10', 'controlled-sdk11')) {
        $expected["$id.trx"] = (Read-Json (Join-Path $evidence $Fixture.scenarios[$id].evidence)).observations.rawTrx
    }
    $markdown = (Read-Json (Join-Path $evidence $Fixture.scenarios['markdown-normal-session'].evidence)).observations
    $expected['markdown-normal.trx'] = $markdown.normal.rawTrx
    $expected['markdown-session.trx'] = $markdown.session.rawTrx

    $files = Get-FullTrxFiles
    if ((Compare-Object -ReferenceObject @($expected.Keys) -DifferenceObject @($files.Values.Name) -CaseSensitive) -or
        @($files.Values.DirectoryName | Sort-Object -CaseSensitive -Unique).Count -ne 1) {
        throw 'Full produced an incomplete or unexpected set of loose TRX files.'
    }
    $inventory = [ordered]@{}
    foreach ($path in $files.Keys) {
        $file = $files[$path]
        [xml]$trx = Get-Content -LiteralPath $file.FullName -Raw
        if ($trx.OuterXml -cne $expected[$file.Name]) {
            throw "Full loose TRX differs from the embedded scenario result: $path"
        }
        $inventory[$path] = Get-Digest $file.FullName
    }
    $inventory
}

if ($Phase -eq 'Package') {
    . $program.Package
    Write-Shard 'package' ([ordered]@{ artifacts = $hashes; observations = $observations })
    return
}

$trxDirectory = Join-Path $evidence 'normal-trx'
if ($Phase -in @('Ordinary', 'OrdinaryCli')) {
    . $program.FixturePreparation
    [void](New-Item -ItemType Directory -Path $trxDirectory)
    foreach ($project in $projects[$Phase]) {
        $file = [IO.Path]::GetFileNameWithoutExtension($project) + '.trx'
        Invoke-DotnetVerification 'test' @($project, '-c', 'Release', '--logger', "trx;LogFileName=$file", '--results-directory', $trxDirectory)
    }
    $normalCounts = Get-TrxCounts $trxDirectory
    Write-Shard ($Phase.ToLowerInvariant()) ([ordered]@{ normalCounts = $normalCounts })
    return
}

$package = Read-Shard (Join-Path $evidence 'package-shard.json') $env:SD060_PACKAGE_RECEIPT 'Package'
$versions = $package.versions
$artifacts = Join-Path $evidence 'packages'
$archives = [ordered]@{ vsix = 'sharpdeps-check.vsix'; cli = 'SharpDeps.Cli.0.6.0.nupkg'; mcp = 'SharpDeps.Mcp.0.6.0.nupkg' }
$hashes = [ordered]@{}
foreach ($id in $archives.Keys) {
    $hashes[$id] = Get-Digest (Join-Path $artifacts $archives[$id])
    if ($hashes[$id] -cne $package.artifacts[$id]) { throw "Transferred $id differs from the package shard." }
}
$observations = [ordered]@{}
foreach ($entry in ([ordered]@{ release = 'release-identity'; mcpStdio = 'mcp-stdio'; mcpMutation = 'mcp-mutation.json' }).GetEnumerator()) {
    $observations[$entry.Key] = Get-Digest (Join-Path $evidence $entry.Value)
    if ($observations[$entry.Key] -cne $package.observations[$entry.Key]) {
        throw "Transferred $($entry.Key) differs from the package shard."
    }
}
$cliPackage = Join-Path $artifacts $archives.cli
$mcpPackage = Join-Path $artifacts $archives.mcp
$vsix = Join-Path $artifacts $archives.vsix
$mcpIdentity = Read-Json (Join-Path $evidence 'mcp-stdio')
if ($mcpIdentity.sha256 -cne $hashes.mcp -or $mcpIdentity.candidate -cne $candidate) {
    throw 'Packaged MCP stdio exercised a different archive or commit.'
}

$webFiles = [ordered]@{
    browser = 'browser.json'; vscodeE2E = 'sd-027-e2e.json'; installedVsixE2E = 'sd-027-e2e-vsix.json'
    savedSourceE2E = 'sd-030-saved-source.json'
}
$fixtureReceipt = Join-Path $evidence 'candidate-scenarios.json'
if ($Phase -in @('Web', 'Full')) {
    Invoke-Checked $npm @('ci')
    $data = [ordered]@{ packageReceipt = $env:SD060_PACKAGE_RECEIPT }
    if ($Phase -eq 'Web') {
        Copy-Item -LiteralPath $vsix -Destination $archives.vsix
        $dev = Join-Path $env:RUNNER_TEMP 'sd060-development-extension'
        Invoke-Checked unzip @('-q', $vsix, 'extension/analyzer/bin/*', 'extension/out/extension.js',
            'extension/media/app/entry.js', 'extension/media/workers/elkLayout.worker.js', '-d', $dev)
        Copy-Item -LiteralPath "$dev/extension/analyzer/bin" -Destination 'analyzer/bin' -Recurse
        Copy-Item -LiteralPath "$dev/extension/out" -Destination 'out' -Recurse
        Copy-Item -LiteralPath "$dev/extension/media/app/entry.js" -Destination 'media/app/entry.js'
        Copy-Item -LiteralPath "$dev/extension/media/workers/elkLayout.worker.js" -Destination 'media/workers/elkLayout.worker.js'
        Assert-Clean
        . $program.FixturePreparation
        . $program.Web
        $data.npmTests = 'pass'
        $data.observations = [ordered]@{}
        foreach ($key in $webFiles.Keys) {
            $report = $webFiles[$key]
            if ($key -cne 'browser') {
                Copy-Item -LiteralPath (Join-Path '.local/verification' $report) -Destination $evidence
            }
            $data.observations[$key] = $observations[$key]
        }
    } else {
        . $program.Scenarios
        . $program.FixtureValidation
        $data.fixtureReceipt = Get-Digest $fixtureReceipt
        $data.fullTrx = New-FullTrxInventory $fixture
    }
    foreach ($id in $archives.Keys) {
        if ((Get-Digest (Join-Path $artifacts $archives[$id])) -cne $hashes[$id]) { throw "$id changed during $Phase." }
    }
    Write-Shard ($Phase.ToLowerInvariant()) $data
    return
}

$web = Read-Shard (Join-Path $evidence 'web-shard.json') $env:SD060_WEB_RECEIPT 'Web'
if ($web.packageReceipt -cne $env:SD060_PACKAGE_RECEIPT -or $web.npmTests -cne 'pass') {
    throw 'Web shard did not pass with this package receipt.'
}
foreach ($key in $webFiles.Keys) {
    $observations[$key] = Get-Digest (Join-Path $evidence $webFiles[$key])
    if ($observations[$key] -cne $web.observations[$key]) { throw "Transferred Web $key differs from the tested evidence." }
}

$full = Read-Shard (Join-Path $evidence 'full-shard.json') $env:SD060_FULL_RECEIPT 'Full'
if ($full.packageReceipt -cne $env:SD060_PACKAGE_RECEIPT -or (Get-Digest $fixtureReceipt) -cne $full.fixtureReceipt) {
    throw 'Full shard did not test this package or its scenario evidence changed.'
}
. $program.FixtureValidation
if (Compare-Object -ReferenceObject @(Get-ScenarioIds 'Linux') -DifferenceObject @($fixture.scenarios.Keys) -CaseSensitive) {
    throw 'Full Linux scenario coverage differs from the pinned ID set.'
}

$fullTrx = Get-FullTrxFiles
if ($full.fullTrx -isnot [System.Collections.IDictionary] -or -not $full.fullTrx.Count -or
    (Compare-Object -ReferenceObject @($full.fullTrx.Keys) -DifferenceObject @($fullTrx.Keys) -CaseSensitive)) {
    throw 'Transferred Full loose TRX file set differs from the producer receipt.'
}
foreach ($path in $fullTrx.Keys) {
    if ((Get-Digest $fullTrx[$path].FullName) -cne $full.fullTrx[$path]) {
        throw "Transferred Full loose TRX bytes differ from the producer receipt: $path"
    }
}

$normalCounts = Get-TrxCounts $trxDirectory
$combined = [ordered]@{ executed = 0; passed = 0; failed = 0; skipped = 0 }
$checkedFiles = [Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
foreach ($kind in @('Ordinary', 'OrdinaryCli')) {
    $digest = if ($kind -eq 'Ordinary') { $env:SD060_ORDINARY_RECEIPT } else { $env:SD060_ORDINARY_CLI_RECEIPT }
    $shard = Read-Shard (Join-Path $evidence ($kind.ToLowerInvariant() + '-shard.json')) $digest $kind
    Assert-Counts $shard.normalCounts $false
    $files = @($projects[$kind] | ForEach-Object { [IO.Path]::GetFileNameWithoutExtension($_) + '.trx' })
    if (Compare-Object -ReferenceObject $files -DifferenceObject @($shard.normalCounts.files.Keys) -CaseSensitive) {
        throw "$kind shard has incomplete or unexpected project TRX files."
    }
    foreach ($file in $files) {
        if (-not $checkedFiles.Add($file) -or $normalCounts.files[$file] -cne $shard.normalCounts.files[$file]) {
            throw "Transferred TRX bytes differ or were counted twice: $file"
        }
    }
    foreach ($key in @('executed', 'passed', 'failed', 'skipped')) { $combined[$key] += $shard.normalCounts[$key] }
}
if ($normalCounts.files.Count -ne $checkedFiles.Count) { throw 'Unexpected ordinary TRX files were transferred.' }
foreach ($key in $combined.Keys) {
    if ($normalCounts[$key] -ne $combined[$key]) { throw 'Transferred ordinary test counts differ.' }
}
Assert-Clean
. $program.Summary
