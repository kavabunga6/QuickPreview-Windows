# First visible frame regression

```powershell
dotnet run --project tests/FirstShowSmoke/FirstShowSmoke.csproj -c Release
```

The WPF integration test samples the first actually visible `CompositionTarget.Rendering` frame. Generated portrait/landscape images and text must already have their content, final window size, and resolved metadata at that frame. It also checks cancellation before preparation finishes and replacement of a pending request.

Fresh, previously unshown PDF, STL and XLSX windows ensure delayed showing does not prevent cold browser initialization/resume. The spreadsheet case checks the actual rendered cell from an original minimal generated workbook. Frame checks cover the main window, resize, maximize/restore, and Settings, including transparent exterior pixels and partially transparent antialiased edges; the maximized check samples the visible work-area corner outside the invisible resize border.

A decoder semaphore holds a real image request long enough to verify the delayed loading hint in an already visible window, without relying on machine speed. These cases explicitly clear the decoded-image cache so they exercise a cache miss. Fast replacement, closing during preparation, and an initially hidden window must never reveal a stale hint.

Use `-- --skip-browser` only for diagnosing the first-frame checks independently. Normal app startup is detached, so the test does not install a global hook, normalize startup registry settings, or change user settings. A normal complete run reports 39 assertions.
