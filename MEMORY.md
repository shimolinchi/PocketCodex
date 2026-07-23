# PocketAgents Memory

Last updated: 2026-07-23

## Product Direction

- Target is a portable Ubuntu 24 x86_64 release that opens the Qt GUI with one command and can be copied between hosts; an installer comes later. Codex CLI or Claude Code CLI remains a host prerequisite.
- Windows publishes the `win-x64` service self-contained so the copied service does not depend on a matching system .NET architecture. The Qt frontend still requires Python 3.9+ and PySide6 until a bundled Windows frontend is added.
- macOS supports three profile surfaces: Codex Desktop through the real local `codex app-server --stdio`, Codex CLI, and Claude Code CLI. Desktop profiles bind Codex projects/threads directly and do not use tmux; both CLI profiles retain the existing terminal workflow.
- macOS portable builds target `osx-arm64` and `osx-x64`. Homebrew paths are searched for CLI/tmux, the ChatGPT app bundle is searched for Codex app-server, login startup uses a user LaunchAgent, and `install.sh --desktop-shortcut` creates `~/Applications/PocketAgents.app`.
- GUI must open before first-run configuration. Run is controlled only by the lower-left switch; invalid configuration is reported after clicking. Preserve the restrained desktop design, full information display, themed selectors, wheel-safe inputs, editable bot profiles, and font settings.
- Separate Telegram profiles route Codex and Claude independently. Sessions, offsets, handoffs, models, permissions, and terminal lists must never cross Agent/profile/chat/bot-token boundaries. State stores only a token fingerprint; changing a profile token clears that bot's stale offset, chat/session, transcript, and handoff bindings.

## Telegram And CLI

- Persistent common keyboard uses real slash commands: `/status`, `/workspace`, `/terminal`, `/cc`, `/model`, `/permissions`, `/memory`. `/help`, `/new`, `/reset`, `/diff`, `/btw`, file sending, and `/cancel_handoff` remain supported.
- Codex Desktop adds `/projects`, `/threads <project>`, and `/use <project> <thread>`. Ordinary messages create/resume app-server threads; project paths are persisted with thread bindings. Command/file and additional-permission approval requests are mirrored through Telegram callbacks with their protocol-specific response shapes.
- Inline menus switch workspace, cc-switch provider, model, permission mode, memory action, and terminal. Codex models come from Codex `/model`; Claude mappings come from cc-switch.
- `/permissions` on an active Claude handoff reads the real footer, sends one Shift+Tab at a time, waits for redraw, and verifies the target before saving.
- Claude JSONL `AskUserQuestion` and generic visible TUI menus are mirrored to Telegram buttons. Generic detection requires a prompt plus at least two consecutive numbered options and a `❯` selected item; selection drives the original tmux menu with keys, independent of fixed wording.

## Terminal Handoff

- Interactive shell wrappers launch every Codex/Claude invocation in a unique bundled tmux session with no tmux status bar, prefix, or mouse ownership. Interactive Codex always receives the official `--no-alt-screen` flag, and tmux overrides `smcup/rmcup` for every terminal so the tmux client also stays on the main screen. Thus the outer terminal owns scrollback, normal left-drag selection, and `Ctrl+Shift+C`; tmux never auto-copies on mouse release. Bundled `xclip` remains available for Claude clipboard access.
- `$handoff`/`/handoff` binds the exact workspace, session, transcript, and tmux terminal. Desktop and Telegram messages remain bidirectional until `/cancel_handoff`; activation is silent in Telegram. Bot API cannot impersonate a user, so desktop-originated messages are bot messages.
- During an active terminal handoff, a mobile prompt immediately starts Telegram's `typing` chat action; it renews every four seconds while the CLI works and stops on an assistant reply, interaction menu, cancellation, terminal switch, or terminal loss. Chat-action failures never block delivery to tmux.
- Telegram inline keyboards cannot control unequal column widths. `/terminal` therefore uses full-row switch buttons with fixed trailing path summaries (`../workspace/DeformableDexGrasp`), always shows `新建终端`, and provides a separate single-column `删除终端` menu. Deleting closes tmux/Agent and clears bindings. New terminals open a visible desktop window and bind immediately.
- `TmuxController` supplies bundled `tools/tmux/lib` itself. Packaged relaunches clear inherited PyInstaller variables. Claude handoff permission rules are installed idempotently. Claude transcript fallback matches the current workspace when `CLAUDE_SESSION_ID` is absent.

## Unified Memory

- Canonical memory has two scopes: permanent cross-project memory at `~/.pocketagents/MEMORY.md`, and project memory at workspace `MEMORY.md`. Every new conversation reads both plus workspace `AGENTS.md`/`CLAUDE.md` before its first substantive response. Every completed substantive turn automatically classifies, saves, deduplicates, and compacts both scopes before the final response.
- PocketAgents preserves user content while maintaining marked policy blocks in workspace and global Codex/Claude instruction files. It installs Codex and Claude `project-memory` skills plus Claude `/project-memory`. Managed/global Claude configuration disables private auto-memory.
- Before the final response of every substantive conversation, merge durable additions and compact `MEMORY.md`. Remove obsolete, resolved, duplicate, incidental, and unrelated details; retain critical preferences, constraints, architecture decisions, verified operational facts, and unfinished work. Target about 3,000 Chinese characters or 1,500 English words as a soft limit; compress before deleting and never remove essentials solely for length. Never store secrets, credentials, raw conversations, transient logs, one-off errors, or guesses.

## Verification And Constraints

- Main verification: `dotnet run --project tests/Core.Tests/Core.Tests.csproj`, `python3 apps/QtDesktop/app.py --self-test`, skill validation, and `./build.sh`. Portable output is `dist/PocketAgents-linux-x64.tar.gz`.
- On 2026-07-21, Windows verification passed all 36 Core tests, Qt self-test, self-contained `win-x64` publish, copied-package service smoke, five-page rendering, and packaged GUI smoke. Windows PowerShell launchers validate real Python instead of accepting Microsoft Store aliases; .NET 8 builds projects directly because `.slnx` requires a newer SDK.
- On 2026-07-23, macOS implementation passed the full Core suite, a real read-only Codex app-server thread catalog probe, service build with 0 warnings/errors, Python and shell syntax checks, Linux/Qt parity checks, and Windows packaging static checks. In the Anaconda `pubg` environment (Python 3.10, arm64), PySide6 6.11.1 was installed and Qt self-test, service-DLL smoke, offscreen page rendering, and native Cocoa Retina rendering all passed; a visible GUI was launched for manual validation.
- Tests cover routing, profile isolation, handoff, generic TUI choices, live Claude permission switching, terminal Agent filtering/single-column layout/new sessions, memory policy idempotence, Windows shims, and packaging checks.
- Do not claim overall 100% completion until the Windows GUI/service is launched on a real Windows host or the user accepts static/publish-only Windows verification.
