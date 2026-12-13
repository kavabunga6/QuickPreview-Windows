# Recent rendered-preview cache

```powershell
dotnet run --project tests/RenderedCacheSmoke/RenderedCacheSmoke.csproj -c Release
```

Headless checks use only original generated files and tiny frozen bitmaps.
They cover repeat-hit object identity, two-entry LRU behavior, trimming three entries
to two when hidden, a reduced test pixel budget, case-insensitive Windows paths, modified/replaced files,
changes during decoding, cancellation, mutable images, concurrent access,
explicit clearing and released source-file handles. No native windows,
keyboard hooks, installed application or user files are used.
