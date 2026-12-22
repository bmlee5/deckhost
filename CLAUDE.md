# DeckHost

Windows tray host (.NET 10, WinForms + embedded Kestrel) + zero-build web client that turns a USB-attached Android tablet into a Stream Deck.

**`SPEC.md` is the source of truth.** Read it before changing behavior. If a change conflicts with the spec, update the spec in the same commit (bump the rev) or ask first.

## Rules
- Security spine (SPEC §2) is mandatory: never relax Host/Origin checks, token-in-first-WS-frame, PIN lockout, Tray-only allowlist, or the no-args/no-UNC launch rules.
- Win32 interop only through CsWin32 (`NativeMethods.txt`); no hand-written `DllImport`.
- Never log tokens, PINs or snippet text.
- Web client: vanilla JS/CSS, no build step, Chrome 100+ baseline; dynamic strings via `textContent` only.
- Work milestone by milestone (SPEC §7); every milestone ships with its xUnit tests green.
- Solo project: small changes may be committed straight to `main`.

## Commands
- Build: `dotnet build DeckHost.slnx`
- Test: `dotnet test DeckHost.slnx` (includes a headless-Chrome E2E of the tablet page; it skips itself without Chrome)
- Client logic tests: `node --test "tests/client/*.test.js"` (Node 20+)
- Syntax-check edited web files: `node --check src/DeckHost.Core/wwwroot/<file>.js`
- Run: `dotnet run --project src/DeckHost`
