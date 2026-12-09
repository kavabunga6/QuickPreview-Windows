[CmdletBinding()]
param([string]$OutputDirectory = 'artifacts/QuickPreview-Debug')

$ErrorActionPreference = 'Stop'
$projectRoot = Split-Path -Parent $PSScriptRoot
$worker = Join-Path $projectRoot 'native/image-worker-rust/target/release/quickpreview-image-worker.exe'
if (-not (Test-Path -LiteralPath $worker)) {
    & (Join-Path $PSScriptRoot 'Build-RustWorker.ps1')
}
$destination = if ([IO.Path]::IsPathRooted($OutputDirectory)) {
    [IO.Path]::GetFullPath($OutputDirectory)
} else {
    [IO.Path]::GetFullPath((Join-Path $projectRoot $OutputDirectory))
}
# Keep DEBUG diagnostics and symbols, with the same optimized managed code and
# release native worker as ordinary previewing. No installer/settings changes.
dotnet publish (Join-Path $projectRoot 'QuickPreview.csproj') -c Debug -r win-x64 `
    --self-contained true -p:Optimize=true -p:PublishSingleFile=true `
    -p:IncludeNativeLibrariesForSelfExtract=true -p:EnableCompressionInSingleFile=false `
    -p:DebugType=portable -o $destination
if ($LASTEXITCODE -ne 0) { throw "Debug publish failed: $LASTEXITCODE" }
foreach ($required in 'QuickPreview.exe','QuickPreview.ImageWorker.exe','WebView2Loader.dll') {
    if (-not (Test-Path -LiteralPath (Join-Path $destination $required))) {
        throw "Debug build is missing $required"
    }
}
Get-Item -LiteralPath (Join-Path $destination 'QuickPreview.exe') | Select-Object FullName,Length
