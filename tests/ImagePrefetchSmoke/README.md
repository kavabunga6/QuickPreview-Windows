# Idle image prefetch regression

```powershell
dotnet run --project tests/ImagePrefetchSmoke -c Release
```

Append `--policy-only` to test timing, direction changes, joining a pending
decode and cancellation without a desktop, window or worker.

The full suite requires the built Rust worker and an interactive Windows desktop. Application
Startup is detached: no global keyboard hooks, tray icon or Explorer window is
created. Only newly generated synthetic JPEG files are used and checked unchanged.

After two consistent moves, steady navigation (at least 300 ms between
requests) allows a 16 ms pause after preparation. Rapid repeats below 250 ms
still require 250 ms of quiet. The predicted decode keeps full-resolution
pixels and its original deadline when selected. Uncached sources above 8 MiB
are skipped before starting a worker; already cached large images remain usable.

The test verifies foreground cancellation and admission, a busy decoder gate that
speculation must skip, conservative learning from two matching moves, one idle
prefetch without changing displayed pixels/header/selection, current/previous/next
cache eviction, a prefetched hit while the gate is held, no chain of idle work,
new-selection/Hide cancellation and asynchronous errors. UNC prediction is rejected
before filesystem access. An 8 MiB + 1 byte invalid JPEG with a deliberately
unlaunchable test-worker path proves the source budget is checked before process
startup, even with a free gate. No personal files or installed app are modified.

The JSON report remains under ignored `artifacts/`. These are correctness checks;
they do not impose machine-dependent latency or CPU thresholds. The separate
photo-folder benchmark compares foreground latency, whole-Explorer CPU and sampled
memory for the baseline and candidate.
