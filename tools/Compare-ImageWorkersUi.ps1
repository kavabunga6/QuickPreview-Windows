[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)][string]$BaselineExe,
    [Parameter(Mandatory = $true)][string]$RustExe,
    [ValidateRange(2, 15)][int]$Iterations = 3,
    [string]$OutputDirectory = 'artifacts/image-worker-comparison-ui'
)

$ErrorActionPreference = 'Stop'
$projectRoot = Split-Path -Parent $PSScriptRoot
$baselinePath = (Resolve-Path -LiteralPath $BaselineExe).Path
$rustPath = (Resolve-Path -LiteralPath $RustExe).Path
$outputRoot = [IO.Path]::GetFullPath((Join-Path $projectRoot $OutputDirectory))
New-Item -ItemType Directory -Path $outputRoot -Force | Out-Null
$sessionId = [Guid]::NewGuid().ToString('N')
$testProject = Join-Path $projectRoot 'tests/PngPerformanceSmoke/PngPerformanceSmoke.csproj'
dotnet build $testProject -c Release -v minimal
if ($LASTEXITCODE -ne 0) { throw 'Could not build the unchanged UI harness.' }

$testDirectory = Join-Path $projectRoot 'tests/PngPerformanceSmoke/bin/Release/net6.0-windows10.0.17763.0'
$workerTarget = Join-Path $testDirectory 'QuickPreview.exe'
$harness = Join-Path $testDirectory 'PngPerformanceSmoke.dll'
$backupPath = Join-Path $outputRoot ("original-apphost-$sessionId.exe")
Copy-Item -LiteralPath $workerTarget -Destination $backupPath
$manifest = @()
$previousWorker = $env:QUICKPREVIEW_RUST_WORKER

try {
    # ABBA balances order. Both variants use the current identical WPF host;
    # only the production backend selection changes.
    Copy-Item -LiteralPath $baselinePath -Destination $workerTarget -Force
    foreach ($variant in @(
        @{ Name = 'csharp-a'; Path = $baselinePath; Selection = 'off' },
        @{ Name = 'rust-a'; Path = $rustPath; Selection = $rustPath },
        @{ Name = 'rust-b'; Path = $rustPath; Selection = $rustPath },
        @{ Name = 'csharp-b'; Path = $baselinePath; Selection = 'off' }
    )) {
        $label = $variant.Name + '-' + $sessionId
        $env:QUICKPREVIEW_RUST_WORKER = $variant.Selection
        $logPath = Join-Path $outputRoot ($variant.Name + '.log')
        $started = [DateTime]::UtcNow
        dotnet $harness $label --cache-miss --iterations $Iterations *> $logPath
        if ($LASTEXITCODE -ne 0) {
            Get-Content -LiteralPath $logPath -Tail 30
            throw "UI comparison failed for $($variant.Name)."
        }
        $sourceReport = Join-Path $projectRoot ("tests/PngPerformanceSmoke/artifacts/$label.json")
        $reportPath = Join-Path $outputRoot ($variant.Name + '.json')
        Copy-Item -LiteralPath $sourceReport -Destination $reportPath -Force
        $manifest += [PSCustomObject]@{
            Variant = $variant.Name
            Worker = $variant.Path
            WorkerSha256 = (Get-FileHash -LiteralPath $variant.Path -Algorithm SHA256).Hash
            StartedUtc = $started.ToString('o')
            Report = $reportPath
            Cache = 'cleared before every UI request and decode sample'
        }
        Write-Output "PASS: $($variant.Name); report=$reportPath"
    }
}
finally {
    $env:QUICKPREVIEW_RUST_WORKER = $previousWorker
    Copy-Item -LiteralPath $backupPath -Destination $workerTarget -Force
    $manifest | ConvertTo-Json -Depth 4 | Set-Content -LiteralPath (Join-Path $outputRoot 'manifest.json') -Encoding UTF8
}

Write-Output 'Same WPF host, same PNG fixtures, same resource job; C# baseline versus the production Rust bridge.'
Write-Output 'First-frame metrics include the common WPF UI; they do not represent cold OS file-cache measurements.'
