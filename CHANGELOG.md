# Changelog

## 1.4.0 — 2026-12-14

- Use one preview coordinator for cancellation, Explorer selection confirmation and presentation. Separate file loading from window updates.
- Share WebView2 initialization and recovery across viewers. Keep playback state and WebM sessions separate from the window.
- Organize application sources under `src` and run more regression tests against the application assembly.

## 1.3.16 — 2026-12-14

- Play local WebM videos through WebView2 using QuickPreview's existing pause, seek, mute and volume controls. The Windows player remains available when WebView2 cannot start.
- Start playback only after Explorer confirms the selection. Stop the previous clip when switching files or closing the window.
- Allow seeking within buffered footage while the player determines the duration of a recording.
- Add offscreen playback tests with generated VP8/Vorbis and VP9/Opus clips, including malformed files, rapid switches and recovery after idle shutdown.

## 1.3.15 — 2026-12-14

- Fix 3D models, interactive PDFs and spreadsheets failing to reopen after the preview window had been closed for 30 seconds. The loader path is now configured once per process.
- Avoid another cold start after short breaks. Close the document immediately, clear caches at 30 seconds and keep at most one suspended, empty viewer for up to five minutes. Release it sooner under memory pressure.
- Check repeated and rapid STL imports, the first WebGL frame and each viewer's normal startup path after a full shutdown.

## 1.3.14 — 2026-12-14

- Highlight **Open** with the Windows accent color and give **Show in folder**, **Preview** and **Back** visible button borders in both themes.
- Search text and filter tables, folders and archive listings. Preview a file inside a folder and return to the selected row. Pin the displayed file, copy its path or reload it with F5.
- Compare two selected images side by side or switch between A and B. Zoom and pan stay in sync.
- Follow Explorer selection changes sooner, reuse an in-flight JPEG decode and cancel obsolete work during rapid navigation. Restore a reading-sized window after viewing small photos.
- Transfer decoded pixels and parsed data from the Rust worker in memory. Keep full-resolution JPEG detail within the existing pixel budget. Debug timings stay on screen with file logging opt-in.
- Limit the rendered cache to three entries within 128 MiB and parsed results to eight within 16 MiB. Predict at most one nearby local JPEG. Clear both caches and release embedded viewers after 30 seconds with the preview closed.
- Speed up repeated STL and other 3D previews by removing timer delays during model loading in a hidden WebView2 window.
- Match the initial viewing angle of Explorer3DPreview for STL, STEP/STP, 3MF, OBJ, AMF, PLY and OFF when it handles that extension. Preserve manual rotation on refresh.
- Refresh the [screenshot gallery](assets/screenshots/README.md) with generated demo files. See [performance tests and limitations](docs/PREVIEW_OPTIMIZATION_2026-12-13.md).

## 1.3.13 — 2026-12-09

- Add a contained Rust worker for image/SVG decoding, native PDF pages, archive metadata, Office/OpenDocument and spreadsheet parsing, text/source data and technical inspection. Keep explicit fallbacks for unsupported variants.
- Move 3D complexity checks and bounded companion-file manifests to Rust while retaining the existing CAD/JS/WASM geometry renderer.
- Reuse the two-image cache and add a two-page native PDF cache with source-version validation. Guard WebView cleanup when its browser has already exited.
- Include reproducible format/rapid-selection tests, identical-PNG CPU/memory/first-frame comparisons, native build tooling and pinned dependency notices. See [measurements and migration boundaries](docs/RUST_BACKEND.md).
- Replace photographs directly without fades, slides or a blank loading frame. Retain the previous image and its title until the latest selection is ready; canceled work cannot replace it.
- Fit new images before their first frame, including orientation changes and previous zoom/scroll state. Keep a shared frame for large photographs, compact frames for small or very thin images, and preserve manual sizing.
- Start isolated ordinary raster selections without the extra 80 ms repeat delay; keep coalescing for held arrows and existing resource limits. Cached unchanged images bypass decoding.
- Keep timing overlays, timers and JSONL diagnostics exclusively in Debug builds. Release installers contain no timing panel or logger; rebuild the installer payload cleanly.

## 1.3.12 — 2026-12-08

- Decode ordinary PNGs through Windows WIC inside the resource-limited worker and transfer bounded pixels directly, avoiding native engine startup, PNG recompression and a second PNG decode. Preserve transparency, palette/16-bit input, EXIF orientation and size limits.
- Keep two recent rendered image/drawing previews in an LRU cache with a 128 MiB pixel budget. Reuse unchanged files without launching a decoder; invalidate modified/replaced files, and never cache failed, canceled or superseded input versions.
- Extend performance regressions with a detailed 2.7 MB PNG, a 12 MP transparent image, malformed pixel transport and cache-hit/eviction/invalidation checks.

## 1.3.11 — 2026-12-06

- Open previews with Space from the Windows desktop, including OneDrive and Public desktop items, while retaining Explorer selection and navigation behavior.
- Refresh preview and settings windows with compact controls, antialiased rounded corners, opaque content surfaces and brief transitions that follow Windows animation preferences. Let ordinary filenames use available header space before truncating.
- Present prepared content at its final window size without an intermediate loading window; cancel or supersede hidden preparation safely, including browser views.
- Show a delayed loading message during slow file changes in an already open preview; keep the first opening hidden until ready.
- Start isolated decoders before WPF UI initialization and leave the installed single-file bundle uncompressed for faster image startup. Keep resource limits in place before decoding; the installer remains compressed.
- Hide the Visual/Text switcher for folders and files without a readable source representation, preserving loaded visuals and camera state when switching supported formats.
- Show a virtualized, scrollable folder listing of up to 4,096 top-level entries within a time budget. Read metadata only, without executing files, resolving shortcuts, traversing subfolders or querying sizes for reparse points.
- Use composition-based WebView2 views for PDF, 3D and spreadsheets inside the transparent WPF frame; keep content stationary during chrome transitions.
- Arrange browser hosts transparently during file changes so a newly initialized viewer can load behind the progress message without accepting clicks.
- Refresh the generated 3D screenshot cover and extend the gallery generator with folder contents, settings and capture provenance.

## 1.3.10 — 2026-11-16

- Reject excessively nested XML before building document trees, including Office/OpenDocument, EPUB and SVG containers; keep ordinary XML available as raw text when formatting is unsafe.
- Correct Excel number formats for scaled units, zero sections, month and elapsed-time formats, percentages, leading-zero identifiers and the 1904 date system with ExcelNumberFormat 1.2.0. Remove the obsolete duplicate spreadsheet text readers.
- Decode ordinary images and folder thumbnails outside the UI process, with cancellation, time/memory limits and bounded output. Preserve EXIF orientation, select the largest icon frame, and report when a large image is reduced.
- Move folder listing, standalone navigation and file metadata reads to a bounded background worker, preventing slow filesystem calls from blocking the preview interface or accumulating workers.
- Show errors from Open and Show in folder in the visible preview rather than letting shell failures escape.
- Keep very small and very large 3D models visible by adapting clipping planes to the model and current camera, including manual zoom, without adding idle rendering.
- Normalize CAD text measurement so equivalent DXF/DWG drawings with large coordinate scales render identically without exceeding WPF font limits.
- Add generated regressions for deeply nested documents, spreadsheet display values, native image decoding and bounded filesystem operations.

## 1.3.9 — 2026-11-16

- Render XLSX/XLSM/XLTX/XLTM, legacy XLS/XLT and ODS/OTS as local spreadsheet grids instead of tab-separated text, with sheet selection, merged cells, source dimensions, basic styles, numeric/date formats, zoom and width fitting.
- Keep parsing, cells, text, XML expansion and active-sheet DOM bounded; read cached formulas without evaluation or external links. Suspend inactive spreadsheet browsers and dispose old documents on selection, hide and cancellation.
- Ignore obsolete navigation-completion events when opening the next workbook, preventing canceled blank-page loads from failing the current table.
- Verify initial STEP/OBJ framing and translated/rotated/scaled 3MF before Fit/Edges, including rapid arrow bursts and late callbacks; preserve model identity, full framing, focus and window stacking.

## 1.3.8 — 2026-11-16

- Fix initially offset and clipped STL previews by applying imported root transforms before calculating and caching model bounds.
- Schedule initial camera fitting independently of viewport-size changes, including when the model becomes visible after loading; keep manual camera changes and on-demand rendering.
- Add initial binary STL framing regression coverage before Fit/Edges can mask the error, including asymmetric, negative-offset and large-coordinate models and an optional read-only local model probe.

## 1.3.7 — 2026-11-16

- Move Visual/Text selection into a compact icon switcher beside the window close button, keeping accessible labels, tooltips and keyboard focus.
- Keep the switcher visible and its header space fixed for every file; disable it when only one representation is available.
- Remove the separate representation toolbar so switching files no longer adds or removes a row above the preview.

## 1.3.6 — 2026-11-16

- Close the preview when its originating Explorer tab host or frame is destroyed, including while minimized or another application is foreground.
- Bind selection, navigation and reveal to the captured browser/tab rather than the first Shell window sharing a frame; ignore unrelated windows, neighboring tab hosts and ordinary folder-view replacement.
- Use per-binding native destroy notifications and a lightweight 500 ms fallback, rejecting stale notifications after reopening; automatic closure cancels rendering without restoring Explorer focus.
- Capture the Space gesture's tab before dispatcher queuing and revalidate it through asynchronous opening so a closed tab cannot redirect the preview to its neighbor.

## 1.3.5 — 2026-11-16

- Bound 3D preview geometry, textures, materials, edge generation and drawing resolution; reject oversized STL/OBJ/container data before browser import where possible.
- Coalesce redraw/resize work, cache model bounds, revalidate trusted viewer assets and terminate importer workers on disposal.
- Suspend loaded browser previews on the Text tab or minimization, cancel pending work while minimized, and release hidden model/PDF documents.
- Lower owned browser renderer/utility priority; run isolated image/CAD decoders below normal priority with a 25% CPU job ceiling, existing memory/time limits and cancellation.
- Move selection reads and Space opening off the UI to the shared STA, prioritize arrows over polling, and use bounded selection notifications with adaptive idle polling.

## 1.3.4 — 2026-11-16

- Preserve Left/Up/Right/Down separately through both the global hook and preview keyboard handler.
- Navigate the active Explorer layout: rows for icons/tiles, columns for List, and vertical rows for Details/Content, following live view changes, sorting and resizing.
- Read accessibility layout on a bounded background worker, select through Shell without taking focus, and discard queued arrows after closing, reopening or leaving the preview.
- Keep the highlighted Explorer item and preview synchronized across scrolling and grouped views.

## 1.3.3 — 2026-11-16

- Keep Space-opened previews above Explorer without taking keyboard focus or leaving a persistent topmost window.
- Cancel obsolete loads across fast PDF/archive/model selection, including A → B → A, and show browser content only when the matching document/model is ready.
- Coalesce rapid selections, avoid blank PDF navigations and short loading-indicator flashes, and reuse the WebView environment across viewers.
- Fix rounded tab clipping and consistent button label alignment in native controls and the 3D toolbar.

## 1.3.2 — 2026-11-16

- Keep the preview above its originating Explorer window when the selection changes or Explorer is activated again.
- Preserve Explorer keyboard focus, preview position/size, normal stacking with other applications, and minimized/hidden states.

## 1.3.1 — 2026-11-16

- Add Visual/Text tabs for text-based visual formats, opening the visual by default.
- Keep source text unformatted, read it lazily with cancellation and size limits, and expose model XML from 3MF/FreeCAD containers.
- Preserve loaded visuals, source scroll positions and the 3D camera when switching tabs.
- Retain the selected tab while asynchronous visual loading completes; reset it when selecting a different file.
- Keep source available when visual rendering fails, and preserve native keyboard navigation on tab headers.

## 1.3.0 — 2026-11-16

- Add offline interactive STEP/STL/3MF/OBJ and other CAD/3D previews, including STEP/IGES/BREP tessellation and FreeCAD/Rhino/IFC importers.
- Add bounded DWG/DXF model-space plan rendering and isolated advanced raster decoding, including HEIC, AVIF, PSD, EXR and DDS.
- Add sanitized SVG rendering, local font specimens, and CSV/TSV tables.
- Add email, EPUB, RTF, calendar and contact content previews.
- Add read-only SQLite data, Windows events, network captures, ISO/Joliet directories, PE headers/imports, certificates and a binary hex fallback.
- Expand source/configuration formats and improve UTF-8/16/32 text detection.
- Preserve Explorer selection synchronization for every new viewer.

## 1.2.0 — 2026-11-15

- Follow the highlighted Explorer item while navigating with arrows, preserving current sort, grouping, filters, and icon layout.
- Keep Explorer focus when opening with Space; synchronize selection while navigating from the preview too.
- Ship the native WebView2 loader with the installer and use a writable browser profile folder.
- Fall back to Windows PDF page rendering when WebView2 or its loader is unavailable.
- List ZIP, 7z, RAR, TAR, and compressed TAR contents locally without extraction.
- Preview Word text, Excel stored cell values, PowerPoint slide text, and OpenDocument content without launching Office.
- Read legacy DOC/XLS/PPT content using installed Windows search filters.

## 1.1.0 — 2026-08-15

- Add interactive PDF preview using the built-in Microsoft Edge WebView2 PDF viewer.
- Pretty-print valid JSON and XML files while preserving raw text for malformed documents.
- Fall back to the Windows system thumbnail when the WebView2 Runtime is unavailable.
- Add image zoom from 5% to 800% with mouse-wheel, keyboard, actual-size, and fit-to-window controls.
- Pan zoomed images by dragging them with the left mouse button.

## 1.0.1 — 2026-08-15

- Ensure the preview window is brought to the foreground when opened from File Explorer.
- Return the preview to the normal window layer immediately, so it does not remain always on top.

## 1.0.0 — 2026-08-15

- Quick Look-style preview from File Explorer with the Space key.
- Image, text, source code, audio, video, folder, and Windows thumbnail previews.
- Previous/next file navigation with Explorer selection synchronization.
- EXIF Orientation support and full-resolution image loading.
- Audio and video seeking, volume, mute, and media controls.
- Embedded audio artwork through the Windows thumbnail provider.
- Automatic Windows light/dark theme and accent color support.
- System tray integration and optional startup with Windows.
- Per-user, self-contained Inno Setup installer with standard uninstallation.
