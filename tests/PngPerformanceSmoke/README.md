# PNG first-frame performance

```powershell
dotnet run --project tests/PngPerformanceSmoke/PngPerformanceSmoke.csproj -c Release -- baseline
# Repeat after a production change:
dotnet run --project tests/PngPerformanceSmoke/PngPerformanceSmoke.csproj -c Release -- after
```

The harness creates original screenshot-like 302×380 and 1920×1080 PNGs, measures filesystem metadata, native image decode and the first visible WPF frame, and writes samples plus first-request/repeated-median timings to `artifacts/<label>.json`. Timings intentionally have no machine-dependent pass/fail threshold. These are first/repeated requests inside the harness, not claims about a cold OS file cache.

Checks preserve original resolution and source bytes, frozen decode results, cancellation, oversize metadata rejection and absence of an intermediate blank/loading frame. App startup is detached so no global hook or autostart registry mutation occurs. Use `--iterations 3` (minimum 2) for a shorter diagnostic run.

The contained-worker regression verifies that no decode output is produced before the parent start marker, EOF and an incorrect marker reject startup, and the correct marker is sent only after assigning the actual production resource job. The successful child must produce a valid 302×380 PNG result.
