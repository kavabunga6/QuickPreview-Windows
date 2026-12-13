# Full-pixel quality before/after scheduling and cache optimizations

```powershell
$env:QUICKPREVIEW_RUST_WORKER = (Resolve-Path native/image-worker-rust/target/release/quickpreview-image-worker.exe).Path
dotnet run --project tests/ImageQualitySmoke -c Release -- --baseline-worker <1.3.13-worker-exe>
```

Append `--pixels-only` for the background test. It checks the shared-memory
JPEG path and re-reads all pixels after cache eviction and finalization without
starting the WPF window or interacting with Explorer.

The explicit baseline must be a separate executable path. The suite records
the actual baseline and candidate worker hashes, then independently decodes
generated detailed 12-MP JPEGs with all eight EXIF orientations and a transparent
PNG through the production bridge/cache. Full BGRA hashes and dimensions must
match exactly. The baseline worker may use file transport.

In the interactive mode, the real WPF window must retain full source pixels in its first image frame.
100% zoom is immediate, uses the same full bitmap and preserves real pan detail.
Rapid changes keep the final oriented full image. A held production gate proves
that repeated frozen pixels return without another decoder. Every source stamp
and hash is checked after the run. Only original generated fixtures are used.

App Startup is detached: no global hooks/tray, Explorer window, installed app or
personal photo is changed. Results and a generated-only screenshot remain in
ignored `artifacts/`. Run this correctness suite separately from benchmarks.
