# DeckHost

Windows tray host (.NET 10, WinForms + embedded Kestrel) + zero-build web client that turns a USB-attached Android tablet into a Stream Deck.

**`SPEC.md` is the source of truth.** Read it before changing behavior. If a change conflicts with the spec, update the spec in the same commit (bump the rev) or ask first.

## Rules
- Security spine (SPEC §2) is mandatory: never relax Host/Origin checks, token-in-first-WS-frame, PIN lockout, Tray-only allowlist, or the no-args/no-UNC launch rules.
- Win32 interop only through CsWin32 (`NativeMethods.txt`); no hand-written `DllImport`.
- Never log tokens, PINs or snippet text.
- Web client: vanilla JS/CSS, no build step, Chrome 100+ baseline; dynamic strings via `textContent` only.
- v1 is feature-complete (M1–M4, SPEC §7). New behavior needs a spec rev bump, tests, and a README update where users would notice. Do not scaffold the features the spec defers to v1.1.
- All tests (.NET and client) must pass before a change is done.
- Solo project: small changes may be committed straight to `main`. Commit and push only when asked.

## Commands
- Build: `dotnet build DeckHost.slnx`
- Test: `dotnet test DeckHost.slnx` (includes a headless-Chrome E2E of the tablet page; it skips itself without Chrome)
- Client logic tests: `node --test "tests/client/*.test.js"` (Node 20+)
- Syntax-check edited web files: `node --check src/DeckHost.Core/wwwroot/<file>.js`
- Run: `dotnet run --project src/DeckHost` (only one DeckHost can run per user, so this fails while the installed copy is open)
- Install Release copy: `Install DeckHost.cmd` builds and installs into `%LOCALAPPDATA%\Programs\DeckHost` (exit the running tray app first; pairing, allowlist, and `deck.json` in `%LOCALAPPDATA%\DeckHost` are preserved).

## The User's Running Copy
- The user normally has the installed copy running. Never kill it: ask them to use tray icon → Exit, then run the installer to pick up code changes.
- Never edit the live files in `%LOCALAPPDATA%\DeckHost` (pairing, allowlist, `deck.json`, settings). Tests use temporary folders.
- If a build fails because `src/DeckHost/bin` is locked, a `dotnet run` copy is open. Build only the tests project (`tests/DeckHost.Tests`) or use `-o <temp folder>`.

## Visual Changes
- Check tablet UI changes with a headless Chrome screenshot at 960×600 (the reference tablet's CSS size) before calling them done.
