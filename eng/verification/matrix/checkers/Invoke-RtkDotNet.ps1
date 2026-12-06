[CmdletBinding()]
param(
    [Parameter(Mandatory)]
    [ValidateSet('build', 'test', 'format')]
    [string] $Action,

    [Parameter(ValueFromRemainingArguments)]
    [string[]] $Arguments = @(),

    [switch] $Raw
)

$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $false
$env:RTK_TELEMETRY_DISABLED = '1'

if ($Raw) {
    & dotnet $Action @Arguments
    exit $LASTEXITCODE
}

if (-not $env:CLAUDE_CONFIG_DIR) {
    $env:CLAUDE_CONFIG_DIR = Join-Path $env:USERPROFILE '.claude'
}

$rtkCommand = Get-Command rtk -ErrorAction SilentlyContinue
$rtkPath = $rtkCommand.Source
if (-not $rtkPath) {
    $standardPath = Join-Path $env:LOCALAPPDATA 'Programs\rtk\bin\rtk.exe'
    if (Test-Path -LiteralPath $standardPath -PathType Leaf) {
        $rtkPath = $standardPath
    }
}

$program = 'dotnet'
$commandArguments = @($Action) + $Arguments
if ($Action -eq 'format' -and $Arguments -notcontains '--verify-no-changes') {
    $commandArguments += '--verify-no-changes'
}
if ($rtkPath) {
    # RTK 1.0.1's dotnet filters misreport source locations and skipped-test counts.
    $program = $rtkPath
    $commandArguments = @('bypass', 'dotnet') + $commandArguments
}
else {
    Write-Warning 'RTK is unavailable; running dotnet with the same local output filtering.'
}

$logDirectory = Join-Path $env:LOCALAPPDATA 'rtk\dotnet-logs'
$null = New-Item -ItemType Directory -Path $logDirectory -Force
$logName = '{0}-{1}-{2}.log' -f (Get-Date -Format 'yyyyMMdd-HHmmss'), $Action, [guid]::NewGuid().ToString('N')
$logPath = Join-Path $logDirectory $logName
$pendingPath = "$logPath.pending"
$writer = [System.IO.StreamWriter]::new($pendingPath, $false, [System.Text.UTF8Encoding]::new($false))
try {
    $output = @(& $program @commandArguments 2>&1 | ForEach-Object {
        $line = $_.ToString()
        $writer.WriteLine($line)
        $line
    })
    $exitCode = $LASTEXITCODE
}
finally {
    $writer.Dispose()
}
Move-Item -LiteralPath $pendingPath -Destination $logPath

$noisePattern = '^\s*(?:Determining projects to restore\.\.\.|All projects are up-to-date for restore\.|Test run for .+ \(\.NETCoreApp,Version=.+\)|A total of \d+ test files matched the specified pattern\.|Starting test execution, please wait\.\.\.|VSTest version .+)\s*$'
$seenDiagnostics = [System.Collections.Generic.HashSet[string]]::new([System.StringComparer]::Ordinal)
$compact = @(foreach ($line in $output) {
    if ([string]::IsNullOrWhiteSpace($line) -or $line -match $noisePattern -or
        $line -match '^\s{2,}\S.* -> .+\.(?:dll|exe)\s*$') {
        continue
    }
    if ($line -match '^\s*.+:\s*(?:warning|error)\s+[A-Z]+\d+\s*:' -and
        -not $seenDiagnostics.Add($line)) {
        continue
    }
    $line
})

$hint = "[full output: $logPath]"
$rawText = $output -join [Environment]::NewLine
$compactText = (@($compact) + $hint) -join [Environment]::NewLine
if ($compact.Count -gt 0 -and $compactText.Length -lt $rawText.Length) {
    $compact
    $hint
}
else {
    $output
}

Get-ChildItem -LiteralPath $logDirectory -Filter '*.log' -File |
    Sort-Object LastWriteTime -Descending |
    Select-Object -Skip 20 |
    ForEach-Object {
        Remove-Item -LiteralPath $_.FullName -ErrorAction Continue
    }

if ($exitCode -ne 0 -and $output.Count -eq 0) {
    Write-Warning "dotnet $Action exited with code $exitCode without diagnostics."
}

exit $exitCode
