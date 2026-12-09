[CmdletBinding()]
param()

$ErrorActionPreference = 'Stop'
$projectRoot = Split-Path -Parent $PSScriptRoot
$manifest = Join-Path $projectRoot 'native/image-worker-rust/Cargo.toml'
if (-not (Get-Command cargo -ErrorAction SilentlyContinue)) {
    throw 'Rust/Cargo was not found. Install an x64 Windows Rust toolchain, then retry.'
}
# Keep builds bounded on the same desktops used for previewing files.
cargo build --release --locked -j 1 --manifest-path $manifest
if ($LASTEXITCODE -ne 0) { throw "Rust worker build failed: $LASTEXITCODE" }
$executable = Join-Path $projectRoot 'native/image-worker-rust/target/release/quickpreview-image-worker.exe'
if (-not (Test-Path -LiteralPath $executable)) { throw 'Rust worker executable was not produced.' }
Get-Item -LiteralPath $executable | Select-Object FullName, Length
Get-FileHash -LiteralPath $executable -Algorithm SHA256
