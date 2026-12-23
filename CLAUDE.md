# DeckHost — Claude Code Entry Point

`AGENTS.md` (imported below) is the single source of truth for project rules, shared with Antigravity. Edit rules there; this file only holds what is specific to Claude Code.

@AGENTS.md

## Claude Code Notes

- **Working directory:** Run every command in `AGENTS.md` from `DADAIC Projects/Projects/Deckhost/`.
- **Text edits:** Use Edit/Write, never PowerShell `Get-Content`/`Set-Content` (Windows PowerShell 5.1 garbles UTF-8). For multi-line commit messages, use `git commit -F <file>`.
- **WinForms checks:** Render forms offscreen on an STA thread and show them with `SW_SHOWNOACTIVATE`, so nothing steals focus or pops up on the user's screen.
