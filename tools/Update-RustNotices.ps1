[CmdletBinding()]
param([string]$MetadataPath)

$ErrorActionPreference = 'Stop'
$projectRoot = Split-Path -Parent $PSScriptRoot
if ($MetadataPath) {
    $metadata = Get-Content -LiteralPath $MetadataPath -Raw | ConvertFrom-Json
} else {
    $json = cargo metadata --format-version 1 --locked --offline --manifest-path (Join-Path $projectRoot 'native/image-worker-rust/Cargo.toml')
    if ($LASTEXITCODE -ne 0) { throw 'Could not read the pinned Cargo dependency metadata.' }
    $metadata = $json | ConvertFrom-Json
}
$text = New-Object Text.StringBuilder
[void]$text.AppendLine("QuickPreview Rust worker third-party notices`nGenerated from Cargo.lock and unmodified crate source distributions.`n")
foreach ($package in $metadata.packages | Where-Object source | Sort-Object name,version) {
    $directory = Split-Path -Parent $package.manifest_path
    [void]$text.AppendLine("`n===== $($package.name) $($package.version) =====")
    [void]$text.AppendLine("License: $($package.license)`nSource: https://crates.io/crates/$($package.name)/$($package.version)")
    if ($package.repository) { [void]$text.AppendLine("Repository: $($package.repository)") }
    if ($package.authors.Count) { [void]$text.AppendLine("Authors: $($package.authors -join '; ')") }
    $files = @(Get-ChildItem -LiteralPath $directory -File | Where-Object { $_.Name -match '^(LICENSE|LICENCE|COPYING|COPYRIGHT|NOTICE)' })
    $licenseDirectory = Join-Path $directory 'LICENSES'
    if (Test-Path -LiteralPath $licenseDirectory) { $files += @(Get-ChildItem -LiteralPath $licenseDirectory -File -Recurse) }
    if ($files.Count -eq 0) {
        # These crates omit standalone license files in their crates.io package.
        # Their package declarations permit Apache-2.0; its complete text is
        # included elsewhere in this bundle. Retain the shipped source notice.
        if ($package.name -notin @('lzma-rust','zune-core','zune-inflate','zune-jpeg')) {
            throw "Missing license text for $($package.name); review its source distribution."
        }
        [void]$text.AppendLine('Distributed under Apache-2.0. Complete Apache-2.0 text is included in this bundle.')
        [void]$text.AppendLine(((Get-Content -LiteralPath (Join-Path $directory 'src/lib.rs') -TotalCount 20) -join "`n"))
    }
    foreach ($file in $files | Sort-Object FullName -Unique) {
        [void]$text.AppendLine("`n--- $($file.Name) ---")
        [void]$text.AppendLine([IO.File]::ReadAllText($file.FullName))
    }
}
$destination = Join-Path $projectRoot 'assets/licenses/RustWorker-NOTICES.txt'
[IO.File]::WriteAllText($destination, $text.ToString(), (New-Object Text.UTF8Encoding($false)))
Get-Item -LiteralPath $destination | Select-Object Name,Length
