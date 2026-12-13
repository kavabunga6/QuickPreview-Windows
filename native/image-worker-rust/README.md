# Rust preview worker

The Windows x64 worker provides bounded local image decoding, PDF page rendering,
archive listings, document extraction, spreadsheet data and styles, technical
inspection, source text and model preflight. The WPF interface and existing
browser/CAD geometry renderer remain unchanged.

Run the following commands from the repository root to build and package the app.

```powershell
./tools/Build-RustWorker.ps1
dotnet build -c Release
./installer/build-installer.ps1
```

Requirements are a Windows x64 Rust toolchain/linker and the existing .NET SDK.
`Cargo.lock` pins dependencies. This checkout was tested with Rust 1.100.1 GNU.
windows-rs 0.58.0 uses prebuilt Windows import libraries. Builds use one Cargo
job to limit memory use. No compiler is installed automatically.

When `target/release/quickpreview-image-worker.exe` exists, the .NET project copies
it to build/publish output as `QuickPreview.ImageWorker.exe`. The application
selects it automatically. Missing modules and explicit Unsupported responses use
the established C# handler. Malformed input, cancellation and timeouts are errors.
A diagnostic `QUICKPREVIEW_RUST_WORKER` variable accepts an absolute executable
path or `off`, without changing user settings. `build-installer.ps1 -SkipRust`
builds the managed fallback variant.

## Backends

| Category | Processing in Rust | Existing engine / fallback |
|---|---|---|
| Images | WIC bindings, pure Rust image decoders, resvg, KRA/ORA merged images | Windows codecs and Magick.NET for remaining proprietary/optional variants |
| PDF | Isolated Windows.Data.Pdf native page rendering | Interactive WebView2 PDF remains first choice |
| Archives | ZIP, 7z, RAR4/5 metadata, TAR, gzip/bzip2/XZ/Zstd | Established archive handler for unsupported headers/compression |
| Office | DOCX/PPTX families, ODT/ODP readable text | Legacy DOC/PPT Windows search filters |
| Spreadsheets | XLSX families, ODS/OTS and BIFF8 XLS/XLT values, layout and styles | Existing .NET number-format display and legacy BIFF fallback |
| Documents | EPUB, EML, MSG, RTF, ICS/VCF | Unsupported protected/legacy document variants |
| Source / data | Bounded text encodings, JSON/XML, source representations, CSV/TSV | Existing text eligibility and unknown-file routing |
| Technical | PE metadata, PCAP/PCAPNG, SQLite, ISO/Joliet, EVTX, public certificates, hex | Windows system APIs and the existing PFX/P12 ephemeral-key reader |
| 3D | 22-format input validation, complexity and container limits, companion manifest | Existing JS/WASM/CAD tessellation, materials, camera and rendering |
| DWG/DXF, audio/video, fonts, Shell thumbnails, folders | Existing handlers retained | No claim that these renderers were rewritten in Rust |

See [image backend details](IMAGE_BACKENDS.md), [supported app formats](../../SUPPORTED_FORMATS.md)
and [measurement report](../../docs/RUST_BACKEND.md).

## Protocol and containment

QuickPreview launches one worker per request. The parent assigns the child to
a Windows Job Object before writing `QuickPreview-job-ready` and a newline to
stdin. The worker waits for this marker before reading the input or starting COM.
The job limits the child to one process, below-normal priority and 1 GiB of
memory, terminates it on close and requests a 25% system CPU cap.

The parent cancels obsolete requests. It gives speculative decoding 1 second,
local JPEG decoding 3 seconds and other requests 20 seconds per worker run.
A foreground request can also wait for the decoder slot. Prefetch skips a busy
slot. End-to-end time to the first frame includes both waiting and processing.

### Memory protocol

The WPF bridge uses the memory protocol for all Rust handlers. This mode takes
no output directory and exchanges preview data and status without temporary
files. Only PDF takes a fourth argument, a zero-based decimal `u32` page index.

```text
quickpreview-image-worker.exe --preview-worker-memory-v1 KIND INPUT
quickpreview-image-worker.exe --preview-worker-memory-v1 pdf INPUT PAGE_INDEX
```

Read stdout as a binary stream while the child runs. Headers use ASCII tags,
decimal lengths and an LF terminator. JSON uses UTF-8. Each binary body starts
immediately after the LF. Read exactly its stated byte count before parsing the
next header, with no intervening delimiter.

| Worker output | Parent action |
|---|---|
| `QPBGR01 WIDTH HEIGHT` | Validate dimensions and allocate an anonymous mapping of exactly `WIDTH × HEIGHT × 4` bytes. Duplicate a write handle into the worker and reply on stdin with its decimal value and a newline. Send `0` if unavailable. |
| `QPRAW01 WIDTH HEIGHT` | If sharing fails, read exactly `WIDTH × HEIGHT × 4` bytes of tightly packed premultiplied BGRA32. Dimensions must match the latest section request. |
| `QPDATA01 LENGTH` | Read `LENGTH` bytes of JSON, up to 16 MiB. |
| `QPRESULT1 JSON` | Parse the final single-line status object, up to 64 KiB of JSON. Check the exit code before publishing any result. |

A successful `image` or `native-image` request returns pixels. A PDF request
returns pixels followed by page metadata. All other handlers return one JSON
payload. A failure can return the final status directly. Keep stdin open for a
possible second section request if the WIC decoder fails during a pixel copy.
Discard the earlier section when this happens. The parent accepts at most two
requests. Both pixel transports use the same dimensions, 96 DPI, PBGRA32 and
limits of 16,000,000 pixels and 16,384 pixels per side.

The status contains `Success`, `Summary`, `Error`, `Unsupported`,
`InfrastructureFailure`, `ProtocolVersion` (1), `Kind` and `SharedPixels`.
Read a section only after a successful exit and explicit `SharedPixels=true`.
For a raw reply this flag is false. Exit code 0 means success, 1 means a
reported preview failure and 2 means invalid invocation, startup failure or a
failed status write. The parent retries the file protocol only on code 2 with
empty stdout, for compatibility with earlier executables.

### File protocol

```text
quickpreview-image-worker.exe --preview-worker-contained KIND INPUT OUTPUT_DIRECTORY
```

The legacy interface uses the same startup marker. The parent creates a private
session directory, optionally writes `request.json` with `PageIndex` for PDF,
then cleans up after child exit. The worker writes `result.json` and, as needed,
`payload.json` or `preview.bgra`. The latter starts with a 32-byte header
containing `QPBGR01\0`, two little-endian 32-bit dimensions and two little-endian
64-bit floating-point DPI values. The pixel bytes follow. Older clients can
still opt into the original WIC section handshake via `QUICKPREVIEW_WIC_SECTION=1`.
The current bridge clears that variable and uses the CLI to select the transport.

### Limits and caching

Input budgets vary by format. SVG external image reads are disabled. The worker
does not run macros, formulas, scripts, selected executables or archive entries.

The WPF bridge checks file versions before reusing decoded images. Its shared
image cache retains up to three entries within a 128 MiB pixel budget. The
structured payload cache holds up to eight entries within 16 MiB. Native PDF
sessions retain up to two pages and reject source changes.

## Checks

```powershell
cargo fmt --manifest-path native/image-worker-rust/Cargo.toml -- --check
cargo test --release --locked --offline -j 1 --manifest-path native/image-worker-rust/Cargo.toml
dotnet run --project tests/WorkerLifecycleSmoke -c Release
cargo clippy --release --locked -j 1 --manifest-path native/image-worker-rust/Cargo.toml -- -D warnings
dotnet run --project tests/RustReaderSmoke -c Release -- <checkout-absolute-path>
dotnet run --project tests/RustFormatsSmoke -c Release -- --rust <worker-absolute-path>
```

Pinned crate licenses/notices ship in `assets/licenses/RustWorker-NOTICES.txt`.
`tools/Update-RustNotices.ps1` regenerates the bundle from locally restored Cargo
sources. Tests and documentation use public or synthetic inputs.
