# Release screenshots

Run from the repository root on Windows x64 with the .NET 6 SDK and WebView2 Runtime. Build the [Rust worker](../../native/image-worker-rust/README.md) first to use the same handlers as the installer.

```powershell
dotnet run --project tests/GithubScreenshots -c Release -p:Version=1.3.14
```

Set `Version` to the target release so the Settings window displays the correct assembly version.

[DemoFixtures.cs](DemoFixtures.cs) creates the documents, models, artwork, archive and folder in a fresh directory under the ignored build output. The generator accepts no input paths. It checks the source hashes after rendering, then copies the completed gallery and [manifest](../../assets/screenshots/manifest.json) into `assets/screenshots`. Unchanged output files are skipped.

The generator runs a hidden WPF instance with normal application startup disconnected. It uses the same preview preparation path as Explorer, stops before the window is presented and renders the WPF visual tree into a bitmap. It never captures the desktop, sends keys, activates a window or installs the global keyboard hook. The Settings example reads the current startup checkbox without changing it.

A hidden WPF composition control normally suspends browser painting. For PDF, Excel and 3D the generator enables just the embedded WebView2 controller, waits for content, captures that surface via `CapturePreviewAsync` and places it at the control's measured bounds. The browser uses a separate test profile. The WPF controller accessor is specific to the pinned SDK and must be checked when updating WebView2.

Before publishing, inspect both themes, the PDF toolbar, model framing, matching STEP source and folder selection. Check that the Settings version matches the target release. Windows accent colors, installed thumbnail providers, local time zone, DPI and WebView2 versions can change the pixels.
