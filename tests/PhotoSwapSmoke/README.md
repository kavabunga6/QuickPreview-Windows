# Instant photo replacement regression

```powershell
dotnet run --project tests/PhotoSwapSmoke -c Release
```

Requires an interactive Windows desktop; run outside a restrictive sandbox.
Only original synthetic PNG/text/error fixtures are used. App Startup is detached,
so this test installs no keyboard hooks or tray icon, opens no Explorer window,
and changes no installed previewer or personal file.

The production decoder gate holds the next photo pending while composition-frame
observations verify that the previous photo and its filename remain visible.
Every frame during commit must be either the old coherent image/header pair or
the new pair, without a blank/loading frame, fade, slide, hide/show, or new HWND.
The pending filename must be identifiable without labeling the old image as new.

Checks also cover rapid superseding requests, error and text transitions, previous
zoom/pan state, cancellation on Hide, exact frozen pixels, and absence of animated
properties during initial open, replacement and reopening.
Synthetic-only screenshots and the JSON result remain in ignored `artifacts/`.
This correctness suite does not assert machine-dependent latency thresholds.
