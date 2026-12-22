# DeckHost

Turn a spare Android tablet into a USB-connected Stream Deck for your Windows PC.

DeckHost is a Windows tray app. It serves a small web page to the tablet over USB, using `adb reverse`, so nothing goes over Wi-Fi. It never needs administrator rights. The full design is in [SPEC.md](SPEC.md).

> **Status: milestone M1 of 4.** The host, security layer and USB link work. The tablet UI and the actual deck actions (audio, media, launchers, hotkeys) come in M2–M4. For now, `/debug.html` is a test page you can use to pair and connect.

## Requirements

- Windows 11 (Windows 10 22H2 should work but isn't the main target), x64
- [.NET 10 Desktop Runtime and ASP.NET Core Runtime](https://dotnet.microsoft.com/download/dotnet/10.0). If they're missing, Windows shows a download prompt the first time you start DeckHost.
- [Android platform-tools](https://developer.android.com/tools/releases/platform-tools) (`adb.exe`). DeckHost finds it on `PATH`, in the Android SDK folder or in the WinGet links folder, or you can set the path in Settings.

## Build and run

```powershell
dotnet build DeckHost.slnx
dotnet test DeckHost.slnx
dotnet run --project src/DeckHost
```

Your data lives in `%LOCALAPPDATA%\DeckHost`:

| File | What it holds |
|---|---|
| `devices.json` | Paired tablets (only a hash of each token) |
| `allowlist.json` | Apps, folders and URLs the deck may launch. Change it only through **Tray → Allowlist**. |
| `deck.json` | Tile layouts and per-app profiles. Edit it by hand, then use **Tray → Reload deck.json**. |
| `settings.json` | adb path and tablet serial |
| `logs\` | Daily logs, 7 days kept. Tokens, PINs and snippet text are never logged. |

### deck.json example

Each tile points to an allowlist ID. Copy IDs with **Allowlist → Copy id**. Paths, URLs and key combos are never written in `deck.json`.

```json
{
  "version": 1,
  "defaultProfile": "default",
  "profiles": [
    { "id": "default", "name": "Default", "tiles": [
      { "slot": 0, "label": "VS Code", "action": "app.vs-code" },
      { "slot": 1, "label": "Mail", "action": "url.mail" }
    ] },
    { "id": "code", "name": "Coding", "tiles": [] }
  ],
  "appProfiles": [ { "exe": "Code.exe", "profile": "code" } ]
}
```

Slots 0–11 fill the 4×3 grid from left to right, top to bottom. Labels can be at most 12 characters.

## Tablet setup (Samsung Galaxy Tab A 8.0, 2019)

1. Update the tablet to Android 11 and update Chrome from the Play Store.
2. Settings → About tablet → Software information → tap **Build number** 7 times to unlock Developer options.
3. Developer options: turn on **USB debugging** and **Stay awake while charging**.
4. On the PC, install the Samsung Android USB Driver if Windows Update doesn't install it for you. This one-time step may need admin; DeckHost itself never does.
5. Connect the tablet over USB and tap **Allow** on the USB debugging prompt. The tray should show "Tablet connected".
6. Battery → More battery settings → turn on **Protect battery** (stops charging at 85%). The tablet stays plugged in all the time.
7. Battery → Background usage limits → add Chrome to **Never sleeping apps**.
8. In Chrome, open `http://127.0.0.1:8787`. From M4 on, use **Add to Home screen** in Chrome (not Samsung Internet).
9. Plug the tablet into a USB-C or USB 3 port on the PC so it gets enough charging current.

## Pairing

Tray → **Pair a tablet...** opens pairing for 120 seconds and shows a 6-digit PIN. Enter it on the tablet. After 5 wrong PINs, pairing is locked for 15 minutes. To unpair a tablet right away, use Tray → **Devices...** → Revoke.

## Known limitations

- A hostile PC that holds an authorized ADB key is out of scope. The dedicated, factory-reset tablet is what you trust.
- The check for held-down modifier keys before sending input is best effort. Some apps reject injected input, such as games with anti-cheat or apps with low-level keyboard hooks.
- Clipboard restore after a snippet paste only restores text.
- Other Windows user sessions on the same PC can reach `127.0.0.1`. The hashed device token is the only thing that authenticates the tablet.
- Apps installed from the Microsoft Store can't be added to the allowlist in v1. Neither can apps that need launch arguments (for example Discord's `Update.exe --processStart`).
