# PocketAgents

PocketAgents is a Telegram controller for local coding agents.

It has two active hosts:

- `src/Service`: cross-platform/headless service for controlling `codex` CLI and `claude` CLI from separate Telegram bots.
- `apps/QtDesktop`: cross-platform Qt desktop frontend for editing the service config and starting/stopping the service.

`legacy/WindowsForms` is the legacy WinForms host kept in the tree for reference. The active desktop UI is Qt.

## CLI Service

Build:

```bash
dotnet build PocketAgents.slnx -c Release
dotnet build src/Service/Service.csproj -c Release
```

Initialize config:

```bash
dotnet run --project src/Service/Service.csproj -- --init-config --home ~/.pocketagents
```

Edit `~/.pocketagents/data/config.json` and enable the bot profiles you need. A typical setup uses two different Telegram bots, one for Codex CLI and one for Claude Code CLI, with the same Telegram user ID:

```json
{
  "botProfiles": [
    {
      "id": "codex",
      "displayName": "Codex CLI",
      "enabled": true,
      "agent": "CodexCli",
      "botToken": "123456:codex-bot-token",
      "allowedUserId": "123456789",
      "workspace": "/home/ubuntu/workspace/project",
      "cliPath": "codex",
      "approvalPolicy": "on-request",
      "sandboxMode": "workspace-write",
      "dangerousBypass": false
    },
    {
      "id": "claude",
      "displayName": "Claude Code",
      "enabled": true,
      "agent": "ClaudeCli",
      "botToken": "123456:claude-bot-token",
      "allowedUserId": "123456789",
      "workspace": "/home/ubuntu/workspace/project",
      "cliPath": "claude"
    }
  ]
}
```

Run:

```bash
dotnet run --project src/Service/Service.csproj -- --home ~/.pocketagents
```

Each profile maintains independent Telegram polling offset and independent `profileId + chatId` CLI session binding. Uploaded files are saved under `.pocketagents-inbox` inside that profile's workspace.

Codex profiles run `codex --ask-for-approval <policy> exec --json`. New Codex sessions pass `-C <workspace>` and `--sandbox`; resumed sessions run `codex --ask-for-approval <policy> exec resume --json <session> <prompt>`.

Claude profiles run `claude -p --output-format stream-json --verbose`. Resumed Claude sessions pass `--resume <session>`, and approval policy is mapped to Claude Code `--permission-mode`. Claude-specific values such as `manual`, `plan`, `dontAsk`, `auto`, `acceptEdits`, and `bypassPermissions` can be used for Claude profiles; Codex profiles map unsupported Claude-style values back to the nearest supported `--ask-for-approval` value.

When Codex or Claude Code emits an interaction event for a plan choice, command approval, permission prompt, or generic selection, PocketAgents sends Telegram inline buttons. The selected button value is written back to the CLI process stdin so the run can continue.

Structured JSONL events are preferred because they preserve exact labels and values. Supported interaction event shape:

```json
{"type":"interaction","text":"Allow command execution?","choices":[{"label":"Approve","value":"approve"},{"label":"Deny","value":"deny"}]}
```

`type` may also contain `approval`, `permission`, `choice`, `select`, `confirm`, or `plan`. `choices`, `options`, and `actions` arrays are accepted.

For CLIs that print plain prompts instead of JSONL events, PocketAgents also has a best-effort fallback. It scans both stdout and stderr, can turn prompts such as `Approve command execution? [y/N]` into approve/deny buttons, and can turn simple numbered menus into Telegram buttons whose values are written back as `y`/`n` or the selected number.

### CLI Commands

- `/help` shows PocketAgents commands plus an agent-specific selection of common official Codex or Claude Code commands.
- `/status` shows CLI, workspace, model, approval mode, and session state.
- `/workspace` browses directories with inline buttons; use the parent and confirm buttons to select the workspace.
- `/cc` selects the current agent's cc-switch provider with inline buttons.
- `/model` queries the Codex CLI model catalog for Codex profiles; Claude profiles use the current cc-switch provider's role/name/request-model mappings.
- `/permissions` selects the Codex approval/sandbox policy or Claude permission mode with inline buttons.
- `/memory` and `/memories` open read/save buttons for `CLAUDE.md` or `AGENTS.md`; saving asks the active agent to update durable context.
- `/diff` sends the current workspace's tracked Git changes relative to `HEAD`.
- `/btw <question>` runs a Codex side conversation in an ephemeral fork without replacing the main Telegram session binding.

### Desktop Handoff

PocketAgents installs a user-level `/handoff` command for Claude Code and a `$handoff` user skill plus local handoff plugin for Codex CLI when the GUI starts. Current Codex CLI releases reject third-party `/...` slash commands before plugins or skills can handle them, so `$handoff` is the automatically installed Codex equivalent. The generated commands call the current portable launcher, so no separate script or PATH setup is required.

PocketAgents automatically installs interactive shell functions for `codex` and `claude`. They keep the familiar commands but run interactive TUI sessions inside the portable bundled tmux runtime; non-interactive commands such as `codex exec`, `codex app-server`, and `claude -p` continue to call the real CLI directly. Open a new shell after the first PocketAgents launch so the integration is loaded.

Running `/handoff` in Claude or `$handoff` in Codex activates a persistent bridge to that exact tmux pane. Telegram prompts are pasted into the same live CLI, while new desktop user and assistant transcript events are mirrored back to Telegram. The bot uses the most recently authorized chat when available, otherwise it sends directly to the Telegram ID configured for that profile. `/cancel_handoff` stops synchronization without terminating the desktop CLI. A CLI that was started before the shell integration loaded must be exited and started once more before it can use the shared handoff. No prior bot message or Telegram confirmation command is required; the PocketAgents service switch must be on and the corresponding profile must be enabled with a bot token and numeric Telegram ID.
- `/new [message]` clears the binding and optionally starts a new CLI session with the message.
- `/reset` clears the current chat session binding.
- `/send <path>` sends a file from the profile workspace.
- `/hide_menu` removes the common command keyboard.

The compact Telegram keyboard uses short Chinese descriptions for status, workspace, cc-switch, model, permissions, and memory. Workspace, model, provider, and permission selections are persisted to the active profile. The GUI watches the config file and reloads changes made by the running service.

Claude plan and technical-choice prompts support both structured `AskUserQuestion` events and numbered plain-text menus. Up to eight choices become Telegram inline buttons. A three-option Claude question receives a fourth `Chat with Claude` button, and the selected value is written back to the waiting CLI process.

Command references used for the agent-specific help text:

- Claude Code: <https://code.claude.com/docs/zh-CN/commands>
- Codex: <https://learn.chatgpt.com/docs/developer-commands?surface=cli>

## Qt GUI

The desktop GUI uses PySide6/Qt Widgets on Ubuntu and Windows. It keeps the previous PocketAgents layout: left navigation, top enable switch, pages for 常规 / Telegram / 系统 / 外观 / 日志, and compact card-style settings.

It manages the same service config:

```text
~/.pocketagents/data/config.json
```

Install PySide6 if it is not already available:

```bash
python3 -m pip install -r apps/QtDesktop/requirements.txt
```

Run from the repository root:

```bash
./apps/QtDesktop/run.sh
```

Build, test, and create the portable Ubuntu x86_64 release:

```bash
python3 -m pip install pyinstaller
./build.sh
./dist/PocketAgents-linux-x64/PocketAgents
```

The release is also archived as `dist/PocketAgents-linux-x64.tar.gz`. Copy or extract the whole `PocketAgents-linux-x64` directory on another compatible Ubuntu x86_64 desktop and run `./PocketAgents`. The package contains its Python/PySide6 and .NET runtimes; the target host still needs the selected `codex` or `claude` CLI and the normal Ubuntu desktop system libraries.

Create a user desktop entry or launch the Qt GUI directly:

```bash
./install.sh --desktop-shortcut
./install.sh --run
```

On Windows, run from PowerShell or cmd:

```powershell
.\apps\QtDesktop\run.ps1
```

```bat
apps\QtDesktop\run.cmd
```

On first launch, the Qt window opens without starting the service. Enable and complete at least one bot profile, save the configuration, and then use the Run button. The Run controls stay disabled until each enabled profile has a bot token, numeric Telegram user ID, existing workspace, and available CLI.

The desktop UI uses red/green switch controls, supports adding and deleting bot profiles, and applies the selected theme to combo-box popups. The Appearance page stores the UI font family, size, and weight. Mouse-wheel changes are disabled for combo boxes and numeric settings to prevent accidental edits.

The Qt window can initialize config, edit Codex/Claude bot profiles, set proxy values, configure Telegram API endpoints, configure CLI paths and approval behavior, set startup behavior, and start or stop the service process while showing service logs. On desktops with a system tray, it also exposes the previous tray controls: status, start/stop, show window, and exit; minimizing hides the window to the tray.

## systemd

Sample unit:

```text
src/Service/systemd/pocketagents.service
```

Publish an executable to `/opt/pocketagents`, place config under `/etc/pocketagents`, then install the unit:

```bash
sudo cp src/Service/systemd/pocketagents.service /etc/systemd/system/pocketagents.service
sudo systemctl daemon-reload
sudo systemctl enable --now pocketagents
```

## Windows

Build/check the Windows-compatible Qt host from PowerShell:

```powershell
.\build.ps1
```

This publishes the service for `win-x64` under `dist\service`, copies the Qt frontend under `dist\QtDesktop`, and creates `dist\QtDesktop.ps1` / `dist\QtDesktop.cmd`. The Qt launcher uses the published service when it is present, and falls back to `dotnet run --project src\Service\Service.csproj` in a source checkout. The build script also copies `dist` to a temporary directory, verifies that the copied package starts the published service, and renders all five Qt pages. Use `.\build.ps1 -Runtime <rid>` to target another .NET runtime identifier.

Create a desktop shortcut or run directly:

```powershell
.\install.ps1 -DesktopShortcut
.\install.ps1 -Run
```

`install.ps1` does not build unless `-Build` is passed. Running a published package still requires Python 3 with PySide6 for the Qt frontend and a .NET 8+ runtime for the service.

The Windows GUI uses the same Qt frontend and the same service backend as Ubuntu. Configure two profiles with separate Telegram bot tokens:

- `agent: CodexCli`, `cliPath: codex`
- `agent: ClaudeCli`, `cliPath: claude`

## Development

Useful checks:

```bash
./build.sh
dotnet build PocketAgents.slnx -c Release
dotnet build src/Core/Core.csproj -c Release
dotnet run --project tests/Core.Tests/Core.Tests.csproj
dotnet build src/Service/Service.csproj -c Release
python3 -m py_compile apps/QtDesktop/app.py
python3 apps/QtDesktop/app.py --self-test
QT_QPA_PLATFORM=offscreen ./apps/QtDesktop/run.sh --smoke-test
QT_QPA_PLATFORM=offscreen ./apps/QtDesktop/run.sh --screenshot-all /tmp/pocketagents-qt-pages
QT_QPA_PLATFORM=offscreen python3 apps/QtDesktop/app.py --service-smoke /tmp/pocketagents-qt-service-smoke
```

The Core test suite includes a local fake Telegram API and fake Codex/Claude CLIs. It verifies that two bot tokens route independently to the Codex and Claude backends without requiring real Telegram credentials. It also verifies that JSONL interaction events and plain CLI prompts become Telegram inline buttons and that button selections are written back to CLI stdin. The Qt self-test verifies default Codex/Claude profiles and service command resolution for Linux apphost, dll fallback, and Windows `.exe` mode. The Qt smoke checks verify that the GUI starts offscreen, renders all five pages, and can start the service and receive service logs on Ubuntu without opening a real display. `build.sh` also verifies the systemd unit, checks the Windows launcher/installer shape, copies `dist` to a temporary directory, and verifies that the copied package starts the published service and renders all five Qt pages rather than depending on the source checkout.

To verify the currently installed real CLIs through the same local fake Telegram API, set:

```bash
POCKETAGENTS_REAL_CLI_TEST=1 dotnet run --project tests/Core.Tests/Core.Tests.csproj
```

On Windows:

```powershell
.\build.ps1
```

From Ubuntu, the Qt service command resolver can also be checked in Windows mode by pointing it at a temporary Windows publish directory:

```bash
POCKETAGENTS_PLATFORM_OVERRIDE=Windows \
POCKETAGENTS_DIST_SERVICE_DIR=/tmp/pocketagents-service-win-x64-audit \
python3 apps/QtDesktop/app.py --print-service-command /tmp/pocketagents-home
```
