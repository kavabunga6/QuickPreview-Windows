# Read-only folder preview

```powershell
dotnet run --project tests/FolderPreviewSmoke/FolderPreviewSmoke.csproj -c Release
```

The native WPF integration test creates an original folder with more than 24 entries, verifies plain labels and a folder flag, virtualization and access to the last row, and captures light/dark layouts at widths 520/1040 and text scales 100%/125%.

The test replaces the Shell launcher with a counter. It previews a harmless CMD comment via Enter and double-click, verifies that Backspace restores the selected row, and checks that a shortcut cannot open. It also checks empty folders, the visible disabled PNG switcher, and the asynchronous SVG source probe. Events are routed inside WPF without activating the window. Application startup is detached. No global keyboard hook is installed.
