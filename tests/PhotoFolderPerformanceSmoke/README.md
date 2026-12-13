# Read-only photo folder timing

The comparison also accepts `--dwell-ms 30` (rapid browsing) or `--dwell-ms 450`
(a pause after each ready frame, allowing bounded idle prefetch). Apply the same
value and file count to both implementations. Test-only 50 ms telemetry reports
host/observed-worker CPU and sampled working sets; it matches the supplied
worker's exact path. Use a uniquely named worker copy. RSS sampling can miss
short peaks; host CPU includes monitor cost. Explorer CPU covers its entire
process, including other windows.

In Explorer mode, COM SelectItem drives the owned window. If the tested App has
the passive-arrow callback, the harness invokes that same callback after selection;
actual WinEvents are separately counted. This models the app's arrow-wake path,
without SendInput or a global keyboard hook. Physical keyboard/hook dispatch and
monitor scanout are excluded. It is not a hardware-key-to-screen measurement.

```powershell
dotnet run --project tests/PhotoFolderPerformanceSmoke -c Release -- --folder <local-folder> --backend rust --count 16 --service-count 4 --out artifacts/photo-folder-rust
dotnet run --project tests/PhotoFolderPerformanceSmoke -c Release -- --folder <same-folder> --backend off --count 16 --service-count 4 --out artifacts/photo-folder-managed
# Measure native Explorer selection -> App notification/poll -> preview frame:
dotnet run --project tests/PhotoFolderPerformanceSmoke -c Release -- --folder <local-folder> --backend rust --explorer --count 16 --service-count 4 --out artifacts/photo-explorer-rust
```

Windows interactive desktop required. Run outside a restrictive sandbox so WPF
can use its graphics process. No application Startup/hooks/tray are installed,
and the installed app is untouched. Only the test's own preview window is closed.

The harness reads the first N ordinary raster files in filename order without
changing, copying or exporting photos. It records no filenames, folder paths,
screenshots or source pixel values in its report. Reports live under ignored
`artifacts/` and must remain local when used on personal files.

It measures first opening, then actual `UpdatePreviewFromExplorer` calls in one
visible production MainWindow. Timing ends at the first composition callback
with the requested header, visible image view, a new bitmap identity and actual
pixels. Image-source assignment, header frame, dispatcher heartbeat gaps, host
CPU/allocations/GC counts are separate diagnostics. This measures the WPF frame
proxy; it excludes native Explorer key/selection/polling latency and physical
display scanout.

`--explorer` opens a separate Explorer for the supplied directory and only accepts
a HWND absent from the pre-launch inventory. Existing HWNDs are skipped before
folder matching, including any user window already displaying the same folder.
It changes no folder view/sort settings and closes only its exclusively owned
window. If Windows reuses an existing window or refuses foreground, the test
fails explicitly without adopting or closing it.

This mode invokes production `App.TogglePreview` for opening, wires production
visibility/origin handlers, and recreates the production 120 ms and wake timers.
A native WinEvent hook is restricted to that Explorer process/thread and its
callback filters the owned root HWND before forwarding to the production
selection callback. COM `SelectItem` triggers actual Explorer notifications;
no direct preview update/poll calls or keyboard injection are used for changes.
Each visible frame verifies Explorer retains foreground, the preview stays above
it outside the permanent topmost band, and the production origin matches the
owned window. Event counts and first-event latency are recorded per selection.

Independent service timings clear the image cache before each call and use the
selected real backend. A→B→A is also tested with the production worker gate held:
cached pixels must return with no decoder. Source hashes and modification times
are checked before/after. Hashing warms the input filesystem; this is not a cold
OS-cache benchmark. Ordinary raster source dimensions and EXIF are preserved by
the production handlers within their existing output budgets.
