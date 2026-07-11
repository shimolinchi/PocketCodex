# PocketAgents Memory

Last updated: 2026-07-10

## Current Progress

Estimated completion: 95%.

Implemented and verified:
- Ubuntu service path is now `src/Service/Service.csproj`.
- Qt desktop GUI lives in `apps/QtDesktop/app.py`.
- Build output launchers:
  - `./dist/QtDesktop.sh`
  - `./apps/QtDesktop/run.sh`
- Service launch command:
  - `dotnet run --project src/Service/Service.csproj -- --home ~/.pocketagents`
- Portable Ubuntu x86_64 release is generated under `dist/PocketAgents-linux-x64` and archived as `dist/PocketAgents-linux-x64.tar.gz`.
- The copied release includes the Python/PySide6 and .NET runtimes and starts through `./PocketAgents`.
- The GUI opens before configuration, reports `等待配置`, and disables Run until an enabled profile is complete.
- Qt switches use a white knob with red/green state tracks; the default window is `1000x760`.
- Combo boxes and numeric inputs ignore wheel changes, and themed popup colors cover Telegram selectors.
- Bot profiles can be added and deleted; at least one profile is retained.
- Appearance settings persist font family, size, and weight.
- The always-clickable service switch now replaces the lower-left status text; invalid configuration is reported after clicking rather than disabling the switch.
- Telegram help and common keyboards are agent-specific and sourced from the current Codex and Claude command documentation.
- Telegram inline menus can switch workspace, cc-switch provider, Codex CLI catalog models, Claude cc-switch-mapped models, and permission modes; changes persist to the profile and sync back into the GUI.
- `/memory` and `/memories` read `MEMORY.md`, `AGENTS.md`, and `CLAUDE.md` regardless of the active agent. Save consolidates durable information from all three into canonical `MEMORY.md` without duplicating it back into agent entry files.
- `/diff` returns tracked workspace changes; `/btw <question>` uses a Codex app-server ephemeral thread fork and preserves the main session binding.
- GUI startup installs Claude `/handoff`, Codex `$handoff`, and interactive shell functions that launch the real CLI in the bundled tmux runtime (non-interactive CLI commands bypass tmux). Handoff binds the exact tmux pane/session/workspace, mirrors desktop JSONL conversation events to Telegram, injects mobile prompts into the same TUI, and remains active until `/cancel_handoff` without terminating the desktop CLI. It uses the matching bot's most recent authorized chat or its configured Telegram ID when no prior chat exists.
- Successful handoff activation is intentionally silent on Telegram; the desktop command returns only `移交成功。`. Desktop-originated messages cannot appear as Telegram user bubbles because the Bot API cannot impersonate a user, so they remain bot messages prefixed with `桌面：`. The bundled tmux configuration keeps its status bar disabled.
- The tmux wrapper is intentionally transparent beyond synchronization: it removes `TMUX` from the managed CLI environment, restores the outer terminal's `TERM`, keeps only `POCKETAGENTS_TMUX_SESSION`, hides the status bar, disables tmux prefix keys and mouse handling, and leaves clipboard ownership external so CLI OSC 52 reaches the terminal without tmux writing the clipboard itself.
- The Ubuntu portable package bundles standard `xclip` and prepends it only to managed CLI processes. Claude uses this normal X11 clipboard helper instead of tmux buffers or terminal-dependent OSC 52; tmux remains uninvolved in copy/paste and the host does not need a separate xclip installation.
- GUI startup installs an exact Claude `Bash(<launcher> --handoff-request --home <home> --agent ClaudeCli)` rule in both `/handoff` frontmatter (`allowed-tools`) and user `~/.claude/settings.json` (`permissions.allow`). It preserves unrelated settings, replaces stale PocketAgents rules idempotently, and allows handoff in manual, plan, auto, and dontAsk modes without invoking the auto classifier. Managed policy deny rules still take precedence.
- The outer packaged launcher resets inherited PyInstaller state before every GUI/headless invocation, and managed CLI children explicitly drop `_PYI_*`, `_MEIPASS2`, and packaged library-path variables. This is required so `/handoff` can launch PocketAgents again from a CLI originally started by the packaged GUI without failing to import Shiboken. The build smoke test restarts the copied package under deliberately contaminated PyInstaller environment variables.
- Current Claude Code releases may not export `CLAUDE_SESSION_ID`. During `/handoff`, Claude writes the local-command event to its current JSONL before running the shell expansion, so the launcher falls back to the most recently updated non-subagent Claude transcript whose parsed `cwd` matches the current workspace and reads its `sessionId`; it does not blindly select a session from another workspace.
- Claude `AskUserQuestion` and numbered Plan menus support up to eight options; three choices gain a fourth `Chat with Claude` button, covered by a fourth-option stdin regression test.
- First-run config initialization:
  - `dotnet run --project src/Service/Service.csproj -- --init-config --home ~/.pocketagents`
- Separate Telegram bot profiles route independently to Codex CLI and Claude Code CLI.
- Telegram inline buttons handle CLI selective interactions, including approval prompts and Claude plan menus.
- Telegram common commands remain in the bottom persistent Reply Keyboard and display the original slash commands (`/status`, `/workspace`, `/cc`, `/model`, `/permissions`, `/memory`). Clicking creates a genuine user `/command` message and routes it normally.
- Active Claude tmux handoffs parse JSONL `AskUserQuestion` tool calls into Telegram buttons, including Claude's `Type something.` and `Chat about this` entries. Selecting a button drives the existing terminal menu with tmux arrow keys and Enter instead of pasting a numeric response.
- Active Claude handoffs also inspect the tmux pane read-only for TUI-only `Do you want to proceed?` approval menus that are absent from JSONL, mirror their numbered choices to Telegram once, and drive the original terminal selection with arrow keys and Enter.
- Changing `/permissions` for an active Claude handoff now updates both persisted profile configuration and the live Claude TUI by sending the required number of Shift+Tab mode-cycle keys to its tmux session.
- Sessions and Telegram offsets are scoped by `profileId + chatId`.
- `/help`, `/new`, `/reset`, and `/status` are profile-specific.
- `/status` has a regression test ensuring Codex and Claude sessions do not cross between bots.
- Windows command shim helpers and `win-x64` publish path are covered by tests/static checks.
- Module naming has been moved away from the old `PocketCodex.App` active tree.

Verified commands:
- `dotnet run --project tests/Core.Tests/Core.Tests.csproj`
- `./build.sh`
- `POCKETAGENTS_REAL_CLI_TEST=1 dotnet run --project tests/Core.Tests/Core.Tests.csproj`
- `dotnet publish src/Service/Service.csproj -c Release -r win-x64 --self-contained false -o /tmp/pocketagents-service-win-x64-audit`
- `POCKETAGENTS_PLATFORM_OVERRIDE=Windows POCKETAGENTS_DIST_SERVICE_DIR=/tmp/pocketagents-service-win-x64-audit python3 apps/QtDesktop/app.py --print-service-command '/tmp/pocket agents home'`

Latest Windows command simulation output:

```bash
/tmp/pocketagents-service-win-x64-audit/PocketAgents.Service.exe --home "/tmp/pocket agents home"
```

## Remaining Gap

The main remaining unverified requirement is a real Windows runtime launch of the Windows Qt GUI/service. This Ubuntu machine currently does not have `pwsh`, `powershell`, or `wine`, so Windows can only be verified through publish output, static checks, and command simulation here.

Do not mark the overall task as 100% complete until a real Windows environment is available or the user accepts that limitation.
