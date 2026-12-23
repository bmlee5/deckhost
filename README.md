# DeckHost

| Deck | Mixer | Tools |
| :---: | :---: | :---: |
| ![DeckHost Deck view — app launcher tiles, system stats, weather, and media controls](screenshots/Screenshot_20261222-193703_Chrome.jpg) | ![DeckHost Mixer view — microphone, master, and per-app volume controls](screenshots/Screenshot_20261222-193852_Chrome.jpg) | ![DeckHost Tools view — Pomodoro timer, media controls, power actions, and weather](screenshots/Screenshot_20261222-193902_Chrome.jpg) |

Turn a spare Android tablet into a USB-connected Stream Deck for your Windows PC.

DeckHost is a Windows tray app. It serves a small web page to the tablet over USB, using `adb reverse`, so nothing goes over Wi-Fi. It never needs administrator rights. The full design is in [SPEC.md](SPEC.md).

> **Status: v1 complete (milestone M4 of 4).** Host features: system stats, weather, app/folder/URL launchers, Pomodoro, Lock/Sleep/Display off, mic mute, a per-app volume mixer, media controls, per-app profiles, hotkeys and text snippets. The tablet app is served at `http://127.0.0.1:8787`. **Tray → Open debug page** still gives a test page with a button for every action and a live view of the state.

## Requirements

- Windows 11 (Windows 10 22H2 should work but isn't the main target), x64
- [.NET 10 Desktop Runtime and ASP.NET Core Runtime](https://dotnet.microsoft.com/download/dotnet/10.0). If they're missing, Windows shows a download prompt the first time you start DeckHost.
- [Android platform-tools](https://developer.android.com/tools/releases/platform-tools) (`adb.exe`). DeckHost finds it on `PATH`, in the Android SDK folder or in the WinGet links folder, or you can set the path in Settings.

## Install (double-click)

Double-click **`Install DeckHost.cmd`** in this folder. It does four things:

1. Builds a Release copy into `%LOCALAPPDATA%\Programs\DeckHost`. No admin rights are needed.
2. Adds **DeckHost** shortcuts to the Desktop and the Start menu.
3. Points **Start with Windows** at the installed copy, if you had it turned on.
4. Starts DeckHost.

After that, start DeckHost from the shortcut and stop it with **tray icon → Exit**. To update after pulling new code, exit DeckHost and double-click the installer again. Your pairing, allowlist and `deck.json` stay where they are.

## Build and run (development)

```powershell
dotnet build DeckHost.slnx
dotnet test DeckHost.slnx
node --test "tests/client/*.test.js"
dotnet run --project src/DeckHost
```

Your data lives in `%LOCALAPPDATA%\DeckHost`:

| File | What it holds |
|---|---|
| `devices.json` | Paired tablets (only a hash of each token) |
| `allowlist.json` | Apps, folders, URLs, hotkeys and snippets the deck may use. Change it only through **Tray → Allowlist**. Snippet text is encrypted for your Windows account (DPAPI) and only works on this PC. |
| `deck.json` | Tile layouts and per-app profiles. Use **Tray → Edit deck layout...**, or edit it by hand and use **Tray → Reload deck.json**. |
| `settings.json` | adb path, tablet serial, weather location (default Aurora, CO 80016), Pomodoro lengths (default 25/5). Change these from the Tray. |
| `logs\` | Daily logs, 7 days kept. Tokens, PINs and snippet text are never logged. |

### Layout editor

**Tray → Edit deck layout...** shows the tablet's 4×3 grid for each profile.

- Click a tile, pick an action from the list on the right (search box, then Enter or double-click), and change its label if you like.
- Drag a tile onto another to swap them. **Clear tile** empties it.
- **Add app...** adds a Start-menu app to the allowlist and puts it on the selected empty tile.
- The profile bar adds, copies, renames and deletes profiles, and picks the default.
- The **Auto-switch rules** tab sets which app (or window title) switches the tablet to which profile.
- **Save** checks everything first, then the tablet updates right away. The previous file is kept as `deck.backup.json`. Saving rewrites the file, so comments you typed into deck.json by hand are not kept.

### deck.json example

To add an app, open **Tray → Allowlist → Add app...**. It lists your taskbar pins first, then every Start-menu and Microsoft Store app, with their icons. Type part of the name (for example `word` or `chrome`), press Enter, and confirm the tile label. DeckHost then offers to copy the new action ID for `deck.json`. If an app isn't listed, use **Browse for .exe...** in the same window. Start-menu shortcuts that need launch options (for example Discord's or Python's module docs) aren't listed, because DeckHost never launches with arguments.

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

Web apps such as Google Meet all run inside `chrome.exe`, so a rule can also look at the window title:

```json
"appProfiles": [
  { "exe": "Zoom.exe", "profile": "meeting" },
  { "exe": "chrome.exe", "title": "Meet - ", "profile": "meeting" }
]
```

- `title` matches text anywhere in the title of the window in front. Case doesn't matter, and any dash matches any dash (Meet writes "Meet – abc-defg-hij" with an en dash).
- With both `exe` and `title`, both must match. With only `title`, any app matches.
- Title rules are checked before exe-only rules, so the rule above wins over a plain `chrome.exe` rule.
- Switching browser tabs counts as a change, with the same 200 ms wait.
- DeckHost reads window titles only when at least one title rule exists. It never logs them, stores them or sends them to the tablet.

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
8. In Chrome, open `http://127.0.0.1:8787`, pair (see below), then use Chrome's menu → **Add to Home screen** (or **Install app**). Start DeckHost from that icon: it opens full screen in landscape. Use Chrome, not Samsung Internet.
9. Plug the tablet into a USB-C or USB 3 port on the PC so it gets enough charging current.
10. Optional: [Fully Kiosk Browser](https://www.fully-kiosk.com/) locks the tablet to the deck. Set the start URL to `http://127.0.0.1:8787`, turn **on** "Reload on network error", and leave **Remote Administration** and the **REST API** **off**.

## Pairing

Tray → **Pair a tablet...** opens pairing for 120 seconds and shows a 6-digit PIN. Enter it on the tablet. After 5 wrong PINs, pairing is locked for 15 minutes. To unpair a tablet right away, use Tray → **Devices...** → Revoke.

## Using the tablet

The left column is a dashboard:

- **Clock card**: the PC's name, a status dot and badge (LIVE, STALE, PC LOCKED, OFFLINE), the time with seconds, the date and the weather (high and low).
- **System card**: CPU, memory and disk bars, plus live CPU and network graphs covering the last two minutes. Tap it to open Task Manager on the PC (not while the PC is locked). If Windows asks for permission, answer on the PC.
- **Media card**: what is playing and in which app, previous / play-pause / next, master volume (mute, -10%, +10%) and a mic mute button.

If the screen is too short for all three cards (for example with Chrome's address bar showing), swipe the left column up and down. A swipe that starts on a button doesn't press it.

On the right are three tabs, the profile chip and **NIGHT DIM**:

- **DECK**: the 12 tiles of the current profile from `deck.json`. The profile follows the app in front of the PC. Tap the profile chip to lock it to the current profile (tap again to unlock). App tiles show the app's real icon, taken from the approved program file. Other tiles get a colored icon for what they do.
- **MIXER**: the microphone and every app that is playing audio (with its icon), each with **-10%**, **+10%** and **MUTE**. Apps appear and disappear by themselves.
- **TOOLS**: Pomodoro (Focus, Reset, Skip), Night Dim, media controls, Mic, Lock PC, Sleep (on PCs that support it), Display Off and a weather refresh.

An action fires when you lift your finger inside the tile. Slide off the tile to cancel. What the tile tells you:

| Tile shows | Meaning |
|---|---|
| Blue flash | Your touch registered (the tablet has no vibration) |
| Grey bar at the bottom | Sent, waiting for the PC |
| **TAP AGAIN** (red) | Lock, Sleep and Display Off need a second tap within 3 seconds |
| **NOT SENT** (red) | The PC wasn't connected; nothing happened |
| **CHECK PC** (amber) | The PC didn't answer in time, so the tap may or may not have run. It clears by itself when the connection comes back and the PC confirms. Otherwise the next tap just clears it, so nothing ever runs twice by accident. |
| **ADMIN**, **RELEASE KEYS**, **FOCUS MOVED**, **CHANGED**, **PC LOCKED** (amber, 1.5 s) | The PC refused, for the reason shown |

The status badge reads **LIVE**, **STALE** (connected but the PC stopped answering for over 2 seconds; mic and mixer controls dim), **PC LOCKED** or **OFFLINE**. After 1.5 seconds offline the screen shows **OFFLINE**, or **PC ASLEEP** after you put the PC to sleep from the tablet. It reconnects by itself. If the page is reloaded while the PC is away, it shows **WAITING FOR PC** and retries every 3 seconds. When a Pomodoro session or break ends, the whole screen flashes until you tap it.

## Known limitations

- A hostile PC that holds an authorized ADB key is out of scope. The dedicated, factory-reset tablet is what you trust.
- The check for held-down modifier keys before sending input is best effort. Some apps reject injected input, such as games with anti-cheat or apps with low-level keyboard hooks.
- Clipboard restore after a snippet paste only restores text. If an image or files were on the clipboard, they are gone after a snippet paste.
- The mixer shows apps that have an audio session on the default output device. Changing the default device in Windows moves the mixer to it on the next refresh (1 s).
- Media controls work with apps that report to Windows media controls (Spotify, browsers, most players).
- Other Windows user sessions on the same PC can reach `127.0.0.1`. The hashed device token is the only thing that authenticates the tablet.
- Apps that only work with launch arguments can't be added (DeckHost never passes arguments). Microsoft Store apps (new Teams, new Outlook, Claude...) and Squirrel apps such as Discord and Slack work.
