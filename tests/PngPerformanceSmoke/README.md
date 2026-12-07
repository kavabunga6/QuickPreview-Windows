# PNG first-frame performance

```powershell
dotnet run --project tests/PngPerformanceSmoke/PngPerformanceSmoke.csproj -c Release -- baseline
# Repeat after a production change:
dotnet run --project tests/PngPerformanceSmoke/PngPerformanceSmoke.csproj -c Release -- after
# Measure opening misses independently of the production image cache:
dotnet run --project tests/PngPerformanceSmoke/PngPerformanceSmoke.csproj -c Release -- after-miss --cache-miss
```

The harness creates original screenshot-like 302×380 and 1920×1080 PNGs, a detailed 1920×1080 PNG of approximately 2.7 MB, and a compressible 12 MP PNG. The two larger fixtures contain known opaque, partially transparent and transparent pixels. It measures filesystem metadata, native image decode and the first visible WPF frame, and writes samples plus first-request/repeated-median timings to `artifacts/<label>.json`. Timings intentionally have no machine-dependent pass/fail threshold. These are first/repeated requests inside the harness, not claims about a cold OS file cache.

Checks preserve original resolution, source bytes, pixel color/alpha, frozen decode results, cancellation, oversize metadata rejection, recovery after corrupt PNG input and absence of an intermediate blank/loading frame. App startup is detached so no global hook or autostart registry mutation occurs. Use `--iterations 3` (minimum 2) for a shorter diagnostic run.

The contained-worker regression verifies that no decode output is produced before the parent start marker, EOF and an incorrect marker reject startup, and the correct marker is sent only after assigning the actual production resource job. The successful child must return a valid frozen 302×380 bitmap through the production bounded pixel-transport reader, without recompressing a PNG intermediate.

The Decode component always clears an available production image cache before each sample. By default, first-visible-frame repeats use the production cache policy; `--cache-miss` clears it before every UI request as well. The report records this distinction. Only the test harness uses the reflective clear hook; no user cache setting or installed process is changed.

Additional correctness cases cover indexed transparency, 16-bit grayscale and PNG eXIf orientation. The pixel reader must reject malformed signatures, oversized dimensions, truncated/trailing data and invalid DPI before accepting child output.

End-to-end cache checks use the actual native-image service: A → B → A must return the same frozen bitmap while the decoder gate is deliberately occupied; C must evict the least-recently-used entry. Replacing the same source file must change both the bitmap identity and actual pixels. Cached sources remain unlocked, and canceled lookups cannot deliver cached content. `CacheMeasurements` reports cached service-call timings separately from uncached Decode and UI first-frame measurements.
