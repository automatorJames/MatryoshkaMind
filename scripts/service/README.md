# MatryoshkaMind as a service

A Release build running as a Windows service and serving **http://localhost:5217**, published again after every change.

| | |
| --- | --- |
| App | `C:\MatryoshkaMind\app\` (a `dotnet publish -c Release`) |
| Service | `MatryoshkaMind`, running as you, starting with Windows |
| Data | `%LOCALAPPDATA%\MatryoshkaMind\`: sessions, glossary, settings, the library index, the About-me profile |
| Settings | Everything in the app's Settings page; only `--urls` is on the service's command line |
| Network | localhost only (no firewall rule): it reads your files and drives Claude as you, so it never listens on the network. A second localhost port, 5219, is for the Cloudflare tunnel and needs a password ([Remote access](#remote-access)) |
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

## Remote access

Reach the service from your phone or another computer through a **Cloudflare Tunnel**, the same tunnel (and cloudflared service) as GenolythExternal, with **Cloudflare Access** in front as an outer gate. Same instance, same data: there's nothing extra to install here.

```
browser ──https──▶ Cloudflare (Access: email PIN) ──tunnel──▶ cloudflared ──▶ http://localhost:5219 (password)
```

- The service listens on two loopback ports: **5217**, yours, which never asks for anything, and **5219**, the tunnel's, where every request needs a sign-in. Which port a request arrives on is the whole test, so nothing a visitor sends can make a tunnel request look local. (A development run uses 5218 and 5220; `MM_REMOTE_PORT` overrides.)
- Turn it on in **Settings → Remote access** on this computer: tick *Allow remote access* and set a password (12 characters or more). Until both are done, 5219 turns everyone away. The password and the switch can only be set locally; signed in remotely, you can only switch remote access off or sign every remote session out.
- A sign-in lasts 30 days. Changing the password, or *Sign out every remote session*, ends them all. Five wrong passwords from one address lock it out for 15 minutes.
- The tools our Claude processes use (`/mcp`) are never served on 5219.

### In Cloudflare

1. **Public hostname**: Zero Trust → Networks → Tunnels → the existing tunnel (GenolythExternal's) → Edit → **Public Hostname** → *Add a public hostname*: a subdomain such as `mind`, your domain, service type **HTTP**, URL `localhost:5219`. WebSockets (which the live UI runs over) are on by default.
2. **Access**: Zero Trust → Access → Applications → *Add an application* → **Self-hosted**: application domain `mind.<your domain>`, identity provider One-time PIN, and a policy: **Allow**, include **Emails** → your own address only.
3. **Caching** (optional): your domain → Caching → Cache Rules: hostname equals `mind.<your domain>` → **Bypass cache**.

### On a phone

The layout narrows to one column, with the sessions list behind ☰. To unpack a phrase, long-press to select it (drag the handles to adjust), and a bar along the bottom offers *Explain simply*, *Ask…* and every mode; tap one. Tap an unpacked phrase to fold or unfold its card.
