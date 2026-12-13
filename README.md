# QuickPreview for Windows

[![Latest release](https://img.shields.io/github/v/release/kavabunga6/QuickPreview-Windows?display_name=tag&sort=semver)](https://github.com/kavabunga6/QuickPreview-Windows/releases/latest)
[![Windows](https://img.shields.io/badge/Windows-10%20%7C%2011-0078D4?logo=windows)](https://github.com/kavabunga6/QuickPreview-Windows/releases/latest)
[![License: MIT](https://img.shields.io/badge/License-MIT-yellow.svg)](LICENSE)

Select a file or folder in File Explorer or on the desktop and press <kbd>Space</kbd>. QuickPreview opens a local preview, much like Quick Look on macOS. Use the arrow keys to browse, then press <kbd>Space</kbd> again to close.

**[Download QuickPreview-Setup.exe](https://github.com/kavabunga6/QuickPreview-Windows/releases/latest/download/QuickPreview-Setup.exe)** · [Latest release](https://github.com/kavabunga6/QuickPreview-Windows/releases/latest) · [Changelog](CHANGELOG.md)

<p align="center">
  <a href="assets/screenshots/3d-model.png"><img src="assets/screenshots/3d-model.png" width="900" alt="An STL turbine in the QuickPreview 3D viewer" /></a>
</p>

## Getting started

Run the installer on **Windows 10 or 11 (x64)**. It installs for your account, adds a Start menu shortcut and registers an uninstaller in Windows Settings. You do not need administrator rights or a separate .NET installation.

QuickPreview runs in the system tray. Double-click its icon to configure startup at sign-in. The interface is in Russian and follows the Windows light or dark theme.

- **Browse** with the arrow keys. The preview follows Explorer’s selection, including its sort order and icon grid. Closing the originating Explorer tab or window closes the preview.
- **Search, refresh or pin** from the title bar. Pinning keeps the current file on screen while you change the selection in Explorer.
- **Switch between Visual and Text** using the icons beside Close. The switch stays visible and is disabled for files without a second view. Switching to source text and back preserves the loaded 3D model and camera.
- **Open** the displayed file in its default app or **Show in folder** from the bottom bar. In a folder preview, select a file and choose **Preview** or double-click it. **Back** returns to the same row.
- **Compare photos** by selecting two supported images and pressing <kbd>Space</kbd>. Zoom and pan move both together. In side-by-side mode, Open and Copy act on image A. Switch to B to target the second file.

## What you can preview

| Files | Preview |
| --- | --- |
| Photos, RAW, design files and SVG | EXIF orientation, wheel zoom, drag to pan and fit to window |
| WebM | Local playback in WebView2 with pause, seeking and volume. Tested with VP8/Vorbis and VP9/Opus |
| Other audio and video | Playback, seeking, volume and available cover art. Supported codecs depend on Windows |
| PDF | Interactive reader with search and zoom. Windows can render individual pages if WebView2 is unavailable |
| XLSX, XLS, ODS, CSV and TSV | Tables with sheet selection, merged cells and basic formatting where available |
| Word, PowerPoint, OpenDocument, email and EPUB | Extracted text. Legacy DOC and PPT depend on installed Windows search filters |
| ZIP, 7z, RAR, TAR and compressed TAR | Up to 1,000 entries with paths, sizes and dates, without extracting files |
| Folders | Up to 4,096 top-level entries. In-place previews skip subfolders, shortcuts and reparse points |
| Source code, logs, Markdown, YAML, JSON and XML | Searchable text and formatting for valid JSON and XML |
| STEP, STL, OBJ, 3MF, IGES, glTF and other 3D formats | Local 3D viewer with orbit, zoom, fit and optional edges |
| DWG and DXF | Supported 2D model-space geometry |
| SQLite, EVTX, PCAP, ISO, PE, certificates and fonts | Tables, events, packets, directory listings, metadata or font samples |

WebM playback, interactive PDF, 3D and Excel-style worksheet views use the Microsoft Edge WebView2 Runtime. CAD importers are bundled. Office previews use saved content without running macros or recalculating formulas. For full document layout, charts or password-protected content, open the file in its application.

If **Explorer3DPreview** is registered as the thumbnail provider for the selected extension, QuickPreview uses its orthographic viewing angle for STL, 3MF, AMF, OBJ, PLY, OFF, STEP and STP. Otherwise the viewer keeps its default perspective. **Fit** recenters the model without resetting your rotation.

See [supported formats and limits](SUPPORTED_FORMATS.md) for the full list and fallback behavior.

## Keyboard shortcuts

Explorer keeps its own navigation keys while it has focus. These shortcuts apply in the preview window.

| Keys | Action |
| --- | --- |
| **Space** / **Esc** | Close the preview. Esc closes an open search first |
| **← ↑ ↓ →** | Navigate files when the focused control does not use the arrows |
| **Enter** | Preview a file selected in the folder list, activate a focused control or open the displayed file |
| **Backspace** | Return to the parent folder from an in-place preview |
| **Ctrl+F** | Search text or filter folder, archive and CSV/TSV rows |
| **F3** / **Shift+F3** | Find the next or previous text match |
| **Ctrl+C** | Copy selected text or the image at preview resolution |
| **Ctrl+Shift+C** | Copy the full file path |
| **Ctrl+Shift+E** | Show the file in Explorer |
| **Ctrl+P** | Pin or resume following Explorer |
| **F5** | Reload a single file while keeping text scroll position, manual image zoom and pan, or the 3D camera |
| **+** / **−** / **Ctrl+0** | Zoom an image in or out (5–800%) or fit it to the window |
| **1** / **2** / **3** | Show image A, image B or both |

## Screenshots

The [screenshot generator](tests/GithubScreenshots/README.md) uses synthetic files. Select an image to view it at full size.

<table>
  <tr><th>Excel worksheet</th><th>PDF</th></tr>
  <tr>
    <td><a href="assets/screenshots/spreadsheet.png"><img src="assets/screenshots/spreadsheet.png" alt="Worksheet with formatted cells and sheet tabs" /></a></td>
    <td><a href="assets/screenshots/pdf.png"><img src="assets/screenshots/pdf.png" alt="Multi-page PDF in the document viewer" /></a></td>
  </tr>
  <tr><th>STEP model</th><th>STEP source</th></tr>
  <tr>
    <td><a href="assets/screenshots/step-model.png"><img src="assets/screenshots/step-model.png" alt="Interactive 3D view of a STEP part" /></a></td>
    <td><a href="assets/screenshots/step-source.png"><img src="assets/screenshots/step-source.png" alt="Text view of the same STEP file" /></a></td>
  </tr>
  <tr><th>ZIP archive</th><th>Folder</th></tr>
  <tr>
    <td><a href="assets/screenshots/archive.png"><img src="assets/screenshots/archive.png" alt="File list inside a ZIP archive" /></a></td>
    <td><a href="assets/screenshots/folder.png"><img src="assets/screenshots/folder.png" alt="Folder contents in the preview window" /></a></td>
  </tr>
  <tr><th>PNG image</th><th>JSON</th></tr>
  <tr>
    <td><a href="assets/screenshots/image.png"><img src="assets/screenshots/image.png" alt="Image with zoom and fit controls" /></a></td>
    <td><a href="assets/screenshots/source-code.png"><img src="assets/screenshots/source-code.png" alt="Formatted JSON in the text viewer" /></a></td>
  </tr>
  <tr><th>Image comparison</th><th>Archive search</th></tr>
  <tr>
    <td><a href="assets/screenshots/comparison.png"><img src="assets/screenshots/comparison.png" alt="Two generated landscapes side by side with shared zoom controls" /></a></td>
    <td><a href="assets/screenshots/search.png"><img src="assets/screenshots/search.png" alt="ZIP file list filtered by the docs folder" /></a></td>
  </tr>
  <tr><th>Word document</th><th>Settings</th></tr>
  <tr>
    <td><a href="assets/screenshots/word.png"><img src="assets/screenshots/word.png" alt="Text extracted from a Word document" /></a></td>
    <td><a href="assets/screenshots/settings.png"><img src="assets/screenshots/settings.png" alt="QuickPreview settings and Windows sign-in option" /></a></td>
  </tr>
</table>

## Performance and memory

- During photo navigation, the previous image and title stay together until the next preview is ready. Both update without a transition animation. Compact windows for small photos and panoramas return to a reading size for documents.
- After two matching navigation steps, QuickPreview may prepare one nearby JPEG of up to 8 MiB on a local fixed drive. Prediction uses recent selections without querying Explorer for the next file. Selecting another item cancels unused work.
- QuickPreview checks file metadata before reusing a result. The in-memory cache holds up to three rendered images or drawings within 128 MiB and up to eight parsed results within a separate 16 MiB. These limits exclude active views and WebView2.
- The 3D viewer processes model data in batches while the window is still hidden. The first model can take longer to open while WebView2 starts.
- Hiding the preview keeps up to two rendered results. Closing a preview releases the document. After 30 seconds QuickPreview clears both caches. If the last preview used WebView2, one empty, suspended viewer can stay ready for up to five minutes from closing. Memory pressure can shorten this period.
- Ordinary raster previews accept up to 64 megapixels and display up to 16 megapixels. The viewer indicates reduced resolution. Resource limits on worker processes do not provide a security sandbox.

## Source layout

The root project builds the C# and XAML files under [src](src). [App](src/App) contains the WPF windows and application entry point. [Explorer](src/Explorer) tracks the selection and handles keyboard navigation. [Core](src/Core) routes requests, cancels outdated work and manages caches. [Viewers](src/Viewers) contains the format handlers. [Infrastructure](src/Infrastructure) manages file access, isolated workers and WebView2.

## Build from source

The Rust worker decodes supported images, parses documents and archives, and checks 3D model complexity before rendering. WPF and WebView2 display the results.

Use the [.NET 6 SDK](https://dotnet.microsoft.com/download/dotnet/6.0) on Windows x64. For the native worker, install Rust with Cargo and a Windows x64 linker.

```powershell
.\tools\Build-RustWorker.ps1
dotnet build -c Release
```

Run the offscreen regression checks with WebView2 installed. Add `--browser-idle` to include idle shutdown and recovery.

```powershell
dotnet run --project tests/ReviewSmoke -c Release -- --browser --webm
```

To package the self-contained installer, install [Inno Setup 6](https://jrsoftware.org/isinfo.php) and run the following command from the repository root.

```powershell
powershell.exe -NoProfile -ExecutionPolicy Bypass -File .\installer\build-installer.ps1
```

The script builds the Rust worker and writes `artifacts\QuickPreview-Setup.exe`. Pass `-SkipRust` for a managed fallback build.

The [Debug build](docs/DEBUG_PREVIEW.md) shows preview timings on screen. Set `QUICKPREVIEW_DEBUG_LOGS=1` before launching it to enable timing and resource logs.

[Image navigation](docs/IMAGE_NAVIGATION.md) · [Rust backend](docs/RUST_BACKEND.md) · [Worker protocol](native/image-worker-rust/README.md) · [Review notes in Russian](docs/REVIEW_1.3.13_RU.md)

## License

[MIT](LICENSE) · [Third-party notices](THIRD-PARTY-NOTICES.md)
