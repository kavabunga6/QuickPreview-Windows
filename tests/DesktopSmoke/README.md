# Desktop preview smoke test

Run on an unlocked Windows desktop with Explorer running:

```powershell
dotnet run --project tests/DesktopSmoke/DesktopSmoke.csproj -c Release
```

The test uses the real desktop Shell view because folder-window enumeration cannot reproduce it. It creates two uniquely named text files in the current user's desktop directory and checks the production asynchronous Space opening path, selected filesystem path, origin identity/lifetime, close/reopen, selection updates, native navigation, and the normal Space behavior in filename editing and unrelated applications.

The fixture temporarily changes foreground and desktop selection. It restores the original selection/foreground and removes only its two own files in `finally`. Do not interact with the desktop or run other foreground-sensitive UI tests while it executes. A successful run reports 20 assertions.
