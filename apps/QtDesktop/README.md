# Qt Desktop

Cross-platform Qt desktop host for PocketAgents on Windows, Ubuntu, and macOS.

This frontend uses PySide6/Qt Widgets and manages the existing headless
service process. It reads and writes the same configuration file:

```text
~/.pocketagents/data/config.json
```

## Run

From the repository root:

```bash
python3 apps/QtDesktop/app.py
```

Or:

```bash
./apps/QtDesktop/run.sh
```

On Windows:

```powershell
.\apps\QtDesktop\run.ps1
```

```bat
apps\QtDesktop\run.cmd
```

If PySide6 is not installed:

```bash
python3 -m pip install -r apps/QtDesktop/requirements.txt
```

## What It Does

- Initializes `~/.pocketagents/data/config.json` when missing.
- Edits Codex Desktop, Codex CLI, and Claude Code CLI bot profiles.
- Saves Telegram token and allowed user ID separately from the compact system settings for proxy, workspace, CLI path, home, and startup.
- Starts and stops the service, preferring a published `dist/service` build when available and falling back to `dotnet run` in a source checkout.
- Shows service stdout/stderr logs in the Qt window.
- Keeps the previous desktop layout: 常规, Telegram, 系统, 外观, 日志.
- Keeps tray status, show-window, and exit actions where supported; service start/stop is controlled by the lower-left switch.
- Supports Telegram inline buttons for CLI plan choices, command approvals, permission prompts, generic JSONL selection events, and best-effort plain text prompts such as `[y/N]`.
- Uses `codex app-server` for Codex Desktop profiles. On macOS, Homebrew `tmux` enables CLI terminal handoff and LaunchAgent provides login startup.

## Smoke Checks

```bash
QT_QPA_PLATFORM=offscreen ./apps/QtDesktop/run.sh --smoke-test
QT_QPA_PLATFORM=offscreen python3 apps/QtDesktop/app.py --service-smoke /tmp/pocketagents-qt-service-smoke
```
