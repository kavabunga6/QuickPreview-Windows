# Contained PNG worker comparison

This is an experimental headless comparison of the packaged C# image worker
and a separate Rust image worker. Both decode the same original synthetic
PNGs through Windows WIC and return the production bounded pixel protocol.
No application startup, global keyboard hook, autostart setting, installed
binary modification or personal image is involved.

Build the Rust worker in release mode first, then run:

    dotnet run --project tests/ImageWorkerComparison/ImageWorkerComparison.csproj -c Release -- --baseline "$env:LOCALAPPDATA\Programs\QuickPreview\QuickPreview.exe" --rust ".\native\image-worker-rust\target\release\quickpreview-image-worker.exe" --runs 9 --out ".\artifacts\image-worker-comparison"

Use the actual packaged QuickPreview.exe from 1.3.12, not the small
framework-dependent apphost in a test output directory. Output includes
comparison.json, comparison.md and the generated PNG fixture files.
Intermediate pixel files are removed from the verified own sessions root
after each sample. --runs 2 is a short smoke; the default is nine samples
per implementation per fixture. --skip-guards is only for timing repeats
after a full correctness run has already passed.

## What is compared

- Four exact input generators are retained from PngPerformanceSmoke:
  screenshot-like 302×380 and 1920×1080, a detailed 1920×1080 PNG around
  2.7 MB, and a compressible 4000×3000 PNG with transparency.
- Each sample starts a fresh process. There is no application image cache.
  AB/BA ordering alternates per repeat and starting order alternates per
  fixture, preventing one implementation from always running first.
  --start-with rust reverses the initial pair for a confirmation run.
- Common parent bitmap-reader, JSON/file-reader and thread-pool paths are
  primed without starting either worker before measured launches.
- The production resource job is used through reflection, not a looser test
  imitation: one active process, below-normal priority, 1 GiB memory,
  25% system CPU ceiling, kill-on-close and the parent start marker. Both
  implementations have the same 20-second timeout.
- Worker time runs from before Process.Start to observed exit. Pixels-ready
  time additionally includes reading the child result and creating/freezing
  the bitmap through the production parent reader. Directory creation,
  validation hashing and cleanup are outside this interval.
- Every timed successful result must have the expected dimensions/alpha and
  exactly the same raw transport SHA-256 across both implementations.
  Source input SHA-256 must remain unchanged.

The first request is reported separately from the median/p95 of later
requests. Fixture generation necessarily warms input data and WIC modules;
there is **no claim of a cold OS file cache**. This measures two complete
implementations, including C#/WPF stream wrappers versus direct Rust/WIC
bindings; it does not isolate a language-only speedup. It also does not
measure an actually displayed application frame.

## Resource metrics

GetProcessTimes records child user/kernel CPU milliseconds over the
whole process lifetime. QueryProcessCycleTime records cycles as well,
because Windows CPU accounting can round a very short process to zero
milliseconds. Raw per-sample values and means remain in the report.
Average machine CPU percentage is normalized by logical processor count;
CPU time per image is usually the more useful comparison.

The primary memory metric is continuously tracked job
PeakProcessMemoryUsed: **peak private committed memory, not RSS**.
The resource job remains open until the counter is read. Supplemental
GetProcessMemoryInfo peak working-set counters are sampled every 2 ms and
after exit. When PostExitPeakAvailable is false, this supplemental RSS
observation may be a lower bound, especially for a very fast worker; no
available samples are summarized as null, not as zero consumed memory.

With nine runs, only eight warm observations remain, so nearest-rank p95
equals the largest warm observation. These bounded local results are not a
population latency guarantee. Run benchmarks alone, without other worker
tests, builds or GPU/window integration tests at the same time.

## Correctness and containment

After timed samples, guard checks cover the actual pre-decode start barrier,
EOF/incorrect marker, cancellation/kill-on-close, malformed PNG and a 400 MP
header rejected before output. Palette alpha, 16-bit grayscale, all eight
PNG eXIf orientations with known corner colors, 24 MP downsampling and a
1×32768 thin image are compared through the same parent reader. No timed
result can silently use the old PNG re-encode transport or bypass the raw
limits. Kill-on-close is tested while the child is blocked before its
marker, so a very fast successful decode cannot race the assertion.

Primary API documentation:

- [Job extended limits and continuously tracked memory peaks](https://learn.microsoft.com/en-us/windows/win32/api/winnt/ns-winnt-jobobject_extended_limit_information)
- [Process private commit and peak working-set counters](https://learn.microsoft.com/en-us/windows/win32/api/psapi/ns-psapi-process_memory_counters_ex)
