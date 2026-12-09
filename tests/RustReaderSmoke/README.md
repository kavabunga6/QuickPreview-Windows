# Native reader protocol smoke

Run from the checkout, after building the release Rust worker:

```powershell
dotnet run --project tests/RustReaderSmoke -c Release -- <checkout-absolute-path> [worker-exe-absolute-path]
```

The headless harness generates only test data and uses the production Job Object through reflection. Every fresh child blocks on the containment marker, runs with the production CPU, memory, process and priority limits, and has a 20 second deadline. It does not initialize the application or its Explorer hooks. Outputs are bounded, source SHA-256 hashes must remain unchanged, and sessions are removed after the process has exited. The final JSON report is in `artifacts/rust-reader-smoke/result.json`.

Coverage includes text BOM encodings, JSON/XML, quoted CSV/TSV, ZIP/7z/RAR/TAR/gzip/bzip2/XZ and encrypted-header fallback, OOXML/ODF paragraphs and slide ordering, spreadsheet grid/styles/merges/custom number formats and BIFF8, EPUB/EML/MSG/RTF/ICS/VCF, XML DTD/depth/entry limits, and marker/job-close behavior. Real archive and XLS fixtures reuse the existing smoke suites, with their original attribution files. Legacy DOC/PPT remain explicit fallback cases. This checks parsed payloads; it does not claim to verify first visible frame time or native UI rendering.

Spreadsheet numeric cells intentionally carry `RawValueKind`, `RawValue`, `FormatCode`, and `Date1904` alongside the ordinary cell fields. The host applies its existing Excel number formatter before rendering, so custom units, percentages and date epochs survive the native transport. The smoke verifies the lossless raw transport; `SpreadsheetSmoke` separately verifies formatted values and the actual WPF/WebView2 rendering.
