# MatryoshkaMind as a service

A Release build running as a Windows service and serving **http://localhost:5217**, published again after every change.

| | |
| --- | --- |
| App | `C:\MatryoshkaMind\app\` (a `dotnet publish -c Release`) |
| Service | `MatryoshkaMind`, running as you, starting with Windows |
| Data | `%LOCALAPPDATA%\MatryoshkaMind\`: sessions, glossary, settings, the library index, the About-me profile |
| Settings | Everything in the app's Settings page; only `--urls` is on the service's command line |
| Network | localhost only (no firewall rule): it reads your files and drives Claude as you, so it never listens on the network |
| Log | the Application event log, source `MatryoshkaMind` |

It runs as your account rather than a service account: it drives Claude Code with your Claude sign-in
(`%USERPROFILE%\.claude`), reads your library folders (`My Drive`), and keeps its data in your profile. If your Claude
sign-in expires, run `claude auth login` in a terminal; the service picks it up on its next request.

## Set up (once)

```powershell
.\scripts\service\publish.ps1            # build to C:\MatryoshkaMind\app
.\scripts\service\install-service.ps1    # elevated: asks for your Windows password, installs and starts it
```

The install gives your account the right to log on as a service and lets it start and stop `MatryoshkaMind` without
elevation. A change of your Windows password needs the service's changed too (Services, MatryoshkaMind, Log On; or
uninstall and install again).

## Publish a change

```powershell
.\scripts\service\publish.ps1    # stop if running, publish, start again if it was running
```

If answers are being generated, the publish waits for them (up to two minutes) rather than cutting them off, and
gives up without changing anything if they're still going; `-Force` publishes anyway (they're saved as *Stopped*).

## Day to day

- `Start-Service MatryoshkaMind` / `Stop-Service MatryoshkaMind` (no elevation), Services, or your hotkey. It starts
  with Windows. A stop is graceful and quick (10 s at most): running Claude jobs are stopped and their passages saved
  as *Stopped*, with *Regenerate* on them.
- **One instance per data folder.** An instance refuses to start on a data folder another is using (`instance.lock`
  in it). A debugging session (Visual Studio or `dotnet run`, http://localhost:5218) is the *Development* instance and
  uses its own `%LOCALAPPDATA%\MatryoshkaMind.Dev`, so it runs side by side with the service.
- Library document chips open in the browser (`/library/doc/<id>`): text shows inline, Word files download. A service
  can't open desktop apps on your screen.
- Uninstall: `uninstall-service.ps1` (elevated), then delete `C:\MatryoshkaMind` if you're done with it. Your data in
  `%LOCALAPPDATA%\MatryoshkaMind` stays.
