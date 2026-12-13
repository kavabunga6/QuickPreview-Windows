# QuickPreview for Windows

### Quick Look-style file preview for Windows — select a file in File Explorer or on the desktop and press <kbd>Space</kbd>

[![Latest release](https://img.shields.io/github/v/release/kavabunga6/QuickPreview-Windows?display_name=tag&sort=semver)](https://github.com/kavabunga6/QuickPreview-Windows/releases/latest)
[![Windows](https://img.shields.io/badge/Windows-10%20%7C%2011-0078D4?logo=windows)](https://github.com/kavabunga6/QuickPreview-Windows/releases/latest)
[![License: MIT](https://img.shields.io/badge/License-MIT-yellow.svg)](LICENSE)

QuickPreview is an open-source file previewer for Windows. It brings the familiar macOS Quick Look workflow to Windows: highlight a file in Explorer or on the desktop, press <kbd>Space</kbd>, and preview images, videos, music, text, source code, folders, and other formats supported by Windows.

**[Download QuickPreview for Windows](https://github.com/kavabunga6/QuickPreview-Windows/releases/latest/download/QuickPreview-Setup.exe)**

<p align="center">
  <a href="assets/screenshots/3d-model.png"><img src="assets/screenshots/3d-model.png" width="900" alt="QuickPreview showing an original generated STL turbine model" /></a>
</p>

## Features

- Switch between **Visual** and **Text** for source-based formats, preserving the loaded model and camera. The switcher appears only when a source preview is available.
- Rotate and zoom STEP/STL/3MF/OBJ and other CAD/3D models locally, with bundled STEP/IGES/BREP tessellation.
- Inspect DWG/DXF model-space drawings, SVG, design/RAW images, local font files, CSV tables, emails and EPUB books.
- Inspect SQLite tables, EVTX events, PCAP packets, ISO directory entries, PE binaries and certificate metadata without executing files.
- Open or close a file preview with <kbd>Space</kbd> in Windows File Explorer or on the desktop, including OneDrive and Public desktop items.
- A macOS-inspired window with antialiased rounded corners, compact controls, and brief transitions that respect Windows animation preferences.
- Follow the actual File Explorer selection with arrow keys, using Explorer's current sort, grouping, and icon layout.
- Keep preview and Explorer selection synchronized, including when the preview window has focus.
- Show a loading message during slow file changes in an already open preview.
- Preview images at their original resolution within resource limits, reducing large images while fitting the window to the screen.
- Zoom images from 5% to 800% with the mouse wheel, keyboard, or on-screen controls.
- Pan around a zoomed image by dragging it with the left mouse button.
- Respect EXIF Orientation, so portrait photos stay portrait.
- Play audio and video with seeking, volume control, mute, and media controls.
- Show embedded MP3, M4A, and FLAC artwork through the Windows thumbnail provider.
- Preview text, Markdown, YAML, CSV, logs, and popular source-code formats.
- Pretty-print valid JSON and XML while keeping malformed documents available as raw text.
- Read PDF documents interactively with page navigation, scrolling, zoom, search, and printing.
- List ZIP, 7z, RAR, TAR, and compressed TAR contents without extracting files, including paths, sizes, and modification times.
- View Excel and OpenDocument spreadsheets as tables with merged cells, column widths, basic formatting, worksheet selection and zoom.
- Read Word documents and PowerPoint slide text locally, including OpenDocument files.
- Browse a scrollable folder list of names, types and sizes without opening its files.
- Show Windows-generated thumbnails for other known file types.
- Follow the Windows light/dark theme and system accent color automatically.
- Run quietly in the system tray with optional startup at Windows sign-in.
- Install per user without administrator privileges.

## Screenshots

All screenshots use generated demo files with fictional content. Click an image to view it at full size.
The [screenshot generator](tests/GithubScreenshots/README.md) recreates the files and captures the actual application window.

<table>
  <tr>
    <th>Excel worksheet</th>
    <th>PDF document</th>
  </tr>
  <tr>
    <td><a href="assets/screenshots/spreadsheet.png"><img src="assets/screenshots/spreadsheet.png" alt="Generated Excel inventory with merged cells, formatting and worksheet tabs" /></a></td>
    <td><a href="assets/screenshots/pdf.png"><img src="assets/screenshots/pdf.png" alt="Generated two-page PDF guide in QuickPreview" /></a></td>
  </tr>
  <tr>
    <th>STEP model</th>
    <th>STEP source text</th>
  </tr>
  <tr>
    <td><a href="assets/screenshots/step-model.png"><img src="assets/screenshots/step-model.png" alt="Original generated STEP bracket in the visual representation" /></a></td>
    <td><a href="assets/screenshots/step-source.png"><img src="assets/screenshots/step-source.png" alt="The same generated STEP file with the Text icon selected" /></a></td>
  </tr>
  <tr>
    <th>ZIP archive</th>
    <th>JSON source code</th>
  </tr>
  <tr>
    <td><a href="assets/screenshots/archive.png"><img src="assets/screenshots/archive.png" alt="ZIP archive containing only generated demo files" /></a></td>
    <td><a href="assets/screenshots/source-code.png"><img src="assets/screenshots/source-code.png" alt="Fictional JSON configuration in the dark theme" /></a></td>
  </tr>
  <tr>
    <th>PNG image</th>
    <th>Word document</th>
  </tr>
  <tr>
    <td><a href="assets/screenshots/image.png"><img src="assets/screenshots/image.png" alt="Original generated PNG artwork with image zoom controls" /></a></td>
    <td><a href="assets/screenshots/word.png"><img src="assets/screenshots/word.png" alt="Generated Word project brief with fictional demonstration text" /></a></td>
  </tr>
</table>

## Keyboard shortcuts

Select two supported raster images in Explorer and press **Space** to compare them. Zoom and drag move both images together. In side-by-side mode the first image is the target of Open and Copy. Switch to B to act on the second image.

The viewer shortcuts below apply when the preview has keyboard focus. Explorer keeps its own selection and navigation keys while it has focus.

| Shortcut | Action |
| --- | --- |
| <kbd>Space</kbd> | Open or close preview |
| <kbd>↑</kbd> / <kbd>↓</kbd> / <kbd>←</kbd> / <kbd>→</kbd> | Follow Explorer selection; previous/next item when the preview has focus |
| <kbd>Esc</kbd> | Close search first, then the preview |
| <kbd>Enter</kbd> | Use the focused control or preview a selected file inside a folder. Otherwise open the displayed file |
| <kbd>Backspace</kbd> | Return from a nested file to its row in the folder |
| <kbd>Ctrl</kbd>+<kbd>F</kbd> | Find text or filter CSV/TSV rows, folder names and archive entries |
| <kbd>F3</kbd> / <kbd>Shift</kbd>+<kbd>F3</kbd> | Next / previous match |
| <kbd>Ctrl</kbd>+<kbd>C</kbd> | Copy selected text or the displayed bitmap at preview resolution |
| <kbd>Ctrl</kbd>+<kbd>Shift</kbd>+<kbd>C</kbd> | Copy the full path of the displayed file |
| <kbd>1</kbd> / <kbd>2</kbd> / <kbd>3</kbd> | Show A, B or both images |
| <kbd>Ctrl</kbd>+<kbd>P</kbd> | Pin the current preview or resume following Explorer |
| <kbd>F5</kbd> | Reload after saving. Keep text scroll position, image zoom and pan, or 3D camera |
| <kbd>+</kbd> / <kbd>−</kbd> | Zoom an image in or out |
| <kbd>Ctrl</kbd>+<kbd>0</kbd> | Fit an image to the preview window |
| <kbd>Ctrl</kbd>+<kbd>Shift</kbd>+<kbd>E</kbd> | Show the current file in Explorer |

## Installation

1. Download **QuickPreview-Setup.exe** from the [latest release](https://github.com/kavabunga6/QuickPreview-Windows/releases/latest).
2. Run the installer. Administrator rights are not required.
3. Select a file in File Explorer or on the desktop and press <kbd>Space</kbd>.

The installer adds QuickPreview to the Start menu and Windows Installed Apps. It also includes a standard uninstaller. The release is self-contained, so a separate .NET installation is not required.

### New in 1.3.13

Adds a resource-limited Rust module for images, document/archive/spreadsheet parsing, technical inspection and 3D preflight, with existing renderers retained where needed. Photos replace each other directly without animation or a blank intermediate frame, fit immediately and use an adaptive window size. Recent rendered images and drawings remain cached for fast reopening. Timing diagnostics are available only in the [Debug build](docs/DEBUG_PREVIEW.md). See the [changelog](CHANGELOG.md), [backend boundaries and measurements](docs/RUST_BACKEND.md), and [supported formats and limitations](SUPPORTED_FORMATS.md).

## Settings and startup

Double-click the QuickPreview tray icon, or right-click it and choose **Settings**. The settings window includes an option to launch QuickPreview automatically when you sign in to Windows. The interface follows the active Windows theme.

## Build from source

Requirements:

- Windows 10 or 11, x64
- [.NET 6 SDK](https://dotnet.microsoft.com/download/dotnet/6.0)
- A Windows x64 Rust toolchain/linker for the native preview module
- [Inno Setup 6](https://jrsoftware.org/isinfo.php) for building the installer

```powershell
./tools/Build-RustWorker.ps1
dotnet build -c Release
powershell.exe -NoProfile -ExecutionPolicy Bypass -File .\installer\build-installer.ps1
```

The self-contained installer is written to `artifacts\QuickPreview-Setup.exe`.
The installer script builds and includes the Rust module automatically; use
`-SkipRust` for a managed fallback build. The native module handles images,
documents, spreadsheets, archives, source/technical data and 3D preflight.
See the [backend boundaries and measurements](docs/RUST_BACKEND.md) and
[native build/protocol documentation](native/image-worker-rust/README.md).

## Notes

- The in-memory rendered cache holds up to three recent results within 128 MiB of bitmap data. The separate parsed-data cache has a 16 MiB budget. These budgets exclude live views and WebView2. Both caches clear under memory pressure or after three minutes with the preview closed.

- Available video formats depend on media codecs installed in Windows.
- Interactive PDF preview uses the Microsoft Edge WebView2 Runtime. If it is unavailable, the Windows PDF renderer displays pages with previous/next page controls.
- Rounded window edges use a transparent WPF frame with an opaque interior. PDF, 3D and spreadsheet previews use WebView2 composition controls; native DWM shadows are not guaranteed.
- Office content preview supports DOCX/XLSX/PPTX and their macro/template variants, plus ODT/ODS/ODP. Spreadsheets retain basic cell formatting and merged ranges; Word and PowerPoint show readable text. Original page layouts, images and charts require opening the document. Macros, formulas and external links are never executed.
- Legacy DOC/PPT content uses installed Windows Office search filters. Legacy XLS cells are read locally with simplified formatting. Protected files require opening in an office application.
- Spreadsheet number formats include scaled units, custom zero sections, percentages, dates and elapsed times. Unsupported or invalid formats fall back to the saved value.
- Archive listings are limited to 1,000 entries and a bounded reading time. Archives with encrypted filenames need to be opened in an archive application to enter a password.
- 3D preview uses locally bundled browser/WASM libraries and the installed WebView2 Runtime; no CAD application or runtime Node.js installation is required. DWG/DXF show supported 2D model-space entities rather than complete AutoCAD layouts/solids.
- Raster decoders, drawing workers, Windows thumbnails and music artwork run in child processes with time and memory limits. The thumbnail worker requests 900 px for file previews and 512 px for audio covers, without falling back to an icon. Playback starts independently of artwork. A worker job limits resources and is not a security sandbox. WPF, system media playback and WebView2 use their own rendering paths. Ordinary raster images accept up to 64 megapixels and 32,768 pixels per side; the displayed bitmap is limited to 16 megapixels and 16,384 pixels per side. A status message identifies reduced previews. Very large or unsupported files can still be opened with the normal **Open** action.
- Folder previews show a scrollable, virtualized list of up to 4,096 naturally sorted top-level entries within a time budget, with directories first. Listing reads metadata only. Select an ordinary file and press **Enter** or double-click to preview it in place. Nested browsing skips directories, shortcuts and reparse points. Slow or unavailable filesystem reads do not block the UI.
- XML parsing forbids DTDs and nesting beyond 128 levels. Plain XML remains readable as raw text when formatting fails; documents that require unsafe XML are refused.
- Third-party license texts and 3D module provenance ship with the installation.

## Русский

[Что изменилось после ревью 1.3.13 и как проверить в фоне](docs/REVIEW_1.3.13_RU.md)

Выделите две фотографии и нажмите **Пробел** для сравнения. В окне просмотра клавиши **1 / 2 / 3** показывают первое фото, второе или оба рядом. **Ctrl+F** открывает поиск или фильтр, **Ctrl+C** копирует выделенный текст или изображение, **Ctrl+Shift+C** копирует путь. **Ctrl+P** закрепляет просмотр, **F5** обновляет файл после сохранения. В списке папки **Enter** показывает выбранный файл, **Backspace** возвращает к прежней строке.

QuickPreview — открытый просмотрщик файлов для Windows в стиле Quick Look на macOS. Выделите файл в Проводнике или на рабочем столе и нажмите <kbd>Space</kbd>: приложение покажет фото, видео, музыку, текст, PDF, содержимое архивов, документы Office и содержимое папок. Стрелки переключают выделение в текущем порядке Проводника, а предпросмотр следует за ним.

Настройки открываются двойным щелчком по значку в трее. Там можно включить запуск вместе с Windows. Установщик работает без прав администратора, добавляет ярлык в меню «Пуск» и штатное удаление через список установленных приложений.

## License

QuickPreview is released under the [MIT License](LICENSE).
