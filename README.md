# PocketAgents

PocketAgents 是一个通过 Telegram 控制本机编程 Agent 的跨平台桌面工具。目前支持 Codex Desktop、Codex CLI 和 Claude Code CLI，并为每个 Agent 使用独立的 Bot、会话和配置。

项目包含两个正式运行入口：

- `src/Service`：跨平台后台服务，负责 Telegram、Agent CLI、审批、会话和文件传输。
- `apps/QtDesktop`：Windows、Ubuntu 与 macOS 共用的 PySide6/Qt 图形界面。

`legacy/WindowsForms` 保存旧版 WinForms 实现，仅供参考，不再是当前桌面程序入口。

## 主要功能

- 为 Codex 和 Claude 分别配置 Telegram Bot，隔离轮询位置、聊天、会话和工作目录。
- 通过 Telegram 发送任务、切换工作目录、模型、权限策略和 cc-switch 提供商。
- 将结构化审批事件和常见终端确认提示转换为 Telegram 按钮。
- 支持 Codex `$handoff` 和 Claude `/handoff`，在手机与同一个桌面终端会话之间双向同步。
- 支持上传文件、按需发送文件、查看 Git diff 和管理长期项目记忆。
- 提供 Windows 托盘、开机启动、网络代理、主题和字体设置。
- 提供 Ubuntu 便携包、桌面快捷方式和 systemd 服务示例。

## 环境要求

- .NET SDK 8 或更高版本。
- Python 3。
- PySide6：`python -m pip install -r apps/QtDesktop/requirements.txt`。
- 至少安装一个可用的 Agent：Codex Desktop/app-server、`codex` CLI 或 `claude` CLI。

Windows 发布目录会内置对应架构的 .NET 运行时。当前 Qt 便携目录仍需要目标电脑安装 Python 3 和 PySide6。

## Windows 快速开始

安装 PySide6：

```powershell
python -m pip install -r apps\QtDesktop\requirements.txt
```

从源码启动图形界面：

```powershell
.\apps\QtDesktop\run.ps1
```

完成构建、测试和发布：

```powershell
.\build.ps1
```

发布结果位于：

```text
dist\service
dist\QtDesktop
dist\QtDesktop.ps1
dist\QtDesktop.cmd
```

创建桌面快捷方式并运行：

```powershell
.\install.ps1 -DesktopShortcut -Run
```

需要在安装前重新构建时使用：

```powershell
.\install.ps1 -Build -DesktopShortcut -Run
```

## Ubuntu 快速开始

安装 PySide6 后直接启动：

```bash
python3 -m pip install -r apps/QtDesktop/requirements.txt
./apps/QtDesktop/run.sh
```

构建、测试并生成 Ubuntu x86_64 便携版本：

```bash
python3 -m pip install pyinstaller
./build.sh
./dist/PocketAgents-linux-x64/PocketAgents
```

构建脚本还会生成：

```text
dist/PocketAgents-linux-x64.tar.gz
```

将整个 `PocketAgents-linux-x64` 目录复制到兼容的 Ubuntu x86_64 电脑即可运行。目标电脑仍需安装所选的 Codex 或 Claude CLI，以及正常的 Ubuntu 桌面系统库。

创建桌面快捷方式或直接运行：

```bash
./install.sh --desktop-shortcut
./install.sh --run
```

## macOS 快速开始

安装 Qt 依赖和 CLI 终端运行时：

```bash
python3 -m pip install -r apps/QtDesktop/requirements.txt
brew install tmux
```

从源码启动，或构建当前 Mac 架构的便携包：

```bash
./apps/QtDesktop/run.sh
python3 -m pip install pyinstaller
./build.sh
./dist/PocketAgents-osx-arm64/PocketAgents
```

Intel Mac 的输出目录为 `PocketAgents-osx-x64`。选择 `CodexDesktop` Profile 后，PocketAgents 通过本机 `codex app-server` 访问 Codex Desktop 的项目和线程；使用 `/projects`、`/threads <项目编号>`、`/use <项目编号> <对话编号>` 选择桌面对话。Claude Code 在 macOS 上只使用 CLI Profile。

创建 macOS 应用入口：

```bash
./install.sh --desktop-shortcut
open "$HOME/Applications/PocketAgents.app"
```

## 首次配置

首次打开图形界面时不会自动启动服务。至少完成一个 Bot 配置后，再使用左下角运行开关启动服务。

每个启用的 Bot 配置需要：

1. Telegram Bot Token。
2. 数字格式的 Telegram 用户 ID。
3. 已存在的工作目录。
4. CLI Profile 需要可执行的 `codex` 或 `claude` 命令；Codex Desktop Profile 使用 `codex app-server`。

推荐为 Codex 和 Claude 使用两个不同的 Telegram Bot。两者可以使用同一个 Telegram 用户 ID，但 Token、会话和轮询状态必须保持独立。

后台服务的配置默认位于：

```text
~/.pocketagents/data/config.json
```

典型配置：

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
      "displayName": "Claude Code CLI",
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

请勿将真实 Token 提交到 Git。

## Telegram 命令

- `/help`：显示 PocketAgents 与当前 Agent 支持的命令。
- `/status`：查看 CLI、工作目录、模型、权限和会话状态。
- `/workspace`：使用按钮浏览并切换工作目录。
- `/terminal`：查看、切换、新建或删除桌面终端。
- `/cc`：使用按钮切换当前 Agent 的 cc-switch 提供商。
- `/model`：查询并切换当前模型。
- `/permissions`：切换 Codex 审批/沙箱策略或 Claude 权限模式。
- `/memory`、`/memories`：查看或更新 `AGENTS.md`、`CLAUDE.md` 长期记忆。
- `/new [消息]`：清除当前绑定，并可立即创建新会话。
- `/reset`：清除当前 Telegram 聊天的会话绑定。
- `/diff`：发送当前工作目录相对 `HEAD` 的 Git 改动。
- `/btw <问题>`：创建临时 Codex 分支对话，不替换主会话。
- `/send <路径>`：发送工作目录中的指定文件。
- `/cancel_handoff`：停止桌面终端同步，但不结束 Agent。
- `/hide_menu`：隐藏常用命令键盘。

## 审批与交互

PocketAgents 优先处理 Agent 输出的结构化 JSONL 交互事件。例如：

```json
{"type":"interaction","text":"Allow command execution?","choices":[{"label":"Approve","value":"approve"},{"label":"Deny","value":"deny"}]}
```

审批、权限、选择和计划事件会显示为 Telegram 行内按钮，用户的选择会写回对应 CLI 的标准输入。

对于没有结构化事件的 CLI，服务还会尽力识别 `[y/N]`、命令确认和连续编号菜单。纯文本识别属于兼容性后备方案，准确性取决于 CLI 实际输出格式。

## 桌面终端同步

PocketAgents 会安装 Codex 的 `$handoff` 技能以及 Claude 的 `/handoff` 命令。执行后，Telegram 会与当前准确的 tmux 终端、工作目录和 Agent 会话绑定。

同步期间：

- Telegram 输入会发送到同一个桌面 CLI，而不是另起一个会话。
- 桌面端用户消息、阶段回复和最终回复会同步到 Telegram。
- Agent 工作时 Telegram 会持续显示输入状态。
- 审批和菜单会转换为 Telegram 按钮。
- `/cancel_handoff` 只停止同步，不会终止桌面 CLI。

首次安装终端集成后，需要打开新终端；已在运行的旧 CLI 通常需要退出并重新启动一次。

## 后台服务

不使用图形界面时，可以直接运行服务：

```bash
dotnet run --project src/Service/Service.csproj -- --init-config --home ~/.pocketagents
dotnet run --project src/Service/Service.csproj -- --home ~/.pocketagents
```

Ubuntu systemd 示例位于：

```text
src/Service/systemd/pocketagents.service
```

安装示例：

```bash
sudo cp src/Service/systemd/pocketagents.service /etc/systemd/system/pocketagents.service
sudo systemctl daemon-reload
sudo systemctl enable --now pocketagents
```

## 网络代理

可以在图形界面中分别配置 HTTP 和 HTTPS 代理。例如：

```text
http://127.0.0.1:7890
```

Windows PowerShell 临时代理示例：

```powershell
$Env:http_proxy="http://127.0.0.1:7890"
$Env:https_proxy="http://127.0.0.1:7890"
```

## 开发与验证

跨平台核心测试：

```bash
dotnet build PocketAgents.slnx -c Release
dotnet run --project tests/Core.Tests/Core.Tests.csproj
python3 apps/QtDesktop/app.py --self-test
```

Windows 完整检查：

```powershell
.\build.ps1
```

Ubuntu 完整检查：

```bash
./build.sh
```

Qt 无界面烟雾测试：

```bash
QT_QPA_PLATFORM=offscreen ./apps/QtDesktop/run.sh --smoke-test
QT_QPA_PLATFORM=offscreen python3 apps/QtDesktop/app.py --service-smoke /tmp/pocketagents-qt-service-smoke
```

需要调用真实 CLI 的可选测试：

```bash
POCKETAGENTS_REAL_CLI_TEST=1 dotnet run --project tests/Core.Tests/Core.Tests.csproj
```

## 项目结构

```text
apps/QtDesktop/              Windows/Ubuntu/macOS 共用 Qt 图形界面
src/Core/                    Telegram、Agent、会话和文件处理核心
src/Service/                 跨平台后台服务
tests/Core.Tests/            Core 集成与回归测试
integrations/                Codex/Claude 命令、技能和记忆集成
legacy/WindowsForms/         旧版 WinForms，仅作参考
build.ps1 / install.ps1      Windows 构建与安装
build.sh / install.sh        Ubuntu 构建与安装
```

## 本地数据与安全

本地配置、日志、发布目录和上传收件箱已由 `.gitignore` 忽略。PocketAgents 只允许配置的 Telegram 用户操作 Bot，并按 Bot 配置隔离会话状态。

发送文件时仍应确认路径属于预期工作目录，避免通过聊天泄露凭据、私钥、Token 或其他敏感文件。
