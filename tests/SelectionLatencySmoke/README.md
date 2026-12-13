# Selection scheduling regression

```powershell
dotnet run --project tests/SelectionLatencySmoke -c Release
dotnet run --project tests/SelectionLatencySmoke -c Release -- --explorer
```

Exercises the production App event/fallback scheduling state with a deterministic
clock: a recent fallback cannot delay a new selection, duplicate notifications
do not postpone its deadline, pending events survive in-flight completion, a
1,000-event storm remains within the existing steady RPC budget, and no-event
idle polling remains unchanged. It also checks the actual preview's adaptive
navigation coalescing for raster, document, archive, spreadsheet, text and CAD
formats, first opening and Hide.

The default mode starts no application Startup, keyboard hook, tray icon,
Explorer window, source file or decoder process. It isolates scheduling
correctness rather than measuring Shell/COM latency.

`--explorer` additionally opens one exclusively owned Explorer with original
synthetic text files. It invokes the production keyboard callback as data after
a COM selection, with only its own WinEvent hook and fallback timer disabled.
This verifies the passive wake, actual Shell selection read, key pass-through,
coalescing, origin guards and stacking without installing a global keyboard
hook, injecting a key, or modifying any existing Explorer window or view setting.
The photo-folder benchmark separately measures navigation of the real folder.
