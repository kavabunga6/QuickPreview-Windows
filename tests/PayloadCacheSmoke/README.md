# Parsed-payload cache regression

```powershell
dotnet run --project tests/PayloadCacheSmoke -c Release
dotnet run --project tests/PayloadCacheSmoke -c Release -- --bridge
```

Headless checks use only generated text/JSON fixtures. Application Startup,
Explorer hooks and the installed previewer are not involved. A held production
decoder gate proves that a populated cache returns without calling its factory.

Coverage includes every supported payload kind, excluded model/PDF/image kinds,
independent JsonDocument ownership, Windows path casing, LRU and byte limits,
timestamp/length/creation-version invalidation, modification during a factory,
failed/unsupported/canceled results, concurrent consumers and source handles.
Only immutable UTF-8 bytes are retained. The suite does not assert latency
thresholds or claim format-specific performance improvements.

`--bridge` also calls the real native text bridge with the built worker, verifies
cache reuse while its production gate is held, backend-off fallback, source
changes and unlocked sources. The native worker must be built first.

Source files are hashed before/after ordinary cache operations. Explicit source
changes in invalidation tests affect only the test's own generated fixtures.
