# Rust preview worker

The Windows x64 worker provides bounded local image decoding, PDF page rendering,
archive listings, document extraction, spreadsheet data and styles, technical
inspection, source text and model preflight. The WPF interface and existing
browser/CAD geometry renderer remain unchanged.

Build the worker before building or publishing the app:

```powershell
./tools/Build-RustWorker.ps1
dotnet build -c Release
./installer/build-installer.ps1
```

Requirements are a Windows x64 Rust toolchain/linker and the existing .NET SDK.
Cargo.lock pins dependencies. This checkout was tested with Rust 1.100.1 GNU;
windows-rs 0.58.0 uses prebuilt Windows import libraries. Builds use one Cargo
job to limit memory use. No compiler is installed automatically.

When `target/release/quickpreview-image-worker.exe` exists, the .NET project copies
it to build/publish output as `QuickPreview.ImageWorker.exe`. The application
selects it automatically. Missing modules and explicit Unsupported responses use
the established C# handler; malformed input, cancellation and timeouts are errors.
A diagnostic `QUICKPREVIEW_RUST_WORKER` variable accepts an absolute executable
path or `off`, without changing user settings. `build-installer.ps1 -SkipRust`
builds the managed fallback variant.

## Backends

| Category | Processing in Rust | Existing engine / fallback |
|---|---|---|
| Images | WIC bindings, pure Rust image decoders, resvg, KRA/ORA merged images | Windows codecs; Magick.NET for remaining proprietary/optional variants |
| PDF | Isolated Windows.Data.Pdf native page rendering | Interactive WebView2 PDF remains first choice |
| Archives | ZIP, 7z, RAR4/5 metadata, TAR, gzip/bzip2/XZ/Zstd | Established archive handler for unsupported headers/compression |
| Office | DOCX/PPTX families, ODT/ODP readable text | Legacy DOC/PPT Windows search filters |
| Spreadsheets | XLSX families, ODS/OTS and BIFF8 XLS/XLT values, layout and styles | Existing .NET number-format display; unsupported legacy BIFF fallback |
| Documents | EPUB, EML, MSG, RTF, ICS/VCF | Unsupported protected/legacy document variants |
| Source / data | Bounded text encodings, JSON/XML, source representations, CSV/TSV | Existing text eligibility and unknown-file routing |
| Technical | PE metadata, PCAP/PCAPNG, SQLite, ISO/Joliet, EVTX, public certificates, hex | Windows system APIs; PFX/P12 existing ephemeral-key reader |
| 3D | 22-format input validation, complexity and container limits, companion manifest | Existing JS/WASM/CAD tessellation, materials, camera and rendering |
| DWG/DXF, audio/video, fonts, Shell thumbnails, folders | Existing handlers retained | No claim that these renderers were rewritten in Rust |

See [image backend details](IMAGE_BACKENDS.md), [supported app formats](../../SUPPORTED_FORMATS.md)
and [measurement report](../../docs/RUST_BACKEND.md).

## Protocol and containment

```text
quickpreview-image-worker.exe --preview-worker-contained KIND INPUT OUTPUT_DIRECTORY
stdin: QuickPreview-job-ready followed by a newline
```

The parent assigns the actual production Job Object before sending the marker:
one active process, below-normal priority, 1 GiB memory, a 25% system CPU ceiling,
kill-on-close, a 20 second deadline and selection cancellation. No input file or
COM service is accessed before the marker. All output is in a newly generated
session directory; cleanup follows child exit.

`result.json` carries Success, Summary, Error, Unsupported, ProtocolVersion=1 and
Kind. Structured output is `payload.json` (16 MiB maximum). Images use the existing
32-byte `QPBGR01\0` header followed by premultiplied BGRA32 pixels, with a 16 MP /
16384-side output budget. Inputs retain bounded per-format budgets and XML rejects
DTDs/depth over 128. SVG external image reads are disabled. Files are read locally;
macros, formulas, scripts, selected executables and archive entries are not run.

The WPF bridge uses the existing two-entry / 128 MiB decoded-image cache with file
version checks. Native PDF sessions cache two pages and reject source changes.
Every selected file still has a cancellation token; stale work cannot set the UI.

```powershell
cargo fmt --check --manifest-path native/image-worker-rust/Cargo.toml
cargo clippy --release --locked -j 1 --manifest-path native/image-worker-rust/Cargo.toml -- -D warnings
dotnet run --project tests/RustReaderSmoke -c Release -- <checkout-absolute-path>
dotnet run --project tests/RustFormatsSmoke -c Release -- --rust <worker-absolute-path>
```

Pinned crate licenses/notices ship in `assets/licenses/RustWorker-NOTICES.txt`.
`tools/Update-RustNotices.ps1` regenerates the bundle from locally restored Cargo
sources; no private input files are included in tests or documentation.