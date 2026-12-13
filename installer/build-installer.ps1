[CmdletBinding()]
param([switch]$SkipRust)

$ErrorActionPreference = 'Stop'

$projectDirectory = Split-Path -Parent $PSScriptRoot
$payloadDirectory = Join-Path $PSScriptRoot 'payload'
$artifactsDirectory = Join-Path $projectDirectory 'artifacts'
$innoScript = Join-Path $PSScriptRoot 'QuickPreview.iss'
$projectFile = Join-Path $projectDirectory 'QuickPreview.csproj'
$version = ([xml](Get-Content -LiteralPath $projectFile -Raw)).Project.PropertyGroup.Version
if ((Get-Content -LiteralPath $innoScript) -notcontains ('#define MyAppVersion "' + $version + '"')) {
    throw "Installer version must match QuickPreview.csproj ($version)."
}

$innoCompilerCandidates = @(
    (Join-Path $env:LOCALAPPDATA 'Programs\Inno Setup 6\ISCC.exe'),
    (Join-Path ${env:ProgramFiles(x86)} 'Inno Setup 6\ISCC.exe'),
    (Join-Path $env:ProgramFiles 'Inno Setup 6\ISCC.exe')
)
$innoCompiler = $innoCompilerCandidates | Where-Object { Test-Path -LiteralPath $_ } | Select-Object -First 1

if (-not $innoCompiler) {
    throw 'Inno Setup 6 was not found. Install package JRSoftware.InnoSetup first.'
}

New-Item -ItemType Directory -Path $artifactsDirectory -Force | Out-Null

if (-not $SkipRust) {
    & (Join-Path $projectDirectory 'tools/Build-RustWorker.ps1')
}
# Publish from an empty generated directory so old diagnostics, symbols or
# dependencies cannot leak into a later installer.
$resolvedProject = [IO.Path]::GetFullPath($projectDirectory)
$resolvedPayload = [IO.Path]::GetFullPath($payloadDirectory)
if ($resolvedPayload -ne [IO.Path]::GetFullPath((Join-Path $resolvedProject 'installer/payload')) -or
    -not $resolvedPayload.StartsWith($resolvedProject + [IO.Path]::DirectorySeparatorChar, [StringComparison]::OrdinalIgnoreCase)) {
    throw 'Refusing to clean an unexpected payload directory.'
}
if (Test-Path -LiteralPath $resolvedPayload) {
    if ((Get-Item -LiteralPath $resolvedPayload).Attributes -band [IO.FileAttributes]::ReparsePoint) {
        throw 'Refusing to clean a redirected payload directory.'
    }
    Remove-Item -LiteralPath $resolvedPayload -Recurse -Force
}
New-Item -ItemType Directory -Path $resolvedPayload -Force | Out-Null
$nativeWorker = Join-Path $payloadDirectory 'QuickPreview.ImageWorker.exe'
$rustProperty = if ($SkipRust) { '-p:RustWorkerPath=disabled' } else {
    '-p:RustWorkerPath=' + (Join-Path $projectDirectory 'native/image-worker-rust/target/release/quickpreview-image-worker.exe')
}

# Each preview starts a disposable decoder. Avoid decompressing the managed
# bundle on every request; Inno Setup still compresses the download below.
dotnet publish $projectFile `
    -c Release `
    -r win-x64 `
    --self-contained true `
    -p:PublishSingleFile=true `
    -p:IncludeNativeLibrariesForSelfExtract=true `
    -p:EnableCompressionInSingleFile=false `
    -p:DebugType=None `
    $rustProperty `
    -o $payloadDirectory

if ($LASTEXITCODE -ne 0) {
    throw "dotnet publish failed with exit code $LASTEXITCODE."
}

$application = Get-Item -LiteralPath (Join-Path $payloadDirectory 'QuickPreview.exe')
if (($application.VersionInfo.ProductVersion -split '\+')[0] -ne $version) {
    throw "Published application version does not match $version."
}
$loaderPath = Join-Path $payloadDirectory 'WebView2Loader.dll'
if (-not (Test-Path -LiteralPath $loaderPath)) {
    throw 'Publish payload is missing WebView2Loader.dll; PDF preview would fail after installation.'
}
if (-not $SkipRust -and -not (Test-Path -LiteralPath $nativeWorker)) {
    throw 'Publish payload is missing QuickPreview.ImageWorker.exe.'
}

foreach ($requiredAsset in @('assets\model-viewer\viewer.html', 'assets\model-viewer\viewer.js',
        'assets\model-viewer\vendor\o3dv.min.js', 'assets\model-viewer\vendor\occt\occt-import-js.wasm',
        'assets\video-viewer\player.html',
        'assets\spreadsheet-viewer\viewer.html', 'assets\spreadsheet-viewer\viewer.js',
        'assets\spreadsheet-viewer\viewer.css', 'assets\licenses\ExcelDataReader-LICENSE.txt',
        'assets\licenses\ExcelNumberFormat-LICENSE.txt',
        'assets\licenses\RustWorker-NOTICES.txt',
        'SUPPORTED_FORMATS.md', 'THIRD-PARTY-NOTICES.md')) {
    if (-not (Test-Path -LiteralPath (Join-Path $payloadDirectory $requiredAsset))) {
        throw "Publish payload is missing required preview asset: $requiredAsset"
    }
}

& $innoCompiler $innoScript
if ($LASTEXITCODE -ne 0) {
    throw "Inno Setup failed with exit code $LASTEXITCODE."
}

$installerPath = Join-Path $artifactsDirectory 'QuickPreview-Setup.exe'
if (-not (Test-Path -LiteralPath $installerPath)) {
    throw 'Inno Setup did not create QuickPreview-Setup.exe.'
}

Get-Item -LiteralPath $installerPath | Select-Object FullName, Length, LastWriteTime
