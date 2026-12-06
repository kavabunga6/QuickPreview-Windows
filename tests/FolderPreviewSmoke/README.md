# Read-only folder preview

```powershell
dotnet run --project tests/FolderPreviewSmoke/FolderPreviewSmoke.csproj -c Release
```

The native WPF integration test creates an original folder with more than 24 entries, verifies complete plain-string rows, virtualization and access to the last row, and captures light/dark layouts at widths 520/1040 and text scales 100%/125%.

An own CMD fixture only writes an own marker if accidentally executed. Double-click and Enter/Space routed through its real ListViewItem must leave that marker absent and keep the preview on the root folder. The test also covers empty folders, hidden unavailable PNG representation controls, and a working SVG visual/source switch. Normal app startup is detached; no global hook or autostart registry mutation occurs.
