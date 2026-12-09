Real WPF mixed-content rapid-update smoke, without an Explorer window. Reuses
RapidSelectionSmoke's generated fixtures and semantic/pixel/framing assertions;
does not edit or call its Explorer fixture or keyboard navigation. Establishes a
visible archive preview, then calls the production UpdatePreviewFromExplorer at
20 ms spacing across PDF/archive/STEP/STL/3MF/OBJ. Checks latest content, actual
transformed model geometry/framing/pixels, stale callbacks, visibility, HWND and
window bounds. Explorer focus and stacking are outside this test's scope.

```powershell
$env:QUICKPREVIEW_RUST_WORKER = (Resolve-Path native/image-worker-rust/target/release/quickpreview-image-worker.exe).Path
dotnet run --project tests/RustMixedUiSmoke -c Release -- artifacts/rust-mixed-ui
```
