# Debug preview timing regression

Run outside the restricted sandbox on an interactive Windows desktop:

```powershell
dotnet run --project tests/DebugTimingSmoke -c Debug
dotnet run --project tests/DebugTimingSmoke -c Release -- --expect-release
```

The harness detaches application Startup and uses only its own synthetic PNG
fixtures. It installs no keyboard/Explorer hooks or tray icon and does not change
the installed previewer. It checks prepared/frame timing values, canceled rapid
updates, error labeling, hiding a pending request, and the asynchronous local
JSONL log. A separate Release run verifies that there are no diagnostic UI
objects, logger/entry types, session/timer fields or Explorer timing state.
Remaining conditional entry points must be empty stubs, and no debug log is
written.

Actual WPF rendering is checked in light/dark themes at 520/1000 widths and
100%/125% timing-text sizes. Geometry checks verify full label containment and
an input-transparent overlay. Synthetic-only screenshots and test reports go
to ignored `artifacts/`; the app's test-local log is in its ignored bin output.

The frame counter measures the WPF composition callback, not physical display
scanout. No machine-dependent latency threshold is asserted.
