Headless native technical/model protocol smoke. Uses only synthetic/generated
fixtures; selected binaries are inspected as data. The optional EVTX fixture
exports an empty log with mutually exclusive predicates, without copying events.
It uses the actual production Job implementation via reflection and verifies its
1 GiB / one-process / below-normal / 25% system CPU / kill-on-close policy.

```powershell
dotnet run --project tests/RustFormatsSmoke -c Release -- --rust native/image-worker-rust/target/release/quickpreview-image-worker.exe --output artifacts/rust-formats-smoke
```

The output contains a JSON report, explicit skips (if Windows refuses symlink
creation or empty EVTX export), and generated fixtures for inspection. Each run
uses new session/fixture directories; child sessions are cleaned and no existing
input directory is removed. Source hashes and modification times are checked for
the semantic fixtures. Large rejection fixtures check size/time without reading
128 MiB merely to hash a file which the worker must reject by metadata.

3D assertions cover validation and companion indexing, not tessellation or camera
framing: those remain in the application's existing JS/WASM/WebView renderer.
This correctness suite is not a performance benchmark.
