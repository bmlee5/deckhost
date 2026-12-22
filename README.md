# DeckHost

Turn a spare Android tablet into a USB-connected Stream Deck for your Windows PC.

DeckHost is a Windows tray app. It serves a small web page to the tablet over USB, using `adb reverse`, so nothing goes over Wi-Fi. It never needs administrator rights. The full design is in [SPEC.md](SPEC.md).

> **Status: milestone M3 of 4.** All host features work: system stats, weather, app/folder/URL launchers, Pomodoro, Lock/Sleep/Display off, mic mute, a per-app volume mixer, media controls, per-app profiles, hotkeys and text snippets. The tablet UI comes in M4. For now, **Tray → Open debug page** gives a test page with a button for every action and a live view of the state.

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
| `allowlist.json` | Apps, folders, URLs, hotkeys and snippets the deck may use. Change it only through **Tray → Allowlist**. Snippet text is encrypted for your Windows account (DPAPI) and only works on this PC. |
| `deck.json` | Tile layouts and per-app profiles. Edit it by hand, then use **Tray → Reload deck.json**. |
| `settings.json` | adb path, tablet serial, weather location (default Aurora, CO 80016), Pomodoro lengths (default 25/5). Change these from the Tray. |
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

`appProfiles` switches the deck to a profile when that app comes to the front (the exe name is not case-sensitive). The switch waits 200 ms so a quick Alt+Tab doesn't flicker the tablet. If the app in front runs as administrator, the deck shows the default profile. `profile.lock` keeps the current profile until you tap it again.

## Hotkeys and snippets

**Tray → Allowlist → Add hotkey...** records a shortcut when you press it. Windows grabs some Win+ shortcuts before the dialog sees them; untick "Record" and type those instead, for example `Win+Shift+S`. Ctrl+Alt+Del and Win+L can't be used (use the Lock PC action instead).

**Add snippet...** stores up to 2,000 characters of text. Tapping it pastes the text into the window in front. It does this by putting the text on the clipboard, pressing Ctrl+V and then putting your previous clipboard text back after 300 ms. The snippet is kept out of clipboard history (Win+V) and cloud clipboard. If you copy something yourself within those 300 ms, your copy is kept.

Hotkeys and snippets are refused, and nothing is typed, when:

- the window in front runs as administrator (`ADMIN`),
- you are holding Ctrl, Alt, Shift or Win (`RELEASE KEYS`),
- the window in front changed between your tap and the send (`FOCUS CHANGED`),
- the PC is locked.

From the debug page in a PC browser, the hotkey goes to the browser itself, because the browser is the window in front.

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
- Clipboard restore after a snippet paste only restores text. If an image or files were on the clipboard, they are gone after a snippet paste.
- The mixer shows apps that have an audio session on the default output device. Changing the default device in Windows moves the mixer to it on the next refresh (1 s).
- Media controls work with apps that report to Windows media controls (Spotify, browsers, most players).
- Other Windows user sessions on the same PC can reach `127.0.0.1`. The hashed device token is the only thing that authenticates the tablet.
- Apps installed from the Microsoft Store can't be added to the allowlist in v1. Neither can apps that need launch arguments (for example Discord's `Update.exe --processStart`).
