# DeckHost — Specification

**Spec rev 2.2 · Product v1**

_Rev 2.2: `appProfiles` rules may match the foreground window title (`title`: case-insensitive substring, all dashes equal; with `exe` both must match; title rules win over exe-only rules) so browser apps such as Google Meet can switch profiles. Title changes of the foreground window (`EVENT_OBJECT_NAMECHANGE`) trigger the same 200ms debounce without being able to postpone it. Titles are read only when a title rule exists, via `GetWindowText`, and are never logged, stored or published._
_Rev 2.1: dashboard redesign. Graphite glass theme replaces pure black (the tablet is LCD, so no burn-in concern); a side column (clock with seconds, weather, system meters with CPU/network sparklines, now-playing with transport and master volume) sits beside the tabbed 4×3 grid; tiles show the real app icon from the PC's executable (ppIcons, mixerIcons topics, PNG data URIs only, exe paths never sent) or a colored built-in glyph._
_Rev 2.0 (M4 build): tablet client shipped. A CHECK PC tile is always dismiss-only on the next tap (never re-fires), whether or not the host restarted; an unanswered TAP AGAIN is dropped when the socket closes; the client registers an action before sending it; a 4409 (opened in another tab) stops auto-reconnect until tapped. M4 browser checks are automated (headless Chrome over CDP) except those that need the physical tablet or PC power._
_Rev 1.9 (M3 build): injection target captured when the tap arrives and re-checked right before `SendInput` (`FOCUS_CHANGED` on drift); navigation keys always sent as extended scan codes; snippets ≤2,000 chars, DPAPI-encrypted; mixer actions take `args {key}` (`BAD_ARGS`); auto-profile debounced 200ms, with elevated windows → default profile._
_Rev 1.8: Display Off (lock + monitor off) is offered on every PC, not only on Modern Standby machines._

_Rev 1.7 (M2 build): §8 protocol reference added; unstamped actions count as stale; host also enforces the 200ms confirm gap; host action timeout 4.5s (so a TIMEOUT result beats the client's 5s timer); Sleep replies before suspending; lock detection = SessionSwitch + input-desktop probe; weather default Aurora, CO 80016._
_Rev 1.6 (M1 build): pairing travels in the first WebSocket frame, so HTTP serves only static GET/HEAD; `adb start-server` retries at most once per minute; "trusted location" defined precisely._

A non-admin Windows 11 (Windows 10 22H2 best-effort) .NET 10 LTS system tray host plus an embedded, lightweight English web client that turns a dedicated, factory-reset Android tablet into a HOME-only, USB-only Stream Deck.

**Reference tablet:** Samsung Galaxy Tab A 8.0 (2019, SM-T290/T295), updated to Android 11 (One UI 3.1), current Google Chrome. Screen 1280×800 @ ~1.33 DPR (≈960×600 CSS px). No vibration motor.

**DEFERRED TO v1.1 (DO NOT SCAFFOLD IN v1):** Wi-Fi/LAN fallback, Work Mode, multi-host switching/ports, ARM64 builds, elevated/uiAccess injection, native obs-websocket, Windows Store (AUMID) app launches, visual layout editor.

---

## 1. Runtime, Architecture & Transport

- Target `net10.0-windows10.0.19041.0`, published framework-dependent (x64) so Windows Update patches Kestrel. Rely on the native .NET apphost missing-runtime dialog (no custom pre-Main runtime check).
- Single WinForms tray app (`DeckHost`) + embedded ASP.NET Core Kestrel (`FrameworkReference Microsoft.AspNetCore.App`). Guard startup with a per-user single-instance mutex (`Local\DeckHost.<userSID>`). Optional autostart via the per-user `HKCU\Software\Microsoft\Windows\CurrentVersion\Run` key (no admin).
- Bind Kestrel on `127.0.0.1:8787` only (no `[::1]` bind; `adb reverse` uses IPv4 loopback) with `SocketOptionName.ExclusiveAddressUse` via `SocketTransportOptions.CreateBoundListenSocket`. If binding fails, show a loud Tray error (`Port 8787 in use - NOT SAFE`) and never auto-switch ports. The port is injectable for tests only; never switched at runtime. Serve static assets with `Cache-Control: no-store`.
- Canonical origin is `http://127.0.0.1:8787`. Requests with `Host: localhost:8787` or `[::1]:8787` get a 302 redirect to the canonical origin (service worker and `localStorage` are per-origin).
- Interop: `NAudio.Wasapi` for audio; `CsWin32` source generation for Win32 APIs (`SetWinEventHook`, `GetWindowText`, `OpenProcess`, `GetTokenInformation`, `GetForegroundWindow`, `GetAsyncKeyState`, `SendInput`, `LockWorkStation`, `GetPwrCapabilities`, `SetSuspendState`, `PostMessage`/`WM_SYSCOMMAND`/`SC_MONITORPOWER`, `WinVerifyTrust`, `OpenInputDesktop`/`GetUserObjectInformation`, PDH, `GlobalMemoryStatusEx`). Session lock/unlock comes from `SystemEvents.SessionSwitch`, which wraps `WTSRegisterSessionNotification`. No hand-written P/Invoke.
- `AdbTracker`: Auto-detect `adb.exe` (PATH, `%LOCALAPPDATA%\Android\Sdk\platform-tools`, Tray path override) and run `adb start-server` whenever the ADB endpoint is closed (at startup and on reconnect, at most once per 60s). ADB endpoint is configurable (default `127.0.0.1:5037`) so tests can point it at a mock ADB server. Maintain a persistent socket using `host:track-devices` (no periodic `adb.exe` polling, no `shell:` calls). Re-apply `reverse:forward:tcp:8787;tcp:8787` (via `host:transport:<serial>`) on device attach, `WM_POWERBROADCAST` resume, or whenever a 30s `reverse:list-forward` check detects the mapping vanished. Reconnect with backoff and surface `ADB not found` / `Unauthorized device` / `No device` / `Connected` in the Tray.
- Protocol: Versioned JSON over WebSocket (`v: 1`). Initial `snapshot` carries `bootId` (per-start GUID) and full state; incremental `delta` carries monotonic `seq` (client resyncs on gap). Host sends a 1s `ping` carrying `tHost`. Client stamps actions with `tHost + (performance.now() - pingRecvAt)` for a host-enforced 1000ms staleness TTL (honest-client guard only).
- Split action replies: host sends an immediate receipt `ack` as soon as an action arrives (before execution; 400ms client timeout), then a `result` on completion (5s client timeout), recorded in an in-memory ring buffer of the last 20 `actionId` results so reconnecting clients can resolve outcomes without replaying.

## 2. Security Spine & Configuration

- Strictly validate `Host` and `Origin` on HTTP and WebSocket upgrades against loopback only: `127.0.0.1:8787`, `localhost:8787`, `[::1]:8787` (non-canonical ones redirect per §1).
- Static per-device token & single session: the token is sent ONLY in the first WebSocket auth frame (never HTTP headers or URL query strings). The host stores only the SHA-256 hash of each device token. One active WebSocket session per device (a new connection closes the previous one). Instant device revocation in the Tray.
- DPAPI & logging: encrypt clipboard snippets at rest with DPAPI (CurrentUser); warn users not to store passwords. The allowlist and `deck.json` stay plain JSON for readability/backup. Redact tokens, PINs, and snippet text from all logs.
- Pairing (PIN only): disabled until explicitly opened in the Tray (120s window). 6-digit PIN with global rate limiting (5 failed PINs → 15-minute global lockout, counted across windows). No QR code. The PIN travels in the first WebSocket frame (`{type:"pair"}`), and the reply carries the new device token; there is no HTTP API, and HTTP serves only static files (GET/HEAD).
- Action allowlist & pinning: executable paths, `http://`/`https://` URLs, hotkey chords, and clipboard snippets are created/edited ONLY via the Tray UI (no arguments, no UNC paths, launch with `UseShellExecute = false`; folders open via `explorer.exe <folder>` built by the host). Paths are resolved with `GetFinalPathNameByHandle` (follows links, junctions and subst drives; network results are rejected), and the path is resolved again at launch. Trusted locations are `Program Files`, `Program Files (x86)`, `System32`, `SysWOW64` and files directly in `%WINDIR%`, but not user-writable subfolders such as `Windows\Temp`. For executables outside trusted locations, support Authenticode publisher pinning (`WinVerifyTrust` + signer subject) for signed auto-updating apps (VS Code, Discord, Slack) and SHA-256 pinning for unsigned binaries; refuse mismatch with `CHANGED` until re-approved in the Tray.
- Layout & profile config (`deck.json`): tile layouts and per-app profile mappings live in `deck.json` (up to 12 tiles per profile, ≤12-char labels, foreground exe-name and/or window-title text → profile mapping), referencing allowlist IDs ONLY (never defining paths, URLs, or chords). **Edited by hand**; the Tray provides `Open deck.json` and `Reload` only. Reload validates against a JSON Schema, rejects unknown allowlist IDs, and shows clear validation errors (keeping the last good config live).
- Host-enforced confirmation: Lock, Sleep, and Display Off require a two-step host confirmation. The first call returns a one-time `confirmNonce` (3s expiry); the second must present it (reject expired or replayed nonces).
- Locked-PC policy: while the workstation is locked or on the secure desktop, allow Global Mic Mute, Media controls (play/pause/next/prev), Mixer volume/mute, and read-only telemetry; refuse Launches, Hotkeys, Snippets, and Power actions with `PC Locked`.

## 3. Plugin Contract & Built-in Plugins

- `IDeckPlugin`: `Manifest`, `Initialize(IDeckContext)`, `StateChanged` event, `StateTopics[]`, `Actions[]` (each declaring `Idempotent`, `RequiresInjection`, `AllowedWhenLocked`, `RequiresConfirm` flags so the host enforces no-retry, injection, lock and confirm guards centrally), and `ExecuteAsync(actionId, args)`. Built-in only; no dynamic plugin loading in v1.
- Built-in v1 plugins (no global `RegisterHotKey` in v1):
  1. **System & Widgets:** CPU via PDH `\Processor Information(_Total)\% Processor Utility` (use `PdhAddEnglishCounter`; Windows may be non-English), RAM via `GlobalMemoryStatusEx`, Disk active % / Network bytes/s via PDH (1–2s interval, no kernel drivers); Clock; Open-Meteo weather (geocode city once in Tray, 15-minute cache, `WEATHER STALE` on failure).
  2. **Global Mic Mute:** `AudioEndpointVolume` (default `eConsole` + `eCommunications` capture endpoints) with idempotent `setMute(bool)`, `OnVolumeNotification` live sync, and device hot-swap handling. Never render mute optimistically on the client.
  3. **Per-App Mixer & Media:** `AudioSessionManager2` (±10% step, mute, live sync; sessions grouped by process, process name/icon fallback for empty display names) + SMTC (`GlobalSystemMediaTransportControlsSessionManager`) for now-playing and play/pause/next/prev.
  4. **Auto-Profile, Hotkeys & Clipboard Snippets:** `SetWinEventHook(EVENT_SYSTEM_FOREGROUND)` with 200ms debounce; when deck.json has title rules, foreground title changes (`EVENT_OBJECT_NAMECHANGE` filtered to the foreground window's own caption) also recompute, and the title is matched then discarded (never logged or published). Pre-check foreground process integrity via `OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION)` + `GetTokenInformation(TokenIntegrityLevel)` (access denied ⇒ treat as elevated). If High integrity or above, fall back to the default profile and return `ADMIN` on injection actions. Capture the foreground `HWND` on action arrival; immediately before `SendInput`, re-verify `GetForegroundWindow()` matches (abort on drift) and check `GetAsyncKeyState` for physically held modifiers (abort with `RELEASE KEYS`). The client can pin the current profile (`PROFILE LOCK`) to suspend auto-switching.
     - Hotkey action: Tray-defined key chords sent via `SendInput` with `KEYEVENTF_SCANCODE` (+ `KEYEVENTF_EXTENDEDKEY` for arrows/navigation keys), released in reverse order; `RequiresInjection = true`, `Idempotent = false`. Win-key combos are allowed; reject `Ctrl+Alt+Del` and `Win+L` (system-reserved, use the Lock action).
     - Clipboard snippets: set `ExcludeClipboardContentFromMonitorProcessing`, `CanIncludeInClipboardHistory = 0`, `CanUploadToCloudClipboard = 0`; paste via guarded Ctrl+V; restore prior clipboard text after ~300ms (text-only restoration).
  5. **Productivity, Launchers & Power:** host-owned Pomodoro timer (survives disconnects; on completion shows a Windows toast and a full-screen tablet flash); allowlisted App/Folder/URL triggers; `LockWorkStation`; check `GetPwrCapabilities` (`AoAc`/`SystemS3`) — expose `SLEEP` (`SetSuspendState`, enabling `SeShutdownPrivilege` first) only when S3 is supported; `DISPLAY OFF` is offered on every PC (and replaces Sleep on Modern Standby machines) (`LockWorkStation` + `PostMessage(ownHiddenHwnd, WM_SYSCOMMAND, SC_MONITORPOWER, 2)` — never `SendMessage` or `HWND_BROADCAST`). Emit confirmed sleep state so the client shows `PC ASLEEP`.

## 4. Android Web Client (100% English)

- Zero-build vanilla JS + CSS. Baseline: Chrome 100+ on Android 11 (ES2017, CSS Grid/`gap`, Screen Wake Lock allowed). No frameworks, no bundler, no transpiler.
- Kiosk, outage recovery & viewport: open `http://127.0.0.1:8787`. Include `manifest.json` (`"display": "standalone"`, `"orientation": "landscape"`) and `<meta name="mobile-web-app-capable" content="yes">`. Lock root height via `window.innerHeight` on `load`, `resize`, `orientationchange`. Request `navigator.wakeLock.request('screen')` and re-acquire on `visibilitychange`. Include a minimal `sw.js` with ZERO asset caching that only intercepts failed navigations to serve an inline `WAITING FOR PC` page retrying every 3s. Document Fully Kiosk Browser (reload-on-error on, Remote Admin & REST API off) as an optional upgrade.
- Layout: dark graphite glass theme (rounded translucent cards on a charcoal gradient; LCD, so no burn-in rule). A left side column of cards: PC name + status dot + badge, clock with seconds and date, weather (icon, temperature, condition, high/low); system monitor (CPU/RAM/Disk bars, CPU and network sparklines from a client-side 2-minute history); now playing (app, title, artist, prev/play-pause/next, master volume `-`/`+`/mute and mic mute). The right side has pill tabs plus `PROFILE LOCK` and `NIGHT DIM` chips over a 4×3 grid (minimum 72×72px tiles, ≤12-char labels). Each tile shows an icon: the real app icon extracted from the allowlisted executable when available, otherwise a colored glyph per built-in action or entry kind. 3 instant tabs:
  - `DECK` — current profile's 12 tiles + `PROFILE LOCK` chip.
  - `MIXER` — per-app sessions + global mic mute (tap-only: `-10%`, `+10%`, `MUTE`, static fill bar; no range sliders).
  - `TOOLS` — Pomodoro, Lock, Sleep/Display Off, Night Dim, media transport.
  Pre-render profile layers and toggle via CSS classes. Render all dynamic strings via `textContent` only with `text-overflow: ellipsis`.
- Pairing & storage: 6-digit `type="tel"` PIN entry screen. Wrap `localStorage` access in `try/catch`; if storage is evicted or missing, route cleanly to `Pair Device`.
- Touch & tile states: `touchstart` only for `.is-pressed` feedback (must be clearly visible — the reference tablet has no haptics); fire actions on `touchend` only if the finger stayed inside tile bounds (`touchcancel` cancels), with a 350ms ghost-click lock (exempt PIN inputs) and guarded `navigator.vibrate(15)`. Show `TAP AGAIN` only after receiving host `confirmNonce` (≥200ms between taps, 3s auto-cancel).
- Timers & compact labels: no repaint on healthy 1s pings. `STALE` (dim Mic/Mixer) = socket open, no ping for >2s. `Offline` veil (`PC ASLEEP` after confirmed sleep) = socket closed for >1.5s. Tile states: `PENDING` (tap-locked across 400ms `ack` and 5s `result`), red `NOT SENT` (socket closed), amber `CHECK PC` (`ack`/`result` timeout — auto-clear on reconnect if `bootId` matches and the ring buffer resolves it; if `bootId` changed, keep amber and make the next tap dismiss-only), and 1.5s amber `ADMIN` / `RELEASE KEYS` / `CHANGED` / `PC Locked`.

## 5. Known Limitations (document in README)

- A hostile PC holding an authorized ADB key is out of scope; the dedicated factory-reset tablet is the trust anchor.
- `SendInput` modifier guard is best-effort (racy); anti-cheat/low-level-hook apps reject `LLKHF_INJECTED`; clipboard restoration is text-only.
- Other Windows sessions on the same PC can reach loopback; the hashed device token is the sole auth gate.

## 6. Tablet Setup (document in README)

- Update to Android 11 and current Chrome. Enable Developer options → USB debugging and **Stay awake while charging**.
- Windows: Samsung Android USB Driver (one-time; may need admin, often delivered by Windows Update). DeckHost itself never needs admin.
- Battery → **Protect battery** (85% cap) — the tablet stays plugged in 24/7.
- Add Chrome (or Fully Kiosk) to **Never sleeping apps**. Use Chrome, not Samsung Internet, for the Home Screen shortcut.
- Use a USB-C or USB 3 port on the PC for enough charging current.

## 7. Milestones & Milestone-Aligned Verification

An `xUnit` integration test project runs against a real Kestrel instance on an ephemeral port starting in M1; each feature is verified in the milestone that builds it.

- **M1 ✅ (2026-12-22):** WinForms Tray + Kestrel (`127.0.0.1:8787`, `ExclusiveAddressUse`, mutex, autostart) + Security Spine (Host/Origin + canonical redirect, SHA-256 static WS-frame token, single-session eviction, Tray revoke, 120s PIN pairing + lockout, Tray allowlist + Authenticode/SHA-256 pinning, `deck.json` JSON Schema reload) + `AdbTracker` + minimal `/debug` page (pair, connect, ping, one test action). Tests: port squatter fails loud; non-loopback Host/Origin, header/query tokens and unauthenticated sockets rejected; single-session eviction; revocation; 5-PIN lockout; `deck.json` unknown-ID rejection; swapped unsigned binary → `CHANGED`; UNC/args rejected; `adb reverse` recovery against a mock ADB server.
- **M2 ✅ (2026-12-22):** `IDeckPlugin` host + split `ack`/`result` + `bootId` & 20-item ring buffer + System/Weather/Launcher/Pomodoro/Power plugins (`AoAc`/`DISPLAY OFF` via `PostMessage`, `confirmNonce`, locked-PC split policy). Tests: slow action `ack` <400ms + `result` ≤5s; expired/replayed `confirmNonce`; locked PC allows mute/media and blocks launch/power; ring-buffer resolution vs `bootId` restart guard.
- **M3 ✅ (2026-12-22):** Mic/Mixer, SMTC Media, Auto-Profile, Hotkeys (scancodes, Ctrl+Alt+Del/Win+L blocked), HWND/modifier-guarded Clipboard Snippets (Win+V/Cloud excluded, 300ms text restore). Tests: elevated foreground → `ADMIN`; HWND drift abort; held modifier → `RELEASE KEYS`; blocked chord rejection.
- **M4 ✅ (2026-12-22):** Android client + zero-cache `sw.js` (`DECK`/`MIXER`/`TOOLS`, `touchend` bounds/cancel, explicit `STALE`/`Offline` timers, compact tile states, wake lock). E2E/manual: 500ms USB blip → `NOT SENT`/`CHECK PC` without double-fire; reload during outage recovers via `sw.js`; Home Screen standalone launch or Fully Kiosk; Modern Standby `DISPLAY OFF` + lock; confirmed sleep → `PC ASLEEP`; cleared `localStorage` → `Pair Device`. Automated: client state machine (`node --test`), CSP/asset/manifest/sw.js checks, and a headless-Chrome E2E (pair, live state, tap, confirm, outage with an action in flight → `CHECK PC` resolved via the ring buffer without replay, reload during outage via `sw.js`, storage loss). Manual on the tablet: real USB unplug, Home Screen/Fully Kiosk launch, Display Off, confirmed sleep → `PC ASLEEP`.

## 8. Protocol Reference (v1)

All frames are JSON text. Client → host:

| Frame | Fields | Notes |
|---|---|---|
| `pair` (first frame only) | `v`, `pin`, `name` | → `paired {deviceId, token}` or `pairFailed {reason: WRONG_PIN / LOCKED_OUT / PAIRING_CLOSED}`, then close 4410 |
| `auth` (first frame only) | `v`, `deviceId`, `token` | → `snapshot`; bad → close 4401 |
| `action` | `actionId` (≤64 chars, unique per tap), `id`, `t` (estimated host ms), `confirmNonce?`, `args?` | → `ack` immediately, then exactly one `result` |
| `resync` | — | → fresh `snapshot` (send on a seq gap) |
| `query` | `actionIds[]` (≤20) | → `queryResult {bootId, items[{actionId, status: done/pending/unknown, result?}]}` |

Host → client: `snapshot {v, bootId, seq, state{topic: value}}`, `delta {seq, topic, state}`, `ping {tHost}` (1s), `ack {actionId}`, `result {actionId, ok, code?, value?, confirmNonce?, confirmExpiresInMs?}`.

Topics: `host` (`name`, `locked`, `tzOffsetMin`), `catalog` (actions + flags), `deck` (deck.json), `system`, `weather`, `pomodoro`, `power`, `mic` (`available`, `muted`, `device`), `mixer` (`available`, `entries[{key, name, volume 0-100, muted}]`, master first, polled 1s, published on change), `media` (`available`, `title`, `artist`, `app`, `playing`, `canNext`, `canPrev`), `profile` (`active`, `exe`, `elevated`, `locked`), `appIcons` (`{actionId: dataUri}` for allowlisted apps, rebuilt on allowlist change), `mixerIcons` (`{key: dataUri}`, published only when a session with a new icon appears). Icon values are always `data:image/png;base64,` URIs (anything else is dropped on both ends); executable paths never leave the host.

Result codes: `STALE` (missing `t`, or more than 1000ms from host time), `UNKNOWN_ACTION`, `PC_LOCKED`, `CONFIRM_REQUIRED` (carries the nonce), `CONFIRM_INVALID` (expired, replayed, or for another action or device), `CONFIRM_TOO_FAST` (<200ms; the nonce stays valid), `CHANGED`, `MISSING`, `NEEDS_ADMIN`, `UNSUPPORTED`, `TIMEOUT` (host gives up at 4.5s), `ERROR`; from M3 also `ADMIN` (foreground window is elevated), `RELEASE_KEYS` (Ctrl/Alt/Shift/Win physically held), `FOCUS_CHANGED` (no foreground window, or it changed between the tap and the send: nothing is sent), `BAD_ARGS`. A repeated `actionId` is never executed twice: the host re-sends the stored result.

Close codes: 4400 bad frame, 4401 auth failed, 4403 revoked, 4408 auth timeout, 4409 replaced by a newer session, 4410 pairing done, 4503 host stopping, 4508 client too slow.

Built-in action IDs (M2): `debug.echo`, `weather.refresh`, `pomodoro.toggle` / `.reset` / `.skip`, `power.lock` / `.sleep` / `.displayOff` (all need confirmation; Sleep only with S3; Display Off on every PC, always locking first). Allowlist entries add `app.*`, `folder.*`, `url.*`.

Built-in action IDs (M3): `mic.toggle` / `.mute` / `.unmute`, `mixer.up` / `.down` (±10%, clamped; up unmutes) / `.mute` (toggle), all with `args {key: "master" | process key}`, `media.playPause` / `.next` / `.prev`, `profile.lock` (toggle); all allowed while the PC is locked. Allowlist entries add `hotkey.*` and `snippet.*` (need injection, so they are blocked while the PC is locked).