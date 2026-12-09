# Adaptive image-navigation geometry and cancellation

```powershell
dotnet run --project tests/ImageNavigationSmoke -c Release
```

Requires an interactive Windows desktop; run outside a restrictive sandbox so
WPF can use its graphics process. Application Startup is detached: no tray,
keyboard hooks, Explorer windows or installed-preview changes are made. Only
the test's own WPF window is hidden by cleanup.

Original generated landscape, portrait, panorama and tiny PNGs exercise
production `UpdatePreviewFromExplorer`. Normal large photos accumulate a
comfortable frame across orientation changes; genuinely small and extreme-aspect
images use a compact frame without upscaling. Returning to a large photo restores
the retained frame. A manual resize is preserved for ordinary photos.

Each first requested-image frame must preserve the native HWND, fit its viewport,
retain original full-resolution pixels and preserve the previous window center
with work-area clamping. Tests also cover previous 100% zoom/pan, gated rapid
20ms ABA updates, stale completion, hide/show events and a fresh sizing session
after Hide. Synthetic-only WPF captures illustrate the main sizing cases.

JSON results and generated fixtures are local under ignored `artifacts/`.
No timing threshold is asserted; this verifies geometry and cancellation.
