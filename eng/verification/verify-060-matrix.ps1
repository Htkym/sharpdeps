#requires -Version 7.0
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$ArtifactsDirectory,
    [Parameter(Mandatory)][string]$Receipt,
    [Parameter(Mandatory)][ValidateSet('Full', 'Smoke')][string]$Mode
)

$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $false
$repo = (Get-Item (Join-Path $PSScriptRoot '../..')).FullName
$archives = (Get-Item -LiteralPath $ArtifactsDirectory).FullName
$receiptPath = [IO.Path]::GetFullPath($Receipt)
$directory = (New-Item -ItemType Directory -Force ([IO.Path]::GetDirectoryName($receiptPath))).FullName
if (Test-Path -LiteralPath $receiptPath) { throw "Receipt already exists: $receiptPath" }
$work = (New-Item -ItemType Directory (Join-Path $directory ('matrix-work-' + [guid]::NewGuid().ToString('N')))).FullName
$results = [ordered]@{}
$counts = [ordered]@{ executed = 0; passed = 0; failed = 0; skipped = 0 }
$extension = if ($IsWindows) { '.exe' } else { '' }
$dotnet = (Get-Command dotnet -CommandType Application | Select-Object -First 1).Source
$dotnet = (Get-Item -LiteralPath $dotnet).ResolveLinkTarget($true)?.FullName ?? $dotnet
$runtime = Join-Path $work "runtime/dotnet$extension"
$runtime10 = Join-Path $work "runtime10/dotnet$extension"
$dotnetRoot = Split-Path $dotnet
$cli = Join-Path $work "cli/sharpdeps$extension"
$vsix = Join-Path $archives 'sharpdeps-check.vsix'
$cliPackage = Join-Path $archives 'SharpDeps.Cli.0.6.0.nupkg'
$mcpPackage = Join-Path $archives 'SharpDeps.Mcp.0.6.0.nupkg'
$vsixContents = Join-Path $work 'vsix'
$semanticDll = Join-Path $vsixContents 'extension/analyzer/bin/semantic/sharpdeps-semantic-host.dll'
$quickDll = Join-Path $vsixContents 'extension/analyzer/bin/quick/code-map.dll'
$queryDll = Join-Path $vsixContents 'extension/analyzer/bin/query/sharpdeps-query-host.dll'
$npm = if ($IsWindows) { 'npm.cmd' } else { 'npm' }
$pwsh = (Get-Process -Id $PID).Path
$rtk = $env:SHARPDEPS_MATRIX_RTK
$env:DOTNET_CLI_USE_MSBUILD_SERVER = '0'
$env:MSBUILDDISABLENODEREUSE = '1'
$env:SHARPDEPS_TEST_REPOSITORY_ROOT = $repo

function Hash([string]$Path) {
    (Get-FileHash -LiteralPath $Path -Algorithm SHA256).Hash.ToLowerInvariant()
}

function Read-Json([string]$Path) {
    Get-Content -LiteralPath $Path -Raw | ConvertFrom-Json -AsHashtable
}

function Write-Json([string]$Path, $Value) {
    ConvertTo-Json -InputObject $Value -Depth 85 | Set-Content -LiteralPath $Path -Encoding utf8
}

function Require([bool]$Condition, [string]$Message) {
    if (-not $Condition) { throw $Message }
}

function Invoke-Native([string]$App, [string[]]$Arguments, [string]$Cwd = $work,
    [bool]$ExpectFailure = $false, [string]$InputLine) {
    Push-Location -LiteralPath $Cwd
    $timer = [Diagnostics.Stopwatch]::StartNew()
    try {
        $output = if ($InputLine) { $InputLine | & $App @Arguments 2>&1 } else { & $App @Arguments 2>&1 }
        $code = $LASTEXITCODE
        $raw = ($output | ForEach-Object { [string]$_ }) -join "`n"
        $trace.Add([ordered]@{ command = @($App) + $Arguments; cwd = $Cwd; exitCode = $code
            seconds = $timer.Elapsed.TotalSeconds; stdoutAndStderr = $raw; stdin = $InputLine })
        if (($code -ne 0) -ne $ExpectFailure) { throw "$App exited $code in $Cwd`: $raw" }
        $raw
    } finally { Pop-Location }
}

function Scenario([string]$Id, [scriptblock]$Action) {
    $trace = [Collections.Generic.List[object]]::new()
    $rawFile = "$Id.json"
    $path = Join-Path $directory $rawFile
    $status = 'pass'
    $details = $null
    $failure = $null
    try {
        $details = & $Action
        Require ($trace.Count -gt 0) "$Id executed no command."
    } catch {
        $status = 'fail'
        $failure = $_.ToString() + "`n" + $_.ScriptStackTrace
        Write-Warning "$Id`: $failure"
    }
    Write-Json $path ([ordered]@{ id = $Id; status = $status; commands = @($trace.ToArray()); observations = $details; error = $failure })
    $results[$Id] = [ordered]@{
        status = $status; command = if ($trace.Count) { $trace[-1].command } else { @() }
        evidence = $rawFile; sha256 = Hash $path
    }
}

function Set-ProcessVariable([string]$Key, $Value) {
    $path = "Env:$Key"
    if ($null -ne $Value) {
        Set-Item -LiteralPath $path -Value $Value
    } elseif (Test-Path -LiteralPath $path) {
        Remove-Item -LiteralPath $path
    }
}

function Use-Environment([hashtable]$Values, [scriptblock]$Action) {
    $previousEnvironment = @{}
    try {
        foreach ($key in $Values.Keys) {
            $previousEnvironment[$key] = [Environment]::GetEnvironmentVariable($key)
            Set-ProcessVariable $key $Values[$key]
        }
        & $Action
    } finally {
        foreach ($key in $previousEnvironment.Keys) { Set-ProcessVariable $key $previousEnvironment[$key] }
    }
}

function Copy-Runtime([string]$DestinationHost, [string]$Version) {
    $root = Split-Path $DestinationHost
    $null = New-Item -ItemType Directory "$root/host/fxr", "$root/shared/Microsoft.NETCore.App" -Force
    Copy-Item -LiteralPath $dotnet -Destination $DestinationHost
    Copy-Item -LiteralPath "$dotnetRoot/host/fxr/$Version" -Destination "$root/host/fxr" -Recurse
    Copy-Item -LiteralPath "$dotnetRoot/shared/Microsoft.NETCore.App/$Version" -Destination "$root/shared/Microsoft.NETCore.App" -Recurse
}

function Runtime-Only([string]$HostPath, [scriptblock]$Action) {
    $root = Split-Path $HostPath
    $entries = foreach ($entry in $env:PATH -split [IO.Path]::PathSeparator) {
        if (-not $entry) { continue }
        if (-not (Test-Path -LiteralPath (Join-Path $entry "dotnet$extension") -PathType Leaf)) {
            $entry
        } elseif (-not $IsWindows -and $entry -in @('/bin', '/usr/bin', '/usr/local/bin')) {
            $tools = Join-Path $work ("system-tools-" + ($entry -replace '/', '-'))
            if (-not (Test-Path -LiteralPath $tools)) {
                $null = New-Item -ItemType Directory $tools
                foreach ($tool in Get-ChildItem -LiteralPath $entry -File | Where-Object Name -cne 'dotnet') {
                    $null = New-Item -ItemType SymbolicLink -Path (Join-Path $tools $tool.Name) -Target $tool.FullName
                }
            }
            $tools
        }
    }
    Use-Environment @{
        DOTNET_ROOT = $root; DOTNET_ROOT_X64 = $root; DOTNET_ROOT_ARM64 = $root
        DOTNET_HOST_PATH = $HostPath; PATH = (@($root) + $entries) -join [IO.Path]::PathSeparator
        MSBuildSDKsPath = $null; MSBUILD_EXE_PATH = $null; DOTNET_MSBUILD_SDK_RESOLVER_CLI_DIR = $null
    } $Action
}

function Pin-Sdk([string]$Root, [string]$Sdk) {
    Write-Json (Join-Path $Root 'global.json') @{ sdk = @{ version = $Sdk; rollForward = 'disable' } }
}

function New-Fixture([string]$Name, [string]$Framework = 'net10.0', [string]$Sdk = '11.0.100') {
    $root = (New-Item -ItemType Directory (Join-Path $work $Name)).FullName
    Pin-Sdk $root $Sdk
    $tfm = if ($Framework.Contains(';')) { 'TargetFrameworks' } else { 'TargetFramework' }
    Set-Content -LiteralPath "$root/Fixture.csproj" -Value "<Project Sdk=`"Microsoft.NET.Sdk`"><PropertyGroup><$tfm>$Framework</$tfm></PropertyGroup></Project>"
    Set-Content -LiteralPath "$root/Fixture.cs" -Value @'
namespace MatrixFixture;
#if NET11_0
public sealed class MatrixEleven { }
#else
public sealed class MatrixTen { }
#endif
'@
    Set-Content -LiteralPath "$root/NuGet.Config" -Value '<configuration><packageSources><clear/></packageSources></configuration>'
    $root
}

function Semantic([string]$Root, [string]$Target, [string]$Sdk, [string[]]$Frameworks,
    [string]$HostPath = $dotnet, [switch]$Mixed, [switch]$Generator) {
    $logs = (New-Item -ItemType Directory (Join-Path $Root 'reports')).FullName
    $probePath = Join-Path $logs 'semantic.json'
    $null = Invoke-Native $HostPath @($semanticDll, '--solution', (Join-Path $Root $Target), '--output', $probePath) $Root
    $probe = Read-Json $probePath
    $graph = Read-Json (Join-Path $logs 'report-v3.json')
    Require ($probe.environment.sdkVersion -ceq $Sdk -and $probe.environment.msBuildVersion -and
        (Split-Path $probe.environment.msBuildPath -Leaf) -ceq $Sdk -and
        $probe.environment.hostRuntimeVersion -match '\b11\.0\.0\b') 'Semantic did not report the pinned SDK, MSBuild, and Runtime 11.'
    $loaded = @($probe.variants | Where-Object loadState -eq 'loaded')
    $actualFrameworks = @($loaded.targetFramework | Sort-Object -Unique)
    Require ($loaded.Count -gt 0 -and -not (Compare-Object @($Frameworks | Sort-Object) $actualFrameworks)) 'Loaded TFM set differs from the fixture.'
    Require (@($loaded | Where-Object errorDiagnosticCount -gt 0).Count -eq 0) 'A loaded compilation has source errors.'
    if ($Mixed) { Require ($probe.coverage.failed -gt 0) 'The unavailable project was not reported failed.' }
    else { Require ($probe.coverage.failed -eq 0) 'An expected project failed to load.' }
    if ($Generator) {
        Require (@($loaded | Where-Object generatedDocumentCount -gt 0).Count -gt 0) 'No source-generator output was loaded.'
        Require (@($graph.relations | Where-Object generatedEvidenceCount -gt 0).Count -gt 0) 'No generated dependency evidence was published.'
    }
    [ordered]@{ probe = $probe; graph = $graph }
}

function Confirm-MixedCall([string]$Root, $Observation) {
    $probe = $Observation.probe
    $graph = $Observation.graph
    Require ($graph.target.kind -ceq 'solution' -and $graph.target.relativePath -ceq 'Mixed.sln' -and
        $probe.variants.Count -eq 2 -and $graph.coverage.failed -eq 0) 'Semantic did not analyze the two-project solution.'
    foreach ($project in @(@{ path = 'App/App.csproj'; tfm = 'net11.0' }, @{ path = 'Library/Library.csproj'; tfm = 'net10.0' })) {
        $loaded = @($probe.variants | Where-Object {
            ([IO.Path]::GetRelativePath($Root, $_.projectPath) -replace '\\', '/') -ceq $project.path -and
            $_.targetFramework -ceq $project.tfm -and $_.loadState -ceq 'loaded' -and $_.compilationObtained
        })
        Require ($loaded.Count -eq 1) "Semantic did not load $($project.path) as $($project.tfm)."
    }
    $app = @($graph.projects | Where-Object { $_.relativePath -ceq 'App/App.csproj' -and $_.targetFramework -ceq 'net11.0' -and $_.loadState -ceq 'loaded' })
    $library = @($graph.projects | Where-Object { $_.relativePath -ceq 'Library/Library.csproj' -and $_.targetFramework -ceq 'net10.0' -and $_.loadState -ceq 'loaded' })
    Require ($app.Count -eq 1 -and $library.Count -eq 1 -and $app[0].id -and $library[0].id -and
        $app[0].id -cne $library[0].id -and $app[0].variantId -and $library[0].variantId -and
        $app[0].variantId -cne $library[0].variantId) 'The graph did not publish distinct loaded project and TFM identities.'
    $caller = @($graph.types | Where-Object { $_.projectVariantId -ceq $app[0].variantId -and $_.fullName -ceq 'MixedApp.EntryPoint' -and -not $_.isExternal })
    $callee = @($graph.types | Where-Object { $_.projectVariantId -ceq $library[0].variantId -and $_.fullName -ceq 'MixedLibrary.LibraryApi' -and -not $_.isExternal })
    Require ($caller.Count -eq 1 -and $callee.Count -eq 1) 'The graph did not bind both fixture types to their project variants.'
    $relation = @($graph.relations | Where-Object {
        $_.sourceEntityId -ceq $caller[0].id -and $_.targetEntityId -ceq $callee[0].id -and
        'calls' -cin $_.kinds -and $_.basis -ceq 'symbolResolved' -and $_.confidence -ceq 'resolved'
    })
    Require ($relation.Count -eq 1) 'Missing resolved cross-project call from the net11 app to the net10 library.'
    $reports = Join-Path $Root 'reports'
    $declaration = @(Get-Content -LiteralPath (Join-Path $reports $graph.declarationIndex.fileName) |
        ForEach-Object { $_ | ConvertFrom-Json -AsHashtable } | Where-Object {
            $_.typeId -ceq $callee[0].id -and $_.projectVariantId -ceq $library[0].variantId -and $_.relativePath -ceq 'Library/LibraryApi.cs'
        })
    $source = @($graph.sourceManifest | Where-Object { $_.relativePath -ceq 'App/EntryPoint.cs' -and $_.origin -ceq 'userSource' })
    Require ($declaration.Count -eq 1 -and $source.Count -eq 1) 'Missing physical declaration or caller source for the cross-project relation.'
    $call = @(Get-Content -LiteralPath (Join-Path $reports $graph.evidenceIndex.fileName) |
        ForEach-Object { $_ | ConvertFrom-Json -AsHashtable } | Where-Object {
            $_.relationId -ceq $relation[0].id -and $_.sourceTypeId -ceq $caller[0].id -and $_.targetTypeId -ceq $callee[0].id -and
            $_.sourceMemberId -and $_.targetMemberId -and $_.kind -ceq 'calls' -and $_.confidence -ceq 'resolved' -and $_.documentId -ceq $source[0].id
        })
    Require ($call.Count -eq 1) 'Missing physical call-site evidence for the resolved cross-project relation.'
    $span = $call[0].physicalSpan
    $text = Get-Content -LiteralPath (Join-Path $Root 'App/EntryPoint.cs') -Raw
    $expression = $text.Substring($span.start, $span.length)
    Require ($expression -ceq 'LibraryApi.ReadValue()') 'The call evidence does not point at the expected library invocation.'
    [ordered]@{ app = $app[0]; library = $library[0]; relation = $relation[0]; call = $call[0];
        expression = $expression; libraryDeclaration = $declaration[0] }
}

function Restore([string]$Root, [string]$Target = 'Fixture.csproj') {
    $null = Invoke-Native $dotnet @('restore', $Target, '-v', 'quiet') $Root
}

function Mutation([string]$Verb, [string]$Root, [string]$Target, [string[]]$Extra = @()) {
    $raw = Invoke-Native $cli (@($Verb, '--root', $Root, '--target', $Target, '--trusted', '--timeout-seconds', '0', '--quiet') + $Extra) $Root
    $reply = $raw | ConvertFrom-Json -AsHashtable
    Require ($reply.result.generation -gt 0 -and $reply.result.snapshotId) 'Mutation did not publish a generation and snapshot.'
    $reply.result
}

function Find([string]$Root, [string]$Term, [string[]]$Extra = @()) {
    $raw = Invoke-Native $cli (@('find-symbols', '--root', $Root, '--term', $Term, '--max-milliseconds', '30000') + $Extra) $Root
    $raw | ConvertFrom-Json -AsHashtable
}

function Test-Trx([string]$Name, [string]$Project, [string]$Filter, [int]$Minimum,
    [hashtable]$Settings = @{}, [switch]$Controlled) {
    $target = Join-Path $repo "analyzer/tests/$Project/$Project.csproj"
    $build = if ($Settings.SharpDepsUseMarkdownSessions -eq 'true') { 'test-build-markdown-session' } else { 'test-build-normal' }
    $arguments = @('test', $target, '-c', 'Release', '--artifacts-path', (Join-Path $work $build),
        '--logger', "trx;LogFileName=$Name.trx", '--results-directory', $work, '--filter', $Filter)
    if ($Controlled) { $arguments += @('--settings', (Join-Path $PSScriptRoot 'matrix/controlled.runsettings')) }
    $testHome = (New-Item -ItemType Directory -Force (Join-Path $work 'test-home')).FullName
    $testEnvironment = @{
        TEMP = $testHome; TMP = $testHome; TMPDIR = $testHome
        DOTNET_CLI_HOME = $testHome; LOCALAPPDATA = $testHome
        UseSharedCompilation = 'false'; DOTNET_GENERATE_ASPNET_CERTIFICATE = 'false'
        DOTNET_CLI_WORKLOAD_UPDATE_NOTIFY_DISABLE = 'true'
    } + $Settings
    $testFailure = $null
    try {
        $null = Use-Environment $testEnvironment {
            if ($rtk) { Invoke-Native $pwsh (@('-NoProfile', '-File', $rtk, '-Action', 'test') + $arguments[1..($arguments.Count - 1)]) $repo }
            else { Invoke-Native $dotnet $arguments $repo }
        }
    } catch { $testFailure = $_ }
    $trxPath = Join-Path $work "$Name.trx"
    if ($testFailure -and -not (Test-Path -LiteralPath $trxPath)) { throw $testFailure }
    [xml]$trx = Get-Content -LiteralPath $trxPath -Raw
    $rows = @($trx.SelectNodes('//*[local-name()="UnitTestResult"]'))
    $tally = [ordered]@{
        executed = @($rows | Where-Object outcome -ne 'NotExecuted').Count
        passed = @($rows | Where-Object outcome -eq 'Passed').Count
        failed = @($rows | Where-Object { $_.outcome -notin @('Passed', 'NotExecuted') }).Count
        skipped = @($rows | Where-Object outcome -eq 'NotExecuted').Count
    }
    if ($Controlled) { foreach ($key in @($counts.Keys)) { $counts[$key] += $tally[$key] } }
    if ($testFailure) { throw $testFailure }
    Require ($tally.passed -ge $Minimum -and $tally.failed -eq 0 -and $tally.skipped -eq 0) "$Name has missing, failed or skipped tests."
    [ordered]@{ counts = $tally; rawTrx = $trx.OuterXml }
}

Push-Location -LiteralPath $repo
try {
    $candidate = (git rev-parse HEAD).Trim()
    Require ($LASTEXITCODE -eq 0 -and $candidate -cmatch '^[a-f0-9]{40}$') 'Could not identify the candidate.'
    $hashes = [ordered]@{ vsix = Hash $vsix; cli = Hash $cliPackage; mcp = Hash $mcpPackage }
    [IO.Compression.ZipFile]::ExtractToDirectory($vsix, $vsixContents)
    Copy-Runtime $runtime '11.0.0'
    $runtime10Version = (Get-ChildItem -LiteralPath "$dotnetRoot/shared/Microsoft.NETCore.App" -Directory -Filter '10.*' |
        Sort-Object { [version]$_.Name } -Descending | Select-Object -First 1).Name
    if ($Mode -eq 'Full') { Copy-Runtime $runtime10 $runtime10Version }
    $installFeed = (New-Item -ItemType Directory (Join-Path $work 'feed')).FullName
    Copy-Item -LiteralPath $cliPackage, $mcpPackage -Destination $installFeed
    $feed = Join-Path $installFeed 'NuGet.Config'
    Set-Content -LiteralPath $feed -Value '<configuration><packageSources><clear/><add key="candidate" value="."/></packageSources></configuration>'
    $installTrace = [Collections.Generic.List[object]]::new()
    $trace = $installTrace
    Use-Environment @{ NUGET_PACKAGES = (Join-Path $work 'tool-packages'); DOTNET_CLI_HOME = (Join-Path $work 'tool-home') } {
        foreach ($tool in @('Cli', 'Mcp')) {
            $null = Invoke-Native $dotnet @('tool', 'install', "SharpDeps.$tool", '--version', '0.6.0', '--configfile', $feed,
                '--tool-path', (Join-Path $work $tool.ToLowerInvariant()))
        }
    }
    Write-Json (Join-Path $work 'tool-installs.json') $installTrace.ToArray()

    $main = New-Fixture 'primary'
    $net10 = New-Fixture 'target-sdk10' 'net10.0' '10.0.404'
    $packagedQuick = {
        Runtime-Only $runtime {
            Require (-not (Invoke-Native $runtime @('--list-sdks') $main)) 'Quick found an SDK in the runtime-only root.'
            $runtimeList = Invoke-Native $runtime @('--list-runtimes') $main
            Require ($runtimeList -match 'Microsoft.NETCore.App 11.0.0') 'Quick was not bound to the .NET 11 runtime.'
            $quickPath = Join-Path $work 'quick/report.json'
            $null = Invoke-Native $runtime @($quickDll, '--solution', (Join-Path $main 'Fixture.csproj'), '--output', $quickPath) $main
            $report = Read-Json (Join-Path (Split-Path $quickPath) 'report-v3.json')
            Require ($report.mode -eq 'quick' -and 'MatrixTen' -cin $report.types.name) 'Packaged Quick did not report the fixture declaration.'
            $report
        }
    }
    if ($Mode -eq 'Smoke') {
        Scenario 'packaged-launch' {
            $help = Invoke-Native $cli @('help') $main | ConvertFrom-Json -AsHashtable
            Require ($help.result.package -ceq 'SharpDeps.Cli@0.6.0') 'Installed CLI version differs.'
            & $packagedQuick
        }
        Scenario 'representative-analysis' {
            Restore $main
            Semantic $main 'Fixture.csproj' '11.0.100' 'net10.0'
        }
    } else {
        foreach ($case in @(@{ id = 'sem-net10-sdk10'; root = $net10; sdk = '10.0.404' },
            @{ id = 'sem-net10-sdk11'; root = $main; sdk = '11.0.100' })) {
            Scenario $case.id {
                Restore $case.root
                Semantic $case.root 'Fixture.csproj' $case.sdk 'net10.0'
            }
        }
        Scenario 'sem-net11-sdk11-union' {
            $root = New-Fixture 'union' 'net11.0'
            Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'matrix/Cases.cs') -Destination $root
            Restore $root
            $observation = Semantic $root 'Fixture.csproj' '11.0.100' 'net11.0'
            Require (@($observation.graph.types | Where-Object { $_.name -ceq 'Result' -and $_.kind -ceq 'union' }).Count -eq 1) 'Result was not published as a union.'
            $observation
        }
        foreach ($tfm in @('net10.0', 'net11.0')) {
            Scenario "multitarget-$($tfm.Split('.')[0])" {
                $root = New-Fixture "multi-$tfm" 'net10.0;net11.0'
                Restore $root
                $snapshot = Mutation 'index' $root 'Fixture.csproj' @('--project', 'Fixture.csproj', '--tfm', $tfm)
                $symbol = if ($tfm -ceq 'net10.0') { 'MatrixTen' } else { 'MatrixEleven' }
                $other = if ($symbol -ceq 'MatrixTen') { 'MatrixEleven' } else { 'MatrixTen' }
                $view = Find $root $symbol
                $excluded = Find $root $other
                Require ("MatrixFixture.$symbol" -cin $view.items.name -and
                    "MatrixFixture.$other" -cnotin $excluded.items.name) 'The selected CLI TFM did not control the saved declarations.'
                [ordered]@{ index = $snapshot; symbols = $view }
            }
        }
        Scenario 'mixed-solution' {
            $root = (New-Item -ItemType Directory (Join-Path $work 'mixed')).FullName
            $null = New-Item -ItemType Directory "$root/App", "$root/Library"
            Pin-Sdk $root '11.0.100'
            Copy-Item -LiteralPath (Join-Path $main 'NuGet.Config') -Destination $root
            Set-Content -LiteralPath "$root/App/App.csproj" -Value '<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><OutputType>Exe</OutputType><TargetFramework>net11.0</TargetFramework></PropertyGroup><ItemGroup><ProjectReference Include="../Library/Library.csproj"/></ItemGroup></Project>'
            Set-Content -LiteralPath "$root/Library/Library.csproj" -Value '<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup></Project>'
            Set-Content -LiteralPath "$root/App/EntryPoint.cs" -Value 'using MixedLibrary; namespace MixedApp; internal static class EntryPoint { private static int Main() => LibraryApi.ReadValue(); }'
            Set-Content -LiteralPath "$root/Library/LibraryApi.cs" -Value 'namespace MixedLibrary; public static class LibraryApi { public static int ReadValue() => 42; }'
            $null = Invoke-Native $dotnet @('new', 'sln', '--name', 'Mixed', '--format', 'sln') $root
            $null = Invoke-Native $dotnet @('sln', 'Mixed.sln', 'add', 'App/App.csproj', 'Library/Library.csproj') $root
            Restore $root 'Mixed.sln'
            $observation = Semantic $root 'Mixed.sln' '11.0.100' @('net10.0', 'net11.0')
            $observation.crossProjectCall = Confirm-MixedCall $root $observation

            $root = New-Fixture 'partial-load'
            $null = New-Item -ItemType Directory "$root/Broken"
            Set-Content -LiteralPath "$root/Broken/Broken.csproj" -Value '<Project Sdk="SharpDeps.Missing.Sdk"><PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup></Project>'
            Set-Content -LiteralPath "$root/Mixed.slnx" -Value '<Solution><Project Path="Fixture.csproj"/><Project Path="Broken/Broken.csproj"/></Solution>'
            Restore $root
            $observation.partialLoad = Semantic $root 'Mixed.slnx' '11.0.100' 'net10.0' -Mixed
            $observation
        }
        foreach ($sdk in @('10.0.404', '11.0.100')) {
            Scenario "generator-sdk$($sdk.Split('.')[0])" {
                $root = Join-Path $work "generator-$sdk"
                Copy-Item -LiteralPath (Join-Path $repo 'tests/fixtures/semantic-baseline') -Destination $root -Recurse
                Get-ChildItem -LiteralPath $root -Recurse -Directory | Where-Object Name -in @('bin', 'obj') |
                    Sort-Object { $_.FullName.Length } -Descending | Remove-Item -Recurse -Force
                Pin-Sdk $root $sdk
                Restore $root 'SemanticBaseline.sln'
                $args = @('build', 'src/Generator/Generator.csproj', '--no-restore')
                if ($rtk) { $null = Invoke-Native $pwsh (@('-NoProfile', '-File', $rtk, '-Action', 'build') + $args[1..($args.Count - 1)]) $root }
                else { $null = Invoke-Native $dotnet $args $root }
                Semantic $root 'SemanticBaseline.sln' $sdk @('net8.0', 'net10.0', 'netstandard2.0') -Generator
            }
        }
        Scenario 'quick-runtime-only' { & $packagedQuick }
        Scenario 'cli-index-update-query' {
            $root = New-Fixture 'cli-mutation'
            Restore $root
            $before = Mutation 'index' $root 'Fixture.csproj'
            Require ('MatrixFixture.MatrixTen' -cin (Find $root 'MatrixTen').items.name) 'Initial CLI declaration is missing.'
            Set-Content -LiteralPath "$root/Fixture.cs" -Value 'public sealed class MatrixAfter { }'
            $after = Mutation 'update' $root 'Fixture.csproj'
            $view = Find $root 'MatrixAfter'
            Require ($after.generation -eq $before.generation + 1 -and $after.snapshotId -cne $before.snapshotId -and
                'MatrixAfter' -cin $view.items.name) 'CLI update did not advance exactly once and publish the edited declaration.'
            [ordered]@{ before = $before; after = $after; find = $view }
        }
        $saved = New-Fixture 'saved'
        $savedState = @{}
        Scenario 'saved-query-sdk-free' {
            Restore $saved
            $savedState.snapshot = Mutation 'index' $saved 'Fixture.csproj'
            Runtime-Only $runtime {
                $sdkOutput = Invoke-Native $runtime @('--list-sdks') $saved
                Require (-not $sdkOutput) 'Query fixture found an SDK in the runtime-only root.'
                $line = '{"requestId":"matrix-find","kind":"search","term":"MatrixTen"}'
                $responses = (Invoke-Native $runtime @($queryDll, '--root', $saved) $saved -InputLine $line) -split '\r?\n' |
                    ForEach-Object { $_ | ConvertFrom-Json -AsHashtable }
                $reply = $responses | Where-Object requestId -eq 'matrix-find'
                Require ($reply.snapshot.generation -eq $savedState.snapshot.generation -and @($reply.items | Where-Object { $_.label -match '\bMatrixTen\b' }).Count -gt 0) 'SDK-free Query did not read the saved symbol and generation.'
                $responses
            }
        }
        Scenario 'sqlite-051' {
            $root = (New-Item -ItemType Directory (Join-Path $work 'legacy')).FullName
            $path = Join-Path $repo 'tests/fixtures/incremental-sdk11'
            $provenance = Read-Json (Join-Path $path 'provenance.json')
            $state = (New-Item -ItemType Directory "$root/.sharpdeps").FullName
            foreach ($suffix in @('', '-wal', '-shm')) {
                Copy-Item -LiteralPath "$path/index-0.5.1.sqlite$suffix" -Destination "$state/index.sqlite$suffix"
            }
            Copy-Item -LiteralPath "$path/Legacy.csproj", "$path/Legacy.cs" -Destination $root
            Write-Json "$state/workspace.json" @{ schemaVersion = 1; workspaceUuid = $provenance.workspaceUuid
                cursorKey = [Convert]::ToBase64String([Security.Cryptography.RandomNumberGenerator]::GetBytes(32)) }
            $prior = Find $root 'LegacyService'
            Require ($prior.snapshot.generation -eq 1 -and 'LegacyService' -cin $prior.items.name) 'The installed CLI did not read the 0.5.1 index.'
            Set-Content -LiteralPath "$root/Legacy.cs" -Value 'public class UpdatedService { public int Value => 2; }'
            Restore $root 'Legacy.csproj'
            $updated = Mutation 'update' $root 'Legacy.csproj'
            $view = Find $root 'UpdatedService'
            Require ($updated.generation -eq 2 -and 'UpdatedService' -cin $view.items.name -and
                'LegacyService' -cnotin (Find $root 'LegacyService').items.name) 'The installed CLI did not migrate the old index.'
            [ordered]@{ provenance = $provenance; before = $prior; update = $updated; after = $view }
        }
        Scenario 'slnf-filter' {
            $root = New-Fixture 'filter'
            $null = New-Item -ItemType Directory "$root/Selected", "$root/Excluded"
            Move-Item -LiteralPath "$root/Fixture.csproj", "$root/Fixture.cs" -Destination "$root/Selected"
            Copy-Item -LiteralPath "$root/Selected/Fixture.csproj" -Destination "$root/Excluded/Excluded.csproj"
            Set-Content -LiteralPath "$root/Excluded/Excluded.cs" -Value 'public sealed class ExcludedType { }'
            Set-Content -LiteralPath "$root/All.slnx" -Value '<Solution><Project Path="Selected/Fixture.csproj"/><Project Path="Excluded/Excluded.csproj"/></Solution>'
            Write-Json "$root/Selected.slnf" @{ solution = @{ path = 'All.slnx'; projects = @('Selected/Fixture.csproj') } }
            Restore $root 'All.slnx'
            $controlArgs = @('--index', '.sharpdeps/unfiltered.sqlite')
            $controlIndex = Mutation 'index' $root 'All.slnx' $controlArgs
            $control = Find $root 'ExcludedType' $controlArgs
            Require ('ExcludedType' -cin $control.items.name) 'The unfiltered control did not include the second project.'
            $index = Mutation 'index' $root 'Selected.slnf'
            $view = Find $root 'MatrixTen'
            $excluded = Find $root 'ExcludedType'
            Require ('MatrixFixture.MatrixTen' -cin $view.items.name -and 'ExcludedType' -cnotin $excluded.items.name -and
                $view.snapshot.freshness -ceq 'unverified') 'Filtered index did not limit projects or preserve unverified freshness.'
            [ordered]@{ controlIndex = $controlIndex; controlQuery = $control; index = $index; query = $view; excludedQuery = $excluded }
        }
        Scenario 'reuse-equivalence' {
            $tests = 'FullyQualifiedName~MatchesFreshIndexAfterSourceAndReferenceEdits|FullyQualifiedName~SeparateFullExtractionMatchesUnchangedMarkdownAndProjectUpdatesWithTheSameLineage'
            Test-Trx 'reuse-equivalence' 'SharpDeps.Cli.Tests' $tests 3
        }
        Scenario 'reuse-generation-fallback' {
            Test-Trx 'reuse-generation-fallback' 'SharpDeps.Cli.Tests' 'FullyQualifiedName~KeepsPriorGenerationOnFailure' 1
        }
        Scenario 'reuse-file-proof' {
            Test-Trx 'reuse-file-proof' 'SharpDeps.Cli.Tests' 'FullyQualifiedName~ReuseClosureProfileTests' 1
        }
        Scenario 'markdown-normal-session' {
            $project = 'SharpDeps.Markdown.Tests'
            $filter = 'FullyQualifiedName~RejectsPreviousVersionStamp'
            $normal = Test-Trx 'markdown-normal' $project $filter 1 @{ SharpDepsUseMarkdownSessions = 'false' }
            $session = Test-Trx 'markdown-session' $project $filter 1 @{ SharpDepsUseMarkdownSessions = 'true' }
            [ordered]@{ normal = $normal; session = $session }
        }
        $sdk10 = if ($IsLinux) {
            @{ name = 'LinuxNet10Oracle.ExactNet10GraphAndPackageFallback'; profile = 'exact-sdk-graph-reuse-and-package-fallback' }
        } else {
            @{ name = 'Sdk10Oracle.Sdk100404'; profile = 'exact-sdk-single-package' }
        }
        foreach ($case in @((@{ id = 'controlled-sdk10' } + $sdk10),
            @{ id = 'controlled-sdk11'; name = 'Sdk11Oracle.Sdk110100'; profile = 'exact-sdk-no-package' })) {
            Scenario $case.id {
                $class, $method = $case.name.Split('.')
                $record = Test-Trx $case.id 'SharpDeps.Cli.Tests' "ControlledSdkOracle=true&FullyQualifiedName~$class&FullyQualifiedName~$method" 1 -Controlled
                Require ($record.counts.executed -eq 1) "$($case.id) must execute exactly one controlled test."
                $record['profile'] = $case.profile
                $record
            }
            $results[$case.id]['profile'] = $case.profile
        }
        foreach ($case in @(@{id = 'vsix-quick-auto-fetch'; kind = 'quick'}, @{id = 'vsix-semantic-sdk'; kind = 'semantic'},
            @{id = 'vsix-saved-query'; kind = 'query'})) {
            $systemTarDirectory = if ($IsWindows -and $case.kind -eq 'quick') { Join-Path $env:SystemRoot 'System32' }
            Scenario $case.id {
                $reportPath = Join-Path $work "$($case.id)-vscode.json"
                $profile = Join-Path $work "$($case.id)-profile"
                $settings = @{
                    SHARPDEPTS_E2E_MODE = 'vsix'; SHARPDEPTS_E2E_SCENARIO = 'matrix'
                    SHARPDEPTS_E2E_VSIX = $vsix; SHARPDEPTS_E2E_PROFILE = $profile
                    SHARPDEPTS_E2E_WORKSPACE = if ($case.kind -eq 'query') { $saved } else { $main }
                    SHARPDEPTS_E2E_REPORT_PATH = $reportPath; SHARPDEPTS_MATRIX_VSCODE_CASE = $case.kind
                    SHARPDEPTS_E2E_VSCODE_CACHE = $env:SHARPDEPTS_E2E_VSCODE_CACHE ?? (Join-Path $work 'vscode-download')
                    SHARPDEPTS_MATRIX_RUNTIME = $runtime; SHARPDEPTS_MATRIX_SDK_HOST = $dotnet
                    SHARPDEPTS_MATRIX_GENERATION = [string]$savedState.snapshot.generation
                }
                Use-Environment $settings {
                    $launch = {
                        if ($IsLinux) { $null = Invoke-Native 'xvfb-run' @('-a', $npm, 'run', 'test:e2e') $repo }
                        else { $null = Invoke-Native $npm @('run', 'test:e2e') $repo }
                    }
                    if ($case.kind -eq 'quick') {
                        Use-Environment @{ DOTNET_INSTALL_TOOL_SKIP_HOSTFXR = 'true' } {
                            Runtime-Only $runtime10 {
                                if ($systemTarDirectory) {
                                    Use-Environment @{ PATH = "$systemTarDirectory;$env:PATH" } {
                                        $null = Invoke-Native 'node' @('scripts/e2e.js') $repo
                                    }
                                } else { & $launch }
                            }
                        }
                    } else { & $launch }
                }
                Read-Json $reportPath
            }
            if ($systemTarDirectory) {
                $name = 'windows-auto-fetch-known-issue.json'
                $knownIssue = Join-Path $directory $name
                Copy-Item -LiteralPath (Join-Path $PSScriptRoot "matrix/$name") -Destination $knownIssue
                $results[$case.id].pathPrepend = $systemTarDirectory
                $results[$case.id].knownIssue = [ordered]@{ status = 'known-issue'; evidence = $name; sha256 = Hash $knownIssue }
            }
        }
    }
    if (-not $IsWindows) {
        Scenario 'sdk-symlink' {
            $linked = Join-Path $work 'linked-sdk/dotnet'
            $null = New-Item -ItemType Directory (Split-Path $linked)
            $null = New-Item -ItemType SymbolicLink -Path $linked -Target $dotnet
            $root = New-Fixture 'linked'
            Restore $root
            Use-Environment @{ DOTNET_HOST_PATH = $linked } { Semantic $root 'Fixture.csproj' '11.0.100' 'net10.0' $linked }
        }
    }
    Write-Json $receiptPath ([ordered]@{ schema = 'sharpdeps-060-scenarios/1'; candidate = $candidate
        artifacts = $hashes; scenarios = $results; controlledCounts = $counts; mode = $Mode })
    if ('fail' -in @($results.Values | ForEach-Object status)) { exit 1 }
} finally { Pop-Location }
