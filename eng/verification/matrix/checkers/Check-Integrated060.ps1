#requires -Version 7.0
[CmdletBinding()]
param([ValidateSet('Local', 'Reconcile')][string]$Mode = 'Local')

$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $false
$npm = if ($IsWindows) { 'npm.cmd' } else { 'npm' }
foreach ($directory in @($env:HARNESS_EVIDENCE_DIR, $env:HARNESS_REFERENCE_DIR)) {
    if (-not $directory -or -not (Test-Path -LiteralPath $directory -PathType Container)) {
        throw 'HARNESS_EVIDENCE_DIR and HARNESS_REFERENCE_DIR must name existing directories.'
    }
}
$evidence = (Get-Item -LiteralPath $env:HARNESS_EVIDENCE_DIR).FullName
$references = (Get-Item -LiteralPath $env:HARNESS_REFERENCE_DIR).FullName
$receipt = Join-Path $evidence 'integrated-matrix'
if (Test-Path -LiteralPath $receipt) { throw "Integrated receipt already exists: $receipt" }
$pwsh = (Get-Process -Id $PID).Path

function Invoke-Checked([string]$Application, [string[]]$Arguments) {
    & $Application @Arguments
    if ($LASTEXITCODE -ne 0) { throw "$Application exited $LASTEXITCODE ($($Arguments[0]))." }
}

function Read-Json([string]$Path) {
    Get-Content -LiteralPath $Path -Raw | ConvertFrom-Json -AsHashtable
}

function Get-Digest([string]$Path) {
    (Get-FileHash -Algorithm SHA256 -LiteralPath $Path).Hash.ToLowerInvariant()
}

function Assert-Clean {
    if ((Invoke-Checked git @('rev-parse', 'HEAD')).Trim() -cne $candidate -or
        @(Invoke-Checked git @('status', '--porcelain=v1', '--untracked-files=all')).Count) {
        throw 'The candidate checkout must remain clean at the verified commit.'
    }
}

function Get-ScenarioIds([string]$Platform) {
    if ($Platform -ceq 'macOS') { return @('packaged-launch', 'representative-analysis', 'sdk-symlink') }
    $ids = @('sem-net10-sdk10', 'sem-net10-sdk11', 'sem-net11-sdk11-union', 'multitarget-net10',
        'multitarget-net11', 'mixed-solution', 'generator-sdk10', 'generator-sdk11', 'quick-runtime-only',
        'saved-query-sdk-free', 'cli-index-update-query', 'sqlite-051', 'slnf-filter', 'reuse-equivalence',
        'reuse-generation-fallback', 'reuse-file-proof',
        'vsix-quick-auto-fetch', 'vsix-semantic-sdk', 'vsix-saved-query', 'markdown-normal-session',
        'controlled-sdk10', 'controlled-sdk11')
    if ($Platform -ceq 'Linux') { $ids += 'sdk-symlink' }
    $ids
}

function Assert-Counts($Counts, [bool]$RequireNoSkips) {
    if ($Counts.executed -isnot [long] -and $Counts.executed -isnot [int] -or
        $Counts.executed -le 0 -or $Counts.executed -ne $Counts.passed -or $Counts.failed -ne 0 -or
        $Counts.skipped -lt 0 -or ($RequireNoSkips -and $Counts.skipped -ne 0)) {
        throw 'A required test did not execute or pass, or test/skip counters were absent.'
    }
}

function Assert-Matrix($Matrix, [string]$Platform, [string]$ExpectedStatus) {
    if ($Matrix.schema -cne 'sharpdeps-integrated-matrix/1' -or $Matrix.candidate -cne $candidate -or
        $Matrix.platform -cne $Platform -or $Matrix.status -cne $ExpectedStatus) {
        throw "Wrong matrix identity or status for $Platform."
    }
    foreach ($id in @('vsix', 'cli', 'mcp')) {
        if ($Matrix.artifacts[$id] -cnotmatch '^[a-f0-9]{64}$') { throw "Missing $Platform $id archive digest." }
    }
    foreach ($id in (Get-ScenarioIds $Platform)) {
        if ($Matrix.scenarios[$id].status -cne 'pass' -or $Matrix.scenarios[$id].sha256 -cnotmatch '^[a-f0-9]{64}$') {
            throw "Required scenario $id lacks passing $Platform evidence."
        }
    }
    Assert-Counts $Matrix.normalCounts $false
    if ($Platform -cne 'macOS') { Assert-Counts $Matrix.controlledCounts $true }
    foreach ($key in @('release', 'mcpStdio', 'mcpMutation')) {
        if ($Matrix.observations[$key] -cnotmatch '^[a-f0-9]{64}$') { throw "Missing $Platform $key observation." }
    }
    if ($Platform -cne 'macOS') {
        foreach ($key in @('vscodeE2E', 'installedVsixE2E', 'savedSourceE2E', 'browser')) {
            if ($Matrix.observations[$key] -cnotmatch '^[a-f0-9]{64}$') { throw "Missing $Platform $key observation." }
        }
    }
    if ($Platform -ceq 'Windows' -and $Matrix.observations.syntamark -cnotmatch '^[a-f0-9]{64}$') {
        throw 'Missing Windows Syntamark package, normal, session and cache observation.'
    }
}

function Confirm-Ci($Matrix, [string]$PinnedReceipt, [string]$RunnerPrefix, [string]$JobName) {
    $repo = 'Htkym/sharpdeps'
    if ($Matrix.ci.repository -ine $repo -or $Matrix.ci.runId -notmatch '^[1-9]\d*$' -or
        $Matrix.ci.attempt -notmatch '^[1-9]\d*$' -or $Matrix.ci.job -cne $JobName) {
        throw "Authentic GitHub Actions execution is required for $($Matrix.platform)."
    }
    $run = $Matrix.ci.runId
    $attempt = $Matrix.ci.attempt
    $metadata = (Invoke-Checked gh @('api', "repos/$repo/actions/runs/$run/attempts/$attempt")) -join [Environment]::NewLine |
        ConvertFrom-Json -AsHashtable
    if ($metadata.head_sha -cne $candidate -or $metadata.conclusion -cne 'success' -or
        $metadata.id -ne $run -or $metadata.run_attempt -ne $attempt) {
        throw "CI run $run attempt $attempt did not succeed at $candidate."
    }
    $result = (Invoke-Checked gh @('api', "repos/$repo/actions/runs/$run/attempts/$attempt/jobs?per_page=100")) -join [Environment]::NewLine |
        ConvertFrom-Json -AsHashtable
    $jobs = @($result.jobs | Where-Object { $_.name -ceq $JobName })
    if ($jobs.Count -ne 1 -or $jobs[0].conclusion -cne 'success' -or
        -not @($jobs[0].labels | Where-Object { $_ -like "$RunnerPrefix*" }).Count) {
        throw "CI run $run lacks a successful $JobName on the actual $($Matrix.platform) runner."
    }
    $download = Join-Path $evidence $JobName
    [void](New-Item -ItemType Directory -Path $download)
    Invoke-Checked gh @('run', 'download', "$run", '--repo', $repo, '--name', $JobName, '--dir', $download) | Out-Host
    $actual = Join-Path $download 'integrated-matrix'
    if ((Get-Digest $actual) -cne (Get-Digest $PinnedReceipt)) {
        throw "Pinned $($Matrix.platform) evidence differs from the authenticated CI artifact."
    }
    [ordered]@{
        runId = "$run"; attempt = "$attempt"; jobId = $jobs[0].id; labels = @($jobs[0].labels)
        receipt = Get-Digest $actual; artifacts = $Matrix.artifacts
    }
}

function Invoke-DotnetVerification([string]$Action, [string[]]$Arguments) {
    if ($IsWindows) {
        $rtk = Join-Path $references 'Invoke-RtkDotNet.ps1'
        & $rtk -Action $Action -Arguments $Arguments
        if ($LASTEXITCODE -ne 0) { throw "RTK dotnet $Action exited $LASTEXITCODE." }
    } else {
        Invoke-Checked dotnet (@($Action) + $Arguments)
    }
}

function Get-TrxCounts([string]$Directory) {
    $files = @(Get-ChildItem -LiteralPath $Directory -Filter '*.trx' -File)
    if (-not $files.Count) { throw 'No TRX results were produced.' }
    $counts = [ordered]@{executed = 0; passed = 0; failed = 0; skipped = 0; files = [ordered]@{}}
    foreach ($file in $files) {
        [xml]$trx = Get-Content -Raw -LiteralPath $file.FullName
        $counters = $trx.SelectSingleNode('//*[local-name()="ResultSummary"]/*[local-name()="Counters"]')
        if (-not $counters -or [int]$counters.executed -le 0 -or [int]$counters.total -lt [int]$counters.executed) {
            throw "TRX $($file.Name) lacks actual test execution."
        }
        $counts.executed += [int]$counters.executed
        $counts.passed += [int]$counters.passed
        $counts.failed += [int]$counters.failed
        $counts.skipped += [int]$counters.total - [int]$counters.executed
        $counts.files[$file.Name] = Get-Digest $file.FullName
    }
    Assert-Counts $counts $false
    $counts
}

function Invoke-E2e([string]$Installed, [string]$Scenario, [string]$ExpectedReport, [string]$Cli) {
    $oldMode = $env:SHARPDEPTS_E2E_MODE
    $oldScenario = $env:SHARPDEPTS_E2E_SCENARIO
    $oldProfile = $env:SHARPDEPTS_E2E_PROFILE
    $oldCli = $env:SHARPDEPTS_E2E_CLI
    try {
        $env:SHARPDEPTS_E2E_MODE = $Installed
        $env:SHARPDEPTS_E2E_SCENARIO = $Scenario
        $env:SHARPDEPTS_E2E_PROFILE = Join-Path $evidence ('vscode-' + [guid]::NewGuid().ToString('N'))
        $env:SHARPDEPTS_E2E_CLI = $Cli
        if ($IsLinux) { Invoke-Checked 'xvfb-run' @('-a', 'npm', 'run', 'test:e2e') | Out-Host }
        else { Invoke-Checked $npm @('run', 'test:e2e') | Out-Host }
        Get-Digest (Join-Path '.local/verification' $ExpectedReport)
    }
    finally {
        $env:SHARPDEPTS_E2E_MODE = $oldMode
        $env:SHARPDEPTS_E2E_SCENARIO = $oldScenario
        $env:SHARPDEPTS_E2E_PROFILE = $oldProfile
        $env:SHARPDEPTS_E2E_CLI = $oldCli
    }
}

$candidate = (Invoke-Checked git @('rev-parse', 'HEAD')).Trim()
if ($candidate -cnotmatch '^[a-f0-9]{40}$' -or ($env:HARNESS_CANDIDATE -and $candidate -cne $env:HARNESS_CANDIDATE)) {
    throw 'Checkout HEAD differs from the integrated candidate.'
}
Assert-Clean
if ($Mode -eq 'Reconcile') {
    $platforms = [ordered]@{Windows = 'windows'; Linux = 'linux'; 'macOS' = 'macos'}
    $verified = [ordered]@{}
    foreach ($entry in $platforms.GetEnumerator()) {
        $path = Join-Path $references "$($entry.Value)-matrix.json"
        $matrix = Read-Json $path
        $status = if ($entry.Key -ceq 'Windows') { 'local-pass' } else { 'ci-pass' }
        Assert-Matrix $matrix $entry.Key $status
        $verified[$entry.Key] = switch ($entry.Key) {
            'Windows' { [ordered]@{receipt = Get-Digest $path; artifacts = $matrix.artifacts} }
            'Linux' { Confirm-Ci $matrix $path 'ubuntu' 'sd060-matrix-linux' }
            'macOS' { Confirm-Ci $matrix $path 'macos' 'sd060-matrix-macos' }
        }
    }
    Assert-Clean
    [ordered]@{schema = 'sharpdeps-integrated-reconciliation/1'; candidate = $candidate; status = 'pass'; platforms = $verified} |
        ConvertTo-Json -Depth 20 | Set-Content -LiteralPath $receipt -Encoding utf8
    exit 0
}

$platform = if ($IsWindows) { 'Windows' } elseif ($IsLinux) { 'Linux' } elseif ($IsMacOS) { 'macOS' } else { throw 'Unsupported verification platform.' }
$scope = if ($IsMacOS) { 'Smoke' } else { 'Full' }
$ci = $null
if ($env:GITHUB_ACTIONS -eq 'true') {
    if ($env:RUNNER_OS -cne $platform -or $env:GITHUB_SHA -cne $candidate -or
        $env:GITHUB_RUN_ID -notmatch '^[1-9]\d*$' -or $env:GITHUB_RUN_ATTEMPT -notmatch '^[1-9]\d*$') {
        throw 'CI runner metadata does not match the checkout and actual platform.'
    }
    $ci = [ordered]@{repository = $env:GITHUB_REPOSITORY; runId = $env:GITHUB_RUN_ID; attempt = $env:GITHUB_RUN_ATTEMPT; job = $env:GITHUB_JOB}
}
$runner = Invoke-Checked dotnet @('--info')
$runner | Set-Content -LiteralPath (Join-Path $evidence 'dotnet-info.txt') -Encoding utf8
$versions = [ordered]@{
    buildSdk = (Invoke-Checked dotnet @('--version')).Trim()
    node = (Invoke-Checked node @('--version')).Trim()
    npm = (Invoke-Checked $npm @('--version')).Trim()
}
if ($versions.buildSdk -cne '11.0.100' -or $versions.node -cne 'v26.14.0' -or $versions.npm -cne '12.2.3') {
    throw ('Integrated products require SDK 11.0.100, Node 26.14.0 and npm 12.2.3. Observed: ' + ($versions | ConvertTo-Json -Compress))
}

Invoke-Checked $npm @('ci')
Invoke-Checked $npm @('run', 'compile')
Invoke-Checked $npm @('run', 'lint')
Invoke-Checked $npm @('run', 'format:check')
Invoke-Checked $npm @('run', 'check:vsix')
$artifacts = Join-Path $evidence 'packages'
[void](New-Item -ItemType Directory -Path $artifacts)
Copy-Item -LiteralPath 'sharpdeps-check.vsix' -Destination (Join-Path $artifacts 'sharpdeps-check.vsix')
foreach ($tool in @('Cli', 'Mcp')) {
    Invoke-Checked dotnet @('pack', "analyzer/src/SharpDeps.$tool/SharpDeps.$tool.csproj", '-c', 'Release',
        '--artifacts-path', (Join-Path $evidence "$tool-build"), '-o', $artifacts)
}

$cliPackage = Join-Path $artifacts 'SharpDeps.Cli.0.6.0.nupkg'
$mcpPackage = Join-Path $artifacts 'SharpDeps.Mcp.0.6.0.nupkg'
$hashes = [ordered]@{vsix = Get-Digest (Join-Path $artifacts 'sharpdeps-check.vsix'); cli = Get-Digest $cliPackage; mcp = Get-Digest $mcpPackage}
Invoke-Checked $pwsh @('-NoProfile', '-File', (Join-Path $references 'check-release060.ps1'), '-ArtifactsDirectory', $artifacts)
Invoke-Checked $pwsh @('-NoProfile', '-File', (Join-Path $references 'check-mcpv24.ps1'), '-Package', $mcpPackage)
$observations = [ordered]@{
    release = Get-Digest (Join-Path $evidence 'release-identity')
    mcpStdio = Get-Digest (Join-Path $evidence 'mcp-stdio')
}
$mcpIdentity = Read-Json (Join-Path $evidence 'mcp-stdio')
if ($mcpIdentity.sha256 -cne $hashes.mcp -or $mcpIdentity.candidate -cne $candidate) {
    throw 'Packaged MCP stdio exercised a different archive or commit.'
}
$helper = Join-Path $evidence 'mcp-mutation.json'
Invoke-Checked node @('scripts/check-mcp-mutation.js', $mcpPackage, '0.6.0') |
    Set-Content -LiteralPath $helper -Encoding utf8
$observations.mcpMutation = Get-Digest $helper

if ($IsWindows) {
    Invoke-Checked $pwsh @('-NoProfile', '-File', (Join-Path $references 'Check-Syntamark.ps1'),
        '-CliPackage', $cliPackage, '-McpPackage', $mcpPackage)
    $observations.syntamark = Get-Digest (Join-Path $evidence 'syntamark')
}

foreach ($fixture in @('tests/fixtures/semantic-baseline/SemanticBaseline.sln', 'tests/fixtures/project-kinds/ProjectKinds.slnx')) {
    Invoke-Checked dotnet @('restore', $fixture)
}
Invoke-DotnetVerification 'build' @('tests/fixtures/semantic-baseline/src/Generator/Generator.csproj', '--no-restore')
$trxDirectory = Join-Path $evidence 'normal-trx'
[void](New-Item -ItemType Directory -Path $trxDirectory)
Invoke-DotnetVerification 'test' @('analyzer/SharpDeps.Analyzer.slnx', '-c', 'Release', '--logger', 'trx', '--results-directory', $trxDirectory)
$normalCounts = Get-TrxCounts $trxDirectory
Invoke-Checked $npm @('test')

$feedConfig = Join-Path $artifacts 'NuGet.Config'
Set-Content -LiteralPath $feedConfig -Encoding utf8 -Value '<configuration><packageSources><clear/><add key="candidate" value="."/></packageSources></configuration>'
$cliInstall = Join-Path $evidence 'cli-installed'
$oldPackages = $env:NUGET_PACKAGES
try {
    $env:NUGET_PACKAGES = Join-Path $evidence 'isolated-cli-packages'
    Invoke-Checked dotnet @('tool', 'install', 'SharpDeps.Cli', '--version', '0.6.0', '--configfile', $feedConfig, '--tool-path', $cliInstall)
} finally { $env:NUGET_PACKAGES = $oldPackages }
$installedDls = @(Get-ChildItem -LiteralPath $cliInstall -Recurse -Force -File -Filter 'SharpDeps.Cli.dll')
if ($installedDls.Count -ne 1) { throw 'Could not bind E2E to the unique installed CLI assembly.' }
$installedDll = $installedDls[0].FullName
if ($scope -ceq 'Full') {
    $browser = Join-Path $evidence 'browser.json'
    $oldBrowser = $env:PLAYWRIGHT_JSON_OUTPUT_FILE
    try {
        $env:PLAYWRIGHT_JSON_OUTPUT_FILE = $browser
        Invoke-Checked $npm @('run', 'test:browser', '--', '--reporter=json')
    } finally { $env:PLAYWRIGHT_JSON_OUTPUT_FILE = $oldBrowser }
    $browserReport = Read-Json $browser
    if ($browserReport.stats.expected -le 0 -or $browserReport.stats.unexpected -ne 0 -or $browserReport.stats.flaky -ne 0) {
        throw 'Playwright report does not show a passing browser suite.'
    }
    $observations.browser = Get-Digest $browser
    if ((Get-Digest 'sharpdeps-check.vsix') -cne $hashes.vsix) { throw 'VS Code would install a different VSIX archive.' }
    $observations.vscodeE2E = Invoke-E2e '' '' 'sd-027-e2e.json' $installedDll
    $observations.installedVsixE2E = Invoke-E2e 'vsix' '' 'sd-027-e2e-vsix.json' $installedDll
    $observations.savedSourceE2E = Invoke-E2e 'vsix' 'saved-source' 'sd-030-saved-source.json' $installedDll
}

$fixtureReceipt = Join-Path $evidence 'candidate-scenarios.json'
Invoke-Checked $pwsh @('-NoProfile', '-File', 'eng/verification/verify-060-matrix.ps1',
    '-ArtifactsDirectory', $artifacts, '-Receipt', $fixtureReceipt, '-Mode', $scope)
$fixture = Read-Json $fixtureReceipt
if ($fixture.schema -cne 'sharpdeps-060-scenarios/1' -or $fixture.candidate -cne $candidate) {
    throw 'Candidate fixture receipt is not tied to the integrated commit.'
}
foreach ($id in $hashes.Keys) {
    if ($fixture.artifacts[$id] -cne $hashes[$id]) { throw "Candidate fixtures exercised a different $id." }
}
foreach ($scenario in (Get-ScenarioIds $platform)) {
    $row = $fixture.scenarios[$scenario]
    if ($row.status -cne 'pass' -or @($row.command).Count -lt 2 -or -not $row.command[0] -or
        $row.evidence -cnotmatch '^[A-Za-z0-9][A-Za-z0-9_.-]*$' -or $row.sha256 -cnotmatch '^[a-f0-9]{64}$') {
        throw "Candidate did not produce reproducible passing evidence for $scenario."
    }
    $rawEvidence = Get-Item -LiteralPath (Join-Path $evidence $row.evidence)
    if ($rawEvidence.LinkType -or $rawEvidence.Length -le 0 -or (Get-Digest $rawEvidence.FullName) -cne $row.sha256) {
        throw "Scenario $scenario has missing or mismatched raw evidence."
    }
}

if ((Get-Digest (Join-Path $artifacts 'sharpdeps-check.vsix')) -cne $hashes.vsix -or
    (Get-Digest $cliPackage) -cne $hashes.cli -or (Get-Digest $mcpPackage) -cne $hashes.mcp) {
    throw 'Integrated package bytes changed after verification started.'
}
Assert-Clean
$result = [ordered]@{
    schema = 'sharpdeps-integrated-matrix/1'; candidate = $candidate; platform = $platform
    status = if ($ci) { 'ci-pass' } else { 'local-pass' }; artifacts = $hashes; ci = $ci; versions = $versions
    observations = $observations; normalCounts = $normalCounts; controlledCounts = $fixture.controlledCounts
    scenarios = $fixture.scenarios
    pendingPlatforms = if ($ci) { @() } else { @('Linux CI', 'macOS CI') }
}
Assert-Matrix $result $platform $result.status
$result | ConvertTo-Json -Depth 22 | Set-Content -LiteralPath $receipt -Encoding utf8

