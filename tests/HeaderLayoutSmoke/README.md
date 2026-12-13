# Targeted PNG titlebar layout

```powershell
dotnet run --project tests/HeaderLayoutSmoke/HeaderLayoutSmoke.csproj -c Release
```

The test loads three original PNG fixtures using the real preview pipeline: a short name, `ice_screenshot_20260823-233859.png`, and a deliberately very long name. It measures 36 native WPF scenarios across window widths 520/700/1040, light/dark themes, and 100%/125% text size.

Assertions verify a complete ordinary filename where it physically fits, center-when-possible/left-clamped title placement, safe ellipsis for extreme names, a disabled switcher that stays visible, aligned search, refresh, pin and close controls, and native client hit tests for available commands. Full-window and titlebar-only rendered screenshots plus `measurements.json` are saved under `screenshots/`. No STEP/WebView document is loaded and application startup is detached.
