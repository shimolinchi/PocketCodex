#!/usr/bin/env python3
from __future__ import annotations

import json
import os
import platform
import shlex
import shutil
import subprocess
import sys
import tempfile
import time
import uuid
from copy import deepcopy
from pathlib import Path
from typing import Any

from PySide6.QtCore import QEvent, QProcess, QSize, Qt, QTimer
from PySide6.QtGui import QAction, QCloseEvent, QColor, QFont, QIcon, QPainter, QPen
from PySide6.QtWidgets import (
    QAbstractButton,
    QApplication,
    QComboBox,
    QFileDialog,
    QFontComboBox,
    QFrame,
    QGridLayout,
    QHBoxLayout,
    QLabel,
    QLineEdit,
    QMainWindow,
    QMenu,
    QMessageBox,
    QPushButton,
    QPlainTextEdit,
    QScrollArea,
    QSizePolicy,
    QSpinBox,
    QStackedWidget,
    QStyle,
    QSystemTrayIcon,
    QToolButton,
    QVBoxLayout,
    QWidget,
)


APP_NAME = "PocketAgents"

if platform.system() == "Darwin":
    mac_path = ["/opt/homebrew/bin", "/usr/local/bin"]
    current_path = os.environ.get("PATH", "")
    os.environ["PATH"] = os.pathsep.join([*mac_path, current_path])


class ToggleSwitch(QAbstractButton):
    def __init__(self, parent: QWidget | None = None) -> None:
        super().__init__(parent)
        self.setCheckable(True)
        self.setCursor(Qt.CursorShape.PointingHandCursor)
        self.setFixedSize(52, 28)

    def paintEvent(self, _event: QEvent) -> None:
        painter = QPainter(self)
        painter.setRenderHint(QPainter.RenderHint.Antialiasing)
        if not self.isEnabled():
            track_color = QColor("#858a91")
        else:
            track_color = QColor("#2fb36d" if self.isChecked() else "#d9534f")
        painter.setPen(Qt.PenStyle.NoPen)
        painter.setBrush(track_color)
        painter.drawRoundedRect(1, 2, 50, 24, 12, 12)

        knob_size = 20
        knob_x = 28 if self.isChecked() else 4
        painter.setPen(QPen(QColor("#c9cdd2"), 1))
        painter.setBrush(QColor("#ffffff"))
        painter.drawEllipse(knob_x, 4, knob_size, knob_size)


class NoWheelComboBox(QComboBox):
    def wheelEvent(self, event: QEvent) -> None:
        event.ignore()


class NoWheelFontComboBox(QFontComboBox):
    def wheelEvent(self, event: QEvent) -> None:
        event.ignore()


class NoWheelSpinBox(QSpinBox):
    def wheelEvent(self, event: QEvent) -> None:
        event.ignore()


def runtime_root() -> Path:
    if getattr(sys, "frozen", False):
        return Path(sys.executable).resolve().parent
    return Path(__file__).resolve().parent


def find_app_root() -> Path:
    start = runtime_root()
    for parent in [start.parent, *start.parents]:
        if (parent / "Directory.Build.props").exists():
            return parent

    packaged_root = start.parent.parent
    if (packaged_root / "service").exists():
        return packaged_root

    return packaged_root


def default_dist_service_dir(app_root: Path) -> Path:
    packaged = app_root / "service"
    if packaged.exists():
        return packaged
    return app_root / "dist" / "service"


REPO_ROOT = find_app_root()
SERVICE_PROJECT = REPO_ROOT / "src" / "Service" / "Service.csproj"
DIST_SERVICE_DIR = default_dist_service_dir(REPO_ROOT)
SERVICE_ASSEMBLY = "PocketAgents.Service"
LOG_LIMIT_LINES = 1200
PAGE_KEYS = ["overview", "telegram", "system", "appearance", "logs"]


THEMES: dict[str, dict[str, str]] = {
    "Clash Dark": {
        "background": "#2a2837",
        "sidebar": "#444452",
        "surface": "#686871",
        "input": "#2d2a3a",
        "border": "#524e5e",
        "text": "#ffffff",
        "muted": "#e4e4e8",
        "sidebar_text": "#ffffff",
        "accent": "#1cabc9",
        "button": "#707078",
        "button_text": "#ffffff",
        "nav_active": "#343242",
        "nav_hover": "#4c4c5a",
        "success": "#3ec97e",
        "danger": "#d84343",
        "toggle_off": "#403d43",
    },
    "Graphite": {
        "background": "#202226",
        "sidebar": "#2b2e34",
        "surface": "#343840",
        "input": "#23262b",
        "border": "#4a4e56",
        "text": "#ebeef2",
        "muted": "#c7cdd3",
        "sidebar_text": "#ebeef2",
        "accent": "#36a379",
        "button": "#4c525c",
        "button_text": "#ffffff",
        "nav_active": "#272a30",
        "nav_hover": "#3a3e46",
        "success": "#36c680",
        "danger": "#da4949",
        "toggle_off": "#414141",
    },
    "Cloud": {
        "background": "#f4f7fa",
        "sidebar": "#262d38",
        "surface": "#ffffff",
        "input": "#fafcfd",
        "border": "#dce2e8",
        "text": "#1c242c",
        "muted": "#5f6a74",
        "sidebar_text": "#ffffff",
        "accent": "#2084aa",
        "button": "#2084aa",
        "button_text": "#ffffff",
        "nav_active": "#2084aa",
        "nav_hover": "#343d4b",
        "success": "#2aae70",
        "danger": "#d24646",
        "toggle_off": "#bec4ca",
    },
}


def default_home() -> Path:
    configured = os.environ.get("POCKETAGENTS_HOME")
    if configured:
        return Path(configured).expanduser()
    return Path.home() / ".pocketagents"


def handoff_launcher_path() -> Path:
    packaged = runtime_root().parent / "PocketAgents"
    if packaged.is_file():
        return packaged
    return Path(__file__).resolve().parent / "run.sh"


def tmux_runtime_path() -> Path | None:
    configured = os.environ.get("POCKETAGENTS_TMUX_PATH", "").strip()
    candidates = [
        Path(configured).expanduser() if configured else None,
        runtime_root().parent / "tools" / "tmux" / "bin" / "tmux",
        find_app_root() / "dist" / "PocketAgents-linux-x64" / "tools" / "tmux" / "bin" / "tmux",
        Path("/opt/homebrew/bin/tmux"),
        Path("/usr/local/bin/tmux"),
    ]
    for candidate in candidates:
        if candidate is not None and candidate.is_file():
            return candidate.resolve()
    resolved = shutil.which("tmux")
    return Path(resolved).resolve() if resolved else None


def interactive_cli_arguments(agent: str, arguments: list[str]) -> list[str]:
    if agent == "CodexCli" and "--no-alt-screen" not in arguments:
        return ["--no-alt-screen", *arguments]
    return arguments


def find_session_transcript(agent: str, session_id: str) -> Path | None:
    root = Path.home() / (".codex/sessions" if agent == "CodexCli" else ".claude/projects")
    if not root.exists():
        return None
    matches = [
        path for path in root.rglob(f"*{session_id}*.jsonl")
        if "subagents" not in path.parts
    ]
    return max(matches, key=lambda path: path.stat().st_mtime, default=None)


def find_active_claude_transcript(workspace: str, root: Path | None = None) -> tuple[str, Path] | None:
    transcript_root = root or Path.home() / ".claude" / "projects"
    if not transcript_root.exists():
        return None
    target_workspace = str(Path(workspace).expanduser().resolve())
    candidates = sorted(
        (
            path for path in transcript_root.rglob("*.jsonl")
            if "subagents" not in path.parts
        ),
        key=lambda path: path.stat().st_mtime,
        reverse=True,
    )
    for path in candidates:
        try:
            with path.open("rb") as stream:
                stream.seek(0, os.SEEK_END)
                length = stream.tell()
                stream.seek(max(0, length - 512 * 1024))
                lines = stream.read().decode("utf-8", errors="replace").splitlines()
        except OSError:
            continue
        for line in reversed(lines):
            try:
                record = json.loads(line)
            except json.JSONDecodeError:
                continue
            if not isinstance(record, dict) or not record.get("sessionId") or not record.get("cwd"):
                continue
            try:
                record_workspace = str(Path(str(record["cwd"])).expanduser().resolve())
            except OSError:
                continue
            if record_workspace == target_workspace:
                return str(record["sessionId"]), path.resolve()
    return None


def run_tmux_cli() -> int:
    try:
        marker = sys.argv.index("--tmux-cli")
        agent = sys.argv[marker + 1]
    except (ValueError, IndexError):
        print("PocketAgents tmux CLI 参数不完整。", file=sys.stderr)
        return 2

    arguments = sys.argv[marker + 2:]
    if agent not in ("CodexCli", "ClaudeCli"):
        print("Codex Desktop 不使用 tmux CLI 包装器。", file=sys.stderr)
        return 2
    if arguments[:1] == ["--"]:
        arguments = arguments[1:]
    command_name = "codex" if agent == "CodexCli" else "claude"
    cli = shutil.which(command_name)
    if not cli:
        print(f"没有在 PATH 中找到 {command_name}。", file=sys.stderr)
        return 127

    direct_codex = {"exec", "app-server", "completion", "mcp", "login", "logout", "cloud", "apply", "sandbox", "features", "plugin"}
    direct_claude = {"mcp", "doctor", "install", "update"}
    first = arguments[0] if arguments else ""
    direct = (
        first in (direct_codex if agent == "CodexCli" else direct_claude)
        or first in {"-h", "--help", "-V", "--version"}
        or (agent == "ClaudeCli" and any(arg in {"-p", "--print"} for arg in arguments))
    )
    if direct:
        os.execv(cli, [cli, *arguments])

    arguments = interactive_cli_arguments(agent, arguments)

    tmux = tmux_runtime_path()
    if tmux is None:
        print("PocketAgents tmux 运行时不可用，请重新运行或重新解压发布包。", file=sys.stderr)
        return 127

    workspace = str(Path.cwd().resolve())
    ensure_workspace_memory_policy(Path(workspace))
    expected_prefix = f"pocketagents-{'codex' if agent == 'CodexCli' else 'claude'}-"
    requested_session = os.environ.get("POCKETAGENTS_TMUX_SESSION_NAME", "").strip()
    session = requested_session if requested_session.startswith(expected_prefix) else f"{expected_prefix}{uuid.uuid4().hex[:10]}"
    child_path = os.environ.get("PATH", "")
    bundled_xclip = tmux.parent.parent.parent / "xclip" / "bin"
    if bundled_xclip.is_dir():
        child_path = f"{bundled_xclip}{os.pathsep}{child_path}"
    original_library_path = os.environ.get("POCKETAGENTS_ORIGINAL_LD_LIBRARY_PATH", "")
    child_environment = [
        "env",
        "-u",
        "TMUX",
        "-u",
        "_PYI_APPLICATION_HOME_DIR",
        "-u",
        "_PYI_ARCHIVE_FILE",
        "-u",
        "_PYI_PARENT_PROCESS_LEVEL",
        "-u",
        "_PYI_SPLASH_IPC",
        "-u",
        "_MEIPASS2",
        "-u",
        "LD_LIBRARY_PATH",
        "-u",
        "LD_LIBRARY_PATH_ORIG",
        "-u",
        "POCKETAGENTS_ORIGINAL_LD_LIBRARY_PATH",
        "PYINSTALLER_RESET_ENVIRONMENT=1",
        f"TERM={os.environ.get('TERM', 'xterm-256color')}",
        f"PATH={child_path}",
        f"POCKETAGENTS_TMUX_SESSION={session}",
    ]
    if agent == "ClaudeCli":
        child_environment.append("CLAUDE_CODE_DISABLE_AUTO_MEMORY=1")
    if original_library_path:
        child_environment.append(f"LD_LIBRARY_PATH={original_library_path}")
    child_command = shlex.join([
        *child_environment,
        cli,
        *arguments,
    ])
    environment = os.environ.copy()
    environment.pop("TMUX", None)
    packaged_library_path = environment.get("LD_LIBRARY_PATH_ORIG")
    for key in list(environment):
        if key.startswith("_PYI_") or key in {"_MEIPASS2", "LD_LIBRARY_PATH_ORIG"}:
            environment.pop(key, None)
    environment["PYINSTALLER_RESET_ENVIRONMENT"] = "1"
    if packaged_library_path is not None:
        environment["LD_LIBRARY_PATH"] = packaged_library_path
    bundled_lib = tmux.parent.parent / "lib"
    if bundled_lib.is_dir():
        current = environment.get("LD_LIBRARY_PATH", "")
        environment["LD_LIBRARY_PATH"] = f"{bundled_lib}{os.pathsep}{current}" if current else str(bundled_lib)
    tmux_config = tmux.parent.parent / "tmux.conf"
    tmux_prefix = [str(tmux)]
    if tmux_config.is_file():
        tmux_prefix.extend(["-f", str(tmux_config)])
    tmux_prefix.extend(["-L", "pocketagents"])
    subprocess.run(
        [*tmux_prefix, "source-file", str(tmux_config)],
        env=environment,
        stdout=subprocess.DEVNULL,
        stderr=subprocess.DEVNULL,
        check=False,
    )
    os.execve(
        tmux,
        [*tmux_prefix, "new-session", "-A", "-s", session, "-c", workspace, child_command],
        environment,
    )


def write_atomic_text(path: Path, content: str) -> None:
    path.parent.mkdir(parents=True, exist_ok=True)
    temp_path = path.with_name(f".{path.name}.tmp-{os.getpid()}")
    temp_path.write_text(content, encoding="utf-8")
    temp_path.replace(path)


MEMORY_POLICY_START = "<!-- PocketAgents unified memory: start -->"
MEMORY_POLICY_END = "<!-- PocketAgents unified memory: end -->"
MEMORY_POLICY_BLOCK = f'''{MEMORY_POLICY_START}
## Unified Project Memory

1. At every new conversation start, read permanent `~/.pocketagents/MEMORY.md` plus workspace `MEMORY.md`, `AGENTS.md`, and `CLAUDE.md` before the first substantive response.
2. After every completed substantive turn, before the final response, automatically save and compact both memory scopes even without an explicit request.
3. Store cross-project preferences/general conventions in permanent memory; store project decisions, constraints, verified facts, and unfinished work in workspace `MEMORY.md`.
4. Remove obsolete, resolved, unrelated, incidental, and duplicate details while preserving important memory. Compress before deleting; never remove essentials solely for length.
5. Keep each memory file normally within about 3,000 Chinese characters or 1,500 English words as a soft limit.
6. Never save secrets, credentials, raw conversations, transient logs, one-off errors, or guesses. Never use Claude private auto-memory or write memory into `AGENTS.md`, `CLAUDE.md`, or `TASK_MEMORY.md`.
{MEMORY_POLICY_END}
'''


def ensure_workspace_memory_policy(workspace: Path) -> None:
    if not workspace.is_dir():
        return
    memory = workspace / "MEMORY.md"
    if not memory.exists():
        write_atomic_text(memory, "# Project Memory\n")
    for name in ("AGENTS.md", "CLAUDE.md"):
        ensure_memory_instruction_file(workspace / name)


def ensure_memory_instruction_file(path: Path) -> None:
    current = path.read_text(encoding="utf-8") if path.exists() else ""
    start = current.find(MEMORY_POLICY_START)
    end = current.find(MEMORY_POLICY_END, start) if start >= 0 else -1
    if start >= 0 and end >= 0:
        end += len(MEMORY_POLICY_END)
        updated = current[:start].rstrip() + "\n\n" + MEMORY_POLICY_BLOCK + current[end:].lstrip("\r\n")
    else:
        updated = current.rstrip() + ("\n\n" if current.strip() else "") + MEMORY_POLICY_BLOCK
    write_atomic_text(path, updated.rstrip() + "\n")


def ensure_claude_handoff_permission(settings_path: Path, rule: str) -> None:
    try:
        settings = json.loads(settings_path.read_text(encoding="utf-8"))
    except (OSError, json.JSONDecodeError):
        settings = {}
    if not isinstance(settings, dict):
        settings = {}
    permissions = settings.get("permissions")
    if not isinstance(permissions, dict):
        permissions = {}
        settings["permissions"] = permissions
    allowed = permissions.get("allow")
    if not isinstance(allowed, list):
        allowed = []
    allowed = [
        item for item in allowed
        if not (
            isinstance(item, str)
            and "--handoff-request" in item
            and "--agent ClaudeCli" in item
        )
    ]
    allowed.append(rule)
    permissions["allow"] = allowed
    environment = settings.get("env")
    if not isinstance(environment, dict):
        environment = {}
        settings["env"] = environment
    environment["CLAUDE_CODE_DISABLE_AUTO_MEMORY"] = "1"
    write_atomic_text(settings_path, json.dumps(settings, ensure_ascii=False, indent=2) + "\n")


def run_handoff_request() -> int:
    def option(name: str) -> str:
        try:
            return sys.argv[sys.argv.index(name) + 1]
        except (ValueError, IndexError):
            return ""

    agent = option("--agent")
    session_id = option("--session") or os.environ.get(
        "CODEX_THREAD_ID" if agent == "CodexCli" else "CLAUDE_SESSION_ID",
        "",
    )
    workspace = option("--workspace") or os.environ.get(
        "CLAUDE_PROJECT_DIR" if agent == "ClaudeCli" else "",
        "",
    ) or os.getcwd()
    transcript_path: Path | None = None
    if agent == "ClaudeCli" and not session_id:
        detected = find_active_claude_transcript(workspace)
        if detected is not None:
            session_id, transcript_path = detected
    home_text = option("--home")
    home = Path(home_text).expanduser() if home_text else default_home()
    if agent not in ("CodexCli", "ClaudeCli") or not session_id or not workspace:
        print("PocketAgents handoff 参数不完整。", file=sys.stderr)
        return 2

    request_id = uuid.uuid4().hex
    handoff_root = home / "data" / "handoff"
    request_path = handoff_root / "inbox" / f"{request_id}.json"
    result_path = handoff_root / "results" / f"{request_id}.json"
    payload = {
        "requestId": request_id,
        "agent": agent,
        "sessionId": session_id,
        "workspace": str(Path(workspace).expanduser().resolve()),
        "requestedAt": time.strftime("%Y-%m-%dT%H:%M:%SZ", time.gmtime()),
        "tmuxSession": os.environ.get("POCKETAGENTS_TMUX_SESSION", ""),
        "transcriptPath": str(transcript_path or find_session_transcript(agent, session_id) or ""),
    }
    write_atomic_text(request_path, json.dumps(payload, ensure_ascii=False, indent=2) + "\n")

    deadline = time.monotonic() + 20
    while time.monotonic() < deadline:
        if result_path.exists():
            try:
                result = json.loads(result_path.read_text(encoding="utf-8"))
                result_path.unlink(missing_ok=True)
                print(str(result.get("message") or "移交处理完成。"))
                return 0 if result.get("success") else 2
            except (OSError, json.JSONDecodeError):
                pass
        time.sleep(0.2)

    print("PocketAgents 服务没有响应移交请求，请确认总开关已经开启。", file=sys.stderr)
    return 2


def install_handoff_integrations(home: Path) -> list[str]:
    launcher = handoff_launcher_path().resolve()
    quoted_launcher = shlex.quote(str(launcher))
    quoted_home = shlex.quote(str(home.resolve()))
    messages: list[str] = []

    permanent_memory = home / "MEMORY.md"
    if not permanent_memory.exists():
        write_atomic_text(permanent_memory, "# Permanent Memory\n")

    ensure_memory_instruction_file(Path.home() / ".codex" / "AGENTS.md")
    ensure_memory_instruction_file(Path.home() / ".claude" / "CLAUDE.md")
    messages.append("Codex/Claude 全局统一记忆规则已安装")

    if current_platform() != "Windows":
        shell_integration = Path.home() / ".config" / "pocketagents" / "shell-integration.sh"
        write_atomic_text(
            shell_integration,
            f'''# Generated by PocketAgents. Interactive CLIs share a tmux session for Telegram handoff.
codex() {{ {quoted_launcher} --tmux-cli CodexCli -- --no-alt-screen "$@"; }}
claude() {{ {quoted_launcher} --tmux-cli ClaudeCli -- "$@"; }}
''',
        )
        source_line = f'[ -f {shlex.quote(str(shell_integration))} ] && . {shlex.quote(str(shell_integration))}'
        marker_start = "# >>> PocketAgents tmux integration >>>"
        marker_end = "# <<< PocketAgents tmux integration <<<"
        block = f"{marker_start}\n{source_line}\n{marker_end}\n"
        rc_paths = [Path.home() / ".bashrc", Path.home() / ".zshrc"]
        if current_platform() == "Darwin":
            rc_paths.extend([Path.home() / ".bash_profile", Path.home() / ".zprofile"])
        for rc_path in rc_paths:
            if rc_path.name == ".zshrc" and not rc_path.exists() and shutil.which("zsh") is None:
                continue
            try:
                current = rc_path.read_text(encoding="utf-8") if rc_path.exists() else ""
                start = current.find(marker_start)
                end = current.find(marker_end, start + len(marker_start)) if start >= 0 else -1
                if start >= 0 and end >= 0:
                    end += len(marker_end)
                    current = current[:start].rstrip() + "\n\n" + current[end:].lstrip("\n")
                write_atomic_text(rc_path, current.rstrip() + "\n\n" + block)
            except OSError as exc:
                messages.append(f"shell 集成写入失败：{rc_path}: {exc}")
        messages.append(f"tmux shell 集成已安装：{shell_integration}")

    claude_command = Path.home() / ".claude" / "commands" / "handoff.md"
    claude_handoff_command = f"{quoted_launcher} --handoff-request --home {quoted_home} --agent ClaudeCli"
    claude_permission_rule = f"Bash({claude_handoff_command})"
    ensure_claude_handoff_permission(Path.home() / ".claude" / "settings.json", claude_permission_rule)
    write_atomic_text(
        claude_command,
        f'''---
description: 将当前 Claude Code 会话自动移交到 PocketAgents Telegram。
allowed-tools: [{json.dumps(claude_permission_rule)}]
---

PocketAgents 桌面会话移交结果：

!`{quoted_launcher} --handoff-request --home {quoted_home} --agent ClaudeCli`

向用户简短报告上面的移交结果，不要执行其他操作。
''',
    )
    messages.append("Claude handoff 权限规则已安装")
    messages.append(f"Claude /handoff 已安装：{claude_command}")

    plugin_root = Path.home() / "plugins" / "pocketagents-handoff"
    manifest = {
        "name": "pocketagents-handoff",
        "version": "0.1.0",
        "description": "Transfer the current Codex CLI session to PocketAgents Telegram.",
        "author": {"name": "PocketAgents"},
        "interface": {
            "displayName": "PocketAgents Handoff",
            "shortDescription": "Continue the current session from Telegram",
            "longDescription": "Transfers the current Codex thread and workspace to the configured PocketAgents Telegram bot.",
            "developerName": "PocketAgents",
            "category": "Productivity",
            "capabilities": [],
            "defaultPrompt": "Transfer this Codex session to PocketAgents Telegram.",
        },
    }
    write_atomic_text(
        plugin_root / ".codex-plugin" / "plugin.json",
        json.dumps(manifest, ensure_ascii=False, indent=2) + "\n",
    )
    write_atomic_text(
        plugin_root / "commands" / "handoff.md",
        f'''---
description: 将当前 Codex CLI 会话自动移交到 PocketAgents Telegram。
---

只运行一次下面的 shell 命令，然后简短报告命令输出，不要执行其他工作：

```bash
{quoted_launcher} --handoff-request --home {quoted_home} --agent CodexCli
```
''',
    )

    codex_skill = Path.home() / ".codex" / "skills" / "handoff" / "SKILL.md"
    write_atomic_text(
        codex_skill,
        f'''---
name: handoff
description: 将当前 Codex CLI 会话自动移交到 PocketAgents Telegram；用户要求 handoff、切换到手机或继续在 Telegram 对话时使用。
---

只运行一次下面的 shell 命令，然后简短报告命令输出，不要执行其他工作：

```bash
{quoted_launcher} --handoff-request --home {quoted_home} --agent CodexCli
```
''',
    )
    messages.append(f"Codex $handoff Skill 已安装：{codex_skill}")

    memory_instructions = '''Use permanent cross-project memory at ~/.pocketagents/MEMORY.md and project memory at the current workspace MEMORY.md.

At every new conversation start, before the first substantive response, read permanent memory plus workspace MEMORY.md, AGENTS.md, and CLAUDE.md. After every completed substantive turn, before the final response, automatically save and compact both scopes even without an explicit request. Store cross-project preferences/general conventions permanently and project decisions/constraints/verified facts/unfinished work in workspace MEMORY.md. Remove obsolete, resolved, unrelated, incidental, and duplicate details while preserving important memory. Keep each file normally within about 3,000 Chinese characters or 1,500 English words as a soft limit; compress before deleting and never remove essentials solely for length. Never save secrets, credentials, raw conversations, transient logs, one-off errors, or guesses. Never use Claude private auto-memory or write memory into AGENTS.md, CLAUDE.md, or TASK_MEMORY.md.
'''
    codex_memory_skill = Path.home() / ".codex" / "skills" / "project-memory" / "SKILL.md"
    write_atomic_text(
        codex_memory_skill,
        f'''---
name: project-memory
description: Read, consolidate, or save durable project memory in MEMORY.md; use when the user asks to read memory, remember decisions, save progress, resume prior work, or standardize agent memory.
---

{memory_instructions}''',
    )
    messages.append(f"Codex $project-memory Skill 已安装：{codex_memory_skill}")

    claude_memory_skill = Path.home() / ".claude" / "skills" / "project-memory" / "SKILL.md"
    write_atomic_text(
        claude_memory_skill,
        f'''---
name: project-memory
description: Read, consolidate, or save durable project memory in MEMORY.md; use when the user asks to read memory, remember decisions, save progress, resume prior work, or standardize agent memory.
---

{memory_instructions}''',
    )
    messages.append(f"Claude project-memory Skill 已安装：{claude_memory_skill}")

    claude_memory_command = Path.home() / ".claude" / "commands" / "project-memory.md"
    write_atomic_text(
        claude_memory_command,
        f'''---
description: 读取或规范保存当前项目的长期记忆到 MEMORY.md。
---

{memory_instructions}

根据用户在命令后的要求读取或更新记忆：$ARGUMENTS
''',
    )
    messages.append(f"Claude /project-memory 已安装：{claude_memory_command}")

    marketplace_path = Path.home() / ".agents" / "plugins" / "marketplace.json"
    try:
        marketplace = json.loads(marketplace_path.read_text(encoding="utf-8"))
    except (OSError, json.JSONDecodeError):
        marketplace = {"name": "personal", "interface": {"displayName": "Personal"}, "plugins": []}
    plugins = marketplace.setdefault("plugins", [])
    entry = {
        "name": "pocketagents-handoff",
        "source": {"source": "local", "path": "./plugins/pocketagents-handoff"},
        "policy": {"installation": "INSTALLED_BY_DEFAULT", "authentication": "ON_INSTALL"},
        "category": "Productivity",
    }
    plugins[:] = [item for item in plugins if item.get("name") != "pocketagents-handoff"]
    plugins.append(entry)
    write_atomic_text(marketplace_path, json.dumps(marketplace, ensure_ascii=False, indent=2) + "\n")

    rules_path = Path.home() / ".codex" / "rules" / "pocketagents.rules"
    rule = f"prefix_rule(pattern=[{json.dumps(str(launcher))}, \"--handoff-request\"], decision=\"allow\")\n"
    write_atomic_text(rules_path, rule)

    codex = shutil.which("codex")
    if codex:
        try:
            installed = subprocess.run(
                [codex, "plugin", "add", "pocketagents-handoff@personal", "--json"],
                capture_output=True,
                text=True,
                timeout=20,
                check=False,
            )
            output = f"{installed.stdout}\n{installed.stderr}".lower()
            if installed.returncode == 0 or "already installed" in output:
                messages.append("Codex handoff 插件已安装")
            else:
                messages.append(f"Codex 插件安装失败：{installed.stderr.strip() or installed.stdout.strip()}")
        except (OSError, subprocess.SubprocessError) as exc:
            messages.append(f"Codex 插件安装失败：{exc}")
    else:
        messages.append("未检测到 Codex CLI，已准备插件文件，安装 Codex 后会自动启用")
    return messages


def quote_command_part(value: str) -> str:
    if current_platform() == "Windows":
        escaped = value.replace('"', r'\"')
        return f'"{escaped}"' if any(ch.isspace() for ch in escaped) else escaped
    return shlex.quote(value)


def format_command(program: str, args: list[str]) -> str:
    return " ".join([quote_command_part(program), *(quote_command_part(arg) for arg in args)])


def current_platform() -> str:
    override = os.environ.get("POCKETAGENTS_PLATFORM_OVERRIDE", "").strip()
    return override or platform.system()


def service_dist_dir() -> Path:
    override = os.environ.get("POCKETAGENTS_DIST_SERVICE_DIR", "").strip()
    return Path(override).expanduser() if override else DIST_SERVICE_DIR


def resolve_service_command(home: Path) -> tuple[str, list[str]]:
    override = os.environ.get("POCKETAGENTS_SERVICE_PATH", "").strip()
    dist_service_dir = service_dist_dir()
    candidates: list[Path] = []
    if override:
        candidates.append(Path(override).expanduser())

    if current_platform() == "Windows":
        candidates.append(dist_service_dir / f"{SERVICE_ASSEMBLY}.exe")
    else:
        candidates.append(dist_service_dir / SERVICE_ASSEMBLY)
    candidates.append(dist_service_dir / f"{SERVICE_ASSEMBLY}.dll")

    for candidate in candidates:
        if candidate.exists():
            if candidate.suffix.lower() == ".dll":
                return "dotnet", [str(candidate), "--home", str(home)]
            return str(candidate), ["--home", str(home)]

    return "dotnet", ["run", "--project", str(SERVICE_PROJECT), "--", "--home", str(home)]


def resolve_icon_path() -> Path | None:
    candidates = [
        REPO_ROOT / "assets" / "logo.png",
        Path(__file__).resolve().parent / "assets" / "logo.png",
        REPO_ROOT / "QtDesktop" / "assets" / "logo.png",
        REPO_ROOT / "legacy" / "WindowsForms" / "Assets" / "logo.png",
    ]
    return next((candidate for candidate in candidates if candidate.exists()), None)


def run_self_test() -> int:
    def check(condition: bool, message: str) -> None:
        if not condition:
            raise AssertionError(message)

    saved_env = {
        key: os.environ.get(key)
        for key in (
            "POCKETAGENTS_PLATFORM_OVERRIDE",
            "POCKETAGENTS_DIST_SERVICE_DIR",
            "POCKETAGENTS_SERVICE_PATH",
        )
    }

    def set_env(**values: str | None) -> None:
        for key, value in values.items():
            if value is None:
                os.environ.pop(key, None)
            else:
                os.environ[key] = value

    try:
        config = default_config()
        profiles = config.get("botProfiles", [])
        check(len(profiles) >= 2, "default config should include Codex and Claude profiles")
        check(profiles[0].get("agent") == "CodexCli", "first default profile should be CodexCli")
        check(profiles[1].get("agent") == "ClaudeCli", "second default profile should be ClaudeCli")
        check(profile_template("CodexCli").get("cliPath") == "codex", "Codex template should use codex CLI")
        check(profile_template("CodexDesktop").get("agent") == "CodexDesktop", "Codex Desktop template should use app-server backend")
        check(profile_template("CodexDesktop").get("cliPath") == "codex", "Codex Desktop template should resolve the Codex app-server executable")
        check(profile_template("ClaudeCli").get("cliPath") == "claude", "Claude template should use claude CLI")
        check(interactive_cli_arguments("CodexCli", ["resume"]) == ["--no-alt-screen", "resume"], "Codex tmux CLI should preserve terminal scrollback")
        check(interactive_cli_arguments("CodexCli", ["--no-alt-screen"]).count("--no-alt-screen") == 1, "Codex inline flag should not be duplicated")
        check(interactive_cli_arguments("ClaudeCli", []) == [], "Claude tmux CLI arguments should remain unchanged")
        check(resolve_icon_path() is not None, "Qt icon should resolve from source or package assets")
        check(NoWheelComboBox.wheelEvent is not QComboBox.wheelEvent, "combo boxes should ignore wheel changes")
        check(NoWheelSpinBox.wheelEvent is not QSpinBox.wheelEvent, "spin boxes should ignore wheel changes")
        check(config["appearance"]["fontSize"] == 13, "default appearance should include font size")
        check(config["appearance"]["fontWeight"] == 400, "default appearance should include font style")
        check(config_errors(config) == ["至少启用一个 Telegram Profile"], "disabled default config should not be runnable")
        valid_profile = config["botProfiles"][0]
        valid_profile.update({
            "enabled": True,
            "botToken": "token",
            "allowedUserId": "42",
            "workspace": str(Path.cwd()),
            "cliPath": sys.executable,
        })
        check(not config_errors(config), "complete enabled profile should be runnable")
        desktop_config = default_config()
        desktop_profile = profile_template("CodexDesktop")
        desktop_profile.update({
            "enabled": True,
            "botToken": "token",
            "allowedUserId": "42",
            "workspace": str(Path.cwd()),
            "cliPath": "",
        })
        desktop_config["botProfiles"] = [desktop_profile]
        check(not config_errors(desktop_config), "Codex Desktop profile should not require a CLI PATH entry")

        home = Path("/tmp/pocket agents home")
        with tempfile.TemporaryDirectory(prefix="pocketagents-qt-selftest-") as root:
            root_path = Path(root)

            claude_settings = root_path / ".claude" / "settings.json"
            write_atomic_text(
                claude_settings,
                json.dumps({"theme": "dark", "permissions": {"allow": ["Bash(git status)"]}}),
            )
            handoff_rule = "Bash(/opt/PocketAgents --handoff-request --home /tmp/home --agent ClaudeCli)"
            ensure_claude_handoff_permission(claude_settings, handoff_rule)
            ensure_claude_handoff_permission(claude_settings, handoff_rule)
            saved_settings = json.loads(claude_settings.read_text(encoding="utf-8"))
            check(saved_settings["theme"] == "dark", "Claude permission install should preserve settings")
            check(saved_settings["permissions"]["allow"].count(handoff_rule) == 1, "Claude handoff rule should be idempotent")
            check("Bash(git status)" in saved_settings["permissions"]["allow"], "Claude permission install should preserve other rules")

            transcript_root = root_path / "claude-projects"
            transcript_root.mkdir()
            wrong_transcript = transcript_root / "wrong-session.jsonl"
            active_transcript = transcript_root / "active-session.jsonl"
            write_atomic_text(
                wrong_transcript,
                json.dumps({"type": "user", "sessionId": "wrong-session", "cwd": "/tmp/other"}) + "\n",
            )
            write_atomic_text(
                active_transcript,
                json.dumps({"type": "user", "sessionId": "active-session", "cwd": str(root_path)}) + "\n",
            )
            detected_transcript = find_active_claude_transcript(str(root_path), transcript_root)
            check(detected_transcript == ("active-session", active_transcript.resolve()), "Claude session fallback should match the current workspace")

            linux_dir = root_path / "linux"
            linux_dir.mkdir()
            linux_apphost = linux_dir / SERVICE_ASSEMBLY
            linux_apphost.touch()
            (linux_dir / f"{SERVICE_ASSEMBLY}.dll").touch()
            set_env(
                POCKETAGENTS_PLATFORM_OVERRIDE="Linux",
                POCKETAGENTS_DIST_SERVICE_DIR=str(linux_dir),
                POCKETAGENTS_SERVICE_PATH=None,
            )
            program, args = resolve_service_command(home)
            check(Path(program) == linux_apphost, "Linux resolver should prefer apphost")
            check(args == ["--home", str(home)], "Linux apphost args should pass home")

            dll_dir = root_path / "dll"
            dll_dir.mkdir()
            service_dll = dll_dir / f"{SERVICE_ASSEMBLY}.dll"
            service_dll.touch()
            set_env(
                POCKETAGENTS_PLATFORM_OVERRIDE="Linux",
                POCKETAGENTS_DIST_SERVICE_DIR=str(dll_dir),
                POCKETAGENTS_SERVICE_PATH=None,
            )
            program, args = resolve_service_command(home)
            check(program == "dotnet", "dll resolver should use dotnet")
            check(args == [str(service_dll), "--home", str(home)], "dll resolver args should pass dll and home")

            windows_dir = root_path / "windows"
            windows_dir.mkdir()
            windows_exe = windows_dir / f"{SERVICE_ASSEMBLY}.exe"
            windows_exe.touch()
            (windows_dir / f"{SERVICE_ASSEMBLY}.dll").touch()
            set_env(
                POCKETAGENTS_PLATFORM_OVERRIDE="Windows",
                POCKETAGENTS_DIST_SERVICE_DIR=str(windows_dir),
                POCKETAGENTS_SERVICE_PATH=None,
            )
            program, args = resolve_service_command(home)
            check(Path(program) == windows_exe, "Windows resolver should prefer exe")
            check(args == ["--home", str(home)], "Windows exe args should pass home")
            command = format_command(program, args)
            check(f'"{home}"' in command, "Windows command formatting should quote paths with spaces")

        print("Qt self-test passed.")
        return 0
    except Exception as ex:
        print(f"Qt self-test failed: {ex}", file=sys.stderr)
        return 2
    finally:
        for key, value in saved_env.items():
            if value is None:
                os.environ.pop(key, None)
            else:
                os.environ[key] = value


def default_config() -> dict[str, Any]:
    workspace = str(REPO_ROOT)
    allowed_user = os.environ.get("POCKETAGENTS_TELEGRAM_USER_ID", "")
    return {
        "telegram": {
            "enabled": False,
            "botToken": "",
            "allowedUserId": "",
            "pollTimeoutSeconds": 25,
            "apiBaseUrl": os.environ.get("POCKETAGENTS_TELEGRAM_API_BASE_URL", "https://api.telegram.org"),
            "fileBaseUrl": os.environ.get("POCKETAGENTS_TELEGRAM_FILE_BASE_URL", "https://api.telegram.org/file"),
        },
        "botProfiles": [
            {
                "id": "codex",
                "displayName": "Codex CLI",
                "enabled": False,
                "agent": "CodexCli",
                "botToken": os.environ.get("POCKETAGENTS_CODEX_BOT_TOKEN", ""),
                "allowedUserId": allowed_user,
                "workspace": workspace,
                "cliPath": "codex",
                "model": "",
                "approvalPolicy": "on-request",
                "sandboxMode": "workspace-write",
                "dangerousBypass": False,
                "pollTimeoutSeconds": 25,
                "runTimeoutSeconds": 1800,
                "extraArguments": [],
            },
            {
                "id": "claude",
                "displayName": "Claude Code",
                "enabled": False,
                "agent": "ClaudeCli",
                "botToken": os.environ.get("POCKETAGENTS_CLAUDE_BOT_TOKEN", ""),
                "allowedUserId": allowed_user,
                "workspace": workspace,
                "cliPath": "claude",
                "model": "",
                "approvalPolicy": "on-request",
                "sandboxMode": "workspace-write",
                "dangerousBypass": False,
                "pollTimeoutSeconds": 25,
                "runTimeoutSeconds": 1800,
                "extraArguments": [],
            },
        ],
        "proxy": {
            "httpProxy": os.environ.get("http_proxy") or os.environ.get("HTTP_PROXY") or "",
            "httpsProxy": os.environ.get("https_proxy") or os.environ.get("HTTPS_PROXY") or "",
        },
        "codex": {
            "baseUrl": "",
            "projectsPath": "/api/projects",
            "threadsPath": "/api/projects/{projectId}/threads",
            "createThreadPath": "/api/projects/{projectId}/threads",
            "sendMessagePath": "/api/threads/{threadId}/messages",
            "approvalPath": "/api/approvals/{approvalId}",
        },
        "files": {
            "workspaceRoot": workspace,
            "maxSendBytes": 49 * 1024 * 1024,
        },
        "appearance": {
            "theme": "Clash Dark",
            "fontFamily": "",
            "fontSize": 13,
            "fontWeight": 400,
        },
    }


def profile_template(agent: str) -> dict[str, Any]:
    defaults = default_config()["botProfiles"]
    template_index = 1 if agent == "ClaudeCli" else 0
    template = deepcopy(defaults[template_index])
    if agent == "CodexDesktop":
        template.update({
            "id": "codex-desktop",
            "displayName": "Codex Desktop",
            "agent": "CodexDesktop",
            "cliPath": "codex",
        })
    return template


def clean_config_for_save(config: dict[str, Any]) -> dict[str, Any]:
    cleaned = deepcopy(config)
    for profile in cleaned.get("botProfiles", []):
        for key in ("effectiveId", "effectiveName", "effectiveWorkspace", "effectiveCliPath"):
            profile.pop(key, None)
    return cleaned


def profile_label(profile: dict[str, Any]) -> str:
    label = profile.get("displayName") or profile.get("id") or profile.get("agent") or "profile"
    state = "enabled" if profile.get("enabled") else "disabled"
    return f"{label} ({state})"


def first_proxy(config: dict[str, Any]) -> str:
    proxy = config.get("proxy") or {}
    return str(proxy.get("httpProxy") or proxy.get("httpsProxy") or "")


def config_errors(config: dict[str, Any]) -> list[str]:
    profiles = config.get("botProfiles")
    if not isinstance(profiles, list):
        return ["机器人配置格式无效"]

    enabled_profiles = [profile for profile in profiles if isinstance(profile, dict) and profile.get("enabled")]
    if not enabled_profiles:
        return ["至少启用一个 Telegram Profile"]

    errors: list[str] = []
    enabled_ids: set[str] = set()
    for index, profile in enumerate(enabled_profiles, start=1):
        label = str(profile.get("displayName") or profile.get("id") or f"Profile {index}").strip()
        profile_id = str(profile.get("id") or "").strip()
        if not profile_id:
            errors.append(f"{label}：Profile ID 不能为空")
        elif profile_id in enabled_ids:
            errors.append(f"{label}：Profile ID 必须唯一")
        enabled_ids.add(profile_id)

        if not str(profile.get("botToken") or "").strip():
            errors.append(f"{label}：Bot Token 不能为空")

        allowed_user = str(profile.get("allowedUserId") or "").strip()
        if not allowed_user.isdigit() or int(allowed_user or "0") <= 0:
            errors.append(f"{label}：用户 ID 必须是正整数")

        workspace_text = str(profile.get("workspace") or "").strip()
        workspace = Path(workspace_text).expanduser()
        if not workspace_text or not workspace.is_dir():
            errors.append(f"{label}：工作目录不存在")

        if profile.get("agent") != "CodexDesktop":
            cli = str(profile.get("cliPath") or "").strip()
            cli_path = Path(cli).expanduser()
            cli_available = bool(cli) and (cli_path.is_file() if cli_path.is_absolute() else shutil.which(cli) is not None)
            if not cli_available:
                display_cli = cli or "未设置"
                errors.append(f"{label}：找不到 CLI：{display_cli}")

    return errors


class ConfigStore:
    def __init__(self, home: Path) -> None:
        self.home = home.expanduser()

    @property
    def config_path(self) -> Path:
        return self.home / "data" / "config.json"

    def load(self) -> dict[str, Any]:
        if not self.config_path.exists():
            config = default_config()
            self.save(config)
            return config

        try:
            with self.config_path.open("r", encoding="utf-8") as handle:
                loaded = json.load(handle)
        except Exception as exc:
            broken = self.config_path.with_suffix(f".broken-{os.getpid()}.json")
            self.config_path.replace(broken)
            raise RuntimeError(f"配置文件无法解析，已备份为 {broken}") from exc

        config = default_config()
        for key, value in loaded.items():
            if isinstance(value, dict) and isinstance(config.get(key), dict):
                config[key].update(value)
            else:
                config[key] = value

        if not isinstance(config.get("botProfiles"), list) or not config["botProfiles"]:
            config["botProfiles"] = default_config()["botProfiles"]
        if not isinstance(config.get("proxy"), dict):
            config["proxy"] = default_config()["proxy"]
        if not isinstance(config.get("files"), dict):
            config["files"] = default_config()["files"]
        if not isinstance(config.get("appearance"), dict):
            config["appearance"] = default_config()["appearance"]
        return config

    def save(self, config: dict[str, Any]) -> None:
        self.config_path.parent.mkdir(parents=True, exist_ok=True)
        temp_path = self.config_path.with_suffix(".json.tmp")
        with temp_path.open("w", encoding="utf-8") as handle:
            json.dump(clean_config_for_save(config), handle, ensure_ascii=False, indent=2)
            handle.write("\n")
        temp_path.replace(self.config_path)


class MainWindow(QMainWindow):
    def __init__(self) -> None:
        super().__init__()
        self.setWindowTitle(APP_NAME)
        self.resize(1000, 760)
        self.setMinimumSize(QSize(800, 600))

        self.app_icon = self.style().standardIcon(QStyle.StandardPixmap.SP_ComputerIcon)
        icon_path = resolve_icon_path()
        if icon_path is not None:
            self.app_icon = QIcon(str(icon_path))
        self.setWindowIcon(self.app_icon)

        self.store = ConfigStore(default_home())
        self.config: dict[str, Any] = {}
        self.current_profile_index = 0
        self.service_process: QProcess | None = None
        self._loading_profile = False
        self._loading_config = False
        self.theme_name = "Clash Dark"
        self.font_family = QApplication.font().family()
        self.font_size = 13
        self.font_weight = 400
        self.nav_buttons: dict[str, QPushButton] = {}
        self.theme_buttons: dict[str, QPushButton] = {}
        self.service_smoke_ok = False
        self.exit_requested = False
        self.tray_icon: QSystemTrayIcon | None = None
        self.tray_status_action: QAction | None = None
        self._config_mtime_ns = 0

        self._create_actions()
        self._build_ui()
        self._build_tray_icon()
        self.load_config()
        self.config_watch_timer = QTimer(self)
        self.config_watch_timer.timeout.connect(self.reload_external_config)
        self.config_watch_timer.start(1000)
        if (
            os.environ.get("QT_QPA_PLATFORM") != "offscreen"
            and os.environ.get("POCKETAGENTS_DISABLE_INTEGRATION_INSTALL") != "1"
        ):
            QTimer.singleShot(100, self.install_handoff_commands)

    def install_handoff_commands(self) -> None:
        try:
            for message in install_handoff_integrations(self.store.home):
                self.append_log(f"[integration] {message}")
        except Exception as exc:
            self.append_log(f"[integration] /handoff 自动安装失败：{exc}")

    def _create_actions(self) -> None:
        reload_action = QAction("重新加载配置", self)
        reload_action.triggered.connect(self.load_config)
        self.addAction(reload_action)

    def _build_ui(self) -> None:
        root = QWidget()
        shell = QHBoxLayout(root)
        shell.setContentsMargins(0, 0, 0, 0)
        shell.setSpacing(0)

        self.sidebar = QWidget()
        self.sidebar.setObjectName("Sidebar")
        self.sidebar.setFixedWidth(130)
        sidebar_layout = QVBoxLayout(self.sidebar)
        sidebar_layout.setContentsMargins(0, 18, 0, 12)
        sidebar_layout.setSpacing(0)
        for key, text in [
            ("overview", "常规"),
            ("telegram", "Telegram"),
            ("system", "系统"),
            ("appearance", "外观"),
            ("logs", "日志"),
        ]:
            button = QPushButton(text)
            button.setObjectName("NavButton")
            button.setCheckable(True)
            button.setFixedHeight(44)
            button.clicked.connect(lambda _checked=False, page=key: self.show_page(page))
            self.nav_buttons[key] = button
            sidebar_layout.addWidget(button)
        sidebar_layout.addStretch(1)
        self.enabled_toggle = ToggleSwitch()
        self.enabled_toggle.setObjectName("Switch")
        self.enabled_toggle.setToolTip("启动或停止 PocketAgents 服务")
        self.enabled_toggle.toggled.connect(self.on_run_toggled)
        sidebar_layout.addWidget(self.enabled_toggle, 0, Qt.AlignmentFlag.AlignHCenter)
        shell.addWidget(self.sidebar)

        main = QWidget()
        main.setObjectName("Main")
        main_layout = QVBoxLayout(main)
        main_layout.setContentsMargins(18, 14, 14, 14)
        main_layout.setSpacing(6)

        header = QHBoxLayout()
        self.page_title = QLabel("常规")
        self.page_title.setObjectName("PageTitle")
        header.addWidget(self.page_title, 1)
        main_layout.addLayout(header)

        self.pages = QStackedWidget()
        self.pages.addWidget(self._build_overview_page())
        self.pages.addWidget(self._build_telegram_page())
        self.pages.addWidget(self._build_system_page())
        self.pages.addWidget(self._build_appearance_page())
        self.pages.addWidget(self._build_logs_page())
        main_layout.addWidget(self.pages, 1)

        shell.addWidget(main, 1)
        self.setCentralWidget(root)
        self.show_page("overview")

    def _build_tray_icon(self) -> None:
        if not QSystemTrayIcon.isSystemTrayAvailable():
            return

        menu = QMenu(self)
        self.tray_status_action = QAction("未在运行", self)
        self.tray_status_action.setEnabled(False)
        menu.addAction(self.tray_status_action)
        menu.addSeparator()

        show_action = QAction("显示窗口", self)
        show_action.triggered.connect(self.show_from_tray)
        menu.addAction(show_action)
        menu.addSeparator()

        exit_action = QAction("退出", self)
        exit_action.triggered.connect(self.exit_from_tray)
        menu.addAction(exit_action)

        self.tray_icon = QSystemTrayIcon(self.app_icon, self)
        self.tray_icon.setToolTip("PocketAgents - 未在运行")
        self.tray_icon.setContextMenu(menu)
        self.tray_icon.activated.connect(self.on_tray_activated)
        self.tray_icon.show()

    def on_tray_activated(self, reason: QSystemTrayIcon.ActivationReason) -> None:
        if reason in (QSystemTrayIcon.ActivationReason.DoubleClick, QSystemTrayIcon.ActivationReason.Trigger):
            self.show_from_tray()

    def show_from_tray(self) -> None:
        self.show()
        self.setWindowState(self.windowState() & ~Qt.WindowState.WindowMinimized | Qt.WindowState.WindowActive)
        if os.environ.get("QT_QPA_PLATFORM") != "offscreen":
            self.raise_()
            self.activateWindow()

    def exit_from_tray(self) -> None:
        self.exit_requested = True
        self.close()

    def _build_overview_page(self) -> QWidget:
        content = self._scroll_page()
        layout = self._scroll_layout(content)

        hero = self._card()
        hero_layout = QGridLayout(hero)
        hero_layout.setContentsMargins(14, 10, 14, 10)
        hero_layout.setHorizontalSpacing(12)
        hero_layout.setVerticalSpacing(2)
        title = QLabel("PocketAgents")
        title.setObjectName("CardTitleLarge")
        self.status_label = QLabel("未在运行")
        self.status_label.setObjectName("ValueText")
        route = QLabel("Telegram -> PocketAgents -> Codex Desktop / Codex CLI / Claude Code")
        route.setObjectName("HintText")
        hero_layout.addWidget(title, 0, 0)
        hero_layout.addWidget(self.status_label, 1, 0)
        hero_layout.addWidget(route, 2, 0)
        layout.addWidget(hero)

        self.runtime_label = QLabel("未在运行")
        self.provider_label = QLabel("未选择")
        self.proxy_label = QLabel("未设置")
        layout.addWidget(self._metric_card("运行状态", self.runtime_label))
        layout.addWidget(self._metric_card("当前代理", self.provider_label))
        layout.addWidget(self._metric_card("网络代理", self.proxy_label))
        layout.addStretch(1)
        return content

    def _build_telegram_page(self) -> QWidget:
        content = self._scroll_page()
        layout = self._scroll_layout(content)

        selector = self._card()
        selector_layout = QGridLayout(selector)
        selector_layout.setContentsMargins(14, 10, 14, 10)
        selector_layout.addWidget(self._label("Profile", bold=True), 0, 0)
        self.profile_combo = NoWheelComboBox()
        self.profile_combo.currentIndexChanged.connect(self.on_profile_changed)
        selector_layout.addWidget(self.profile_combo, 0, 1)
        add_codex = QPushButton("添加 Codex CLI")
        add_codex.clicked.connect(lambda: self.add_profile("CodexCli"))
        selector_layout.addWidget(add_codex, 0, 2)
        add_codex_desktop = QPushButton("添加 Codex Desktop")
        add_codex_desktop.clicked.connect(lambda: self.add_profile("CodexDesktop"))
        selector_layout.addWidget(add_codex_desktop, 0, 3)
        add_claude = QPushButton("添加 Claude")
        add_claude.clicked.connect(lambda: self.add_profile("ClaudeCli"))
        selector_layout.addWidget(add_claude, 0, 4)
        self.delete_profile_button = QPushButton("删除")
        self.delete_profile_button.setObjectName("DeleteButton")
        self.delete_profile_button.clicked.connect(self.delete_current_profile)
        selector_layout.addWidget(self.delete_profile_button, 0, 5)
        layout.addWidget(selector)

        self.profile_enabled_check = ToggleSwitch()
        self.profile_enabled_check.toggled.connect(self.sync_enabled_from_profile_check)
        layout.addWidget(self._toggle_card("开关状态", "控制当前 profile 是否参与 Telegram 轮询", self.profile_enabled_check))

        self.token_edit = QLineEdit()
        self.token_edit.setEchoMode(QLineEdit.EchoMode.Password)
        show_token = QToolButton()
        show_token.setText("显示")
        show_token.setCheckable(True)
        show_token.toggled.connect(self.toggle_token_visibility)
        layout.addWidget(self._field_card("Bot Token", "Telegram bot 的访问令牌", self.token_edit, show_token))

        self.allowed_user_edit = QLineEdit()
        layout.addWidget(self._field_card("用户 ID", "只允许这个 Telegram 用户控制本机", self.allowed_user_edit))

        self.id_edit = QLineEdit()
        layout.addWidget(self._field_card("Profile ID", "用于区分 Codex 与 Claude 的状态和会话", self.id_edit))

        self.display_name_edit = QLineEdit()
        layout.addWidget(self._field_card("显示名称", "Telegram 状态和日志里显示的名称", self.display_name_edit))

        self.agent_combo = NoWheelComboBox()
        self.agent_combo.addItems(["CodexDesktop", "CodexCli", "ClaudeCli"])
        self.agent_combo.currentTextChanged.connect(self.on_agent_changed)
        layout.addWidget(self._combo_card("Agent", "当前 Telegram bot 控制的 Codex Desktop 或 CLI 后端", self.agent_combo))

        save_telegram_button = QPushButton("保存 Telegram 配置")
        save_telegram_button.clicked.connect(self.save_and_apply)
        layout.addWidget(save_telegram_button, 0, Qt.AlignmentFlag.AlignRight)
        layout.addStretch(1)
        return content

    def _build_system_page(self) -> QWidget:
        content = self._scroll_page()
        layout = self._scroll_layout(content)

        self.proxy_edit = QLineEdit()
        self.proxy_edit.setPlaceholderText("http://127.0.0.1:7890")
        layout.addWidget(self._field_card("网络代理", "同时写入 httpProxy 与 httpsProxy", self.proxy_edit))

        self.workspace_edit = QLineEdit()
        browse_workspace = QToolButton()
        browse_workspace.setText("浏览")
        browse_workspace.clicked.connect(self.browse_workspace)
        layout.addWidget(self._field_card("工作目录", "CLI 运行目录和 Telegram 文件根目录", self.workspace_edit, browse_workspace))

        self.cli_path_edit = QLineEdit()
        layout.addWidget(self._field_card("CLI 路径", "Codex Desktop/app-server、codex、claude 或可执行文件路径", self.cli_path_edit))

        self.home_edit = QLineEdit(str(self.store.home))
        browse_home = QToolButton()
        browse_home.setText("选择")
        browse_home.clicked.connect(self.browse_home)
        layout.addWidget(self._field_card("Home", "~/.pocketagents 或自定义配置目录", self.home_edit, browse_home))

        self.startup_toggle = ToggleSwitch()
        self.startup_toggle.toggled.connect(self.on_startup_toggled)
        layout.addWidget(self._toggle_card("开机自启动", "登录系统后自动启动 Qt 图形界面", self.startup_toggle))

        save_system_button = QPushButton("保存系统配置")
        save_system_button.clicked.connect(self.save_and_apply)
        layout.addWidget(save_system_button, 0, Qt.AlignmentFlag.AlignRight)

        layout.addStretch(1)
        return content

    def _build_appearance_page(self) -> QWidget:
        content = self._scroll_page()
        layout = self._scroll_layout(content)

        card = self._card()
        grid = QGridLayout(card)
        grid.setContentsMargins(14, 10, 14, 10)
        grid.addWidget(self._label("主题配色", bold=True), 0, 0)
        grid.addWidget(self._hint("点击按钮切换整套界面颜色"), 0, 1)
        button_row = QHBoxLayout()
        for name in THEMES:
            button = QPushButton(self._theme_display_name(name))
            button.setCheckable(True)
            button.clicked.connect(lambda _checked=False, theme=name: self.set_theme(theme))
            self.theme_buttons[name] = button
            button_row.addWidget(button)
        button_row.addStretch(1)
        grid.addLayout(button_row, 1, 1)
        layout.addWidget(card)

        self.font_combo = NoWheelFontComboBox()
        self.font_combo.currentFontChanged.connect(self.on_font_changed)
        layout.addWidget(self._field_card("界面字体", "应用到窗口、菜单和下拉选项", self.font_combo))

        self.font_size_spin = NoWheelSpinBox()
        self.font_size_spin.setRange(10, 22)
        self.font_size_spin.setSuffix(" px")
        self.font_size_spin.valueChanged.connect(self.on_font_size_changed)
        layout.addWidget(self._field_card("字体大小", "应用到整个图形界面", self.font_size_spin))

        self.font_style_combo = NoWheelComboBox()
        self.font_style_combo.addItem("常规", 400)
        self.font_style_combo.addItem("中等", 500)
        self.font_style_combo.addItem("粗体", 700)
        self.font_style_combo.currentIndexChanged.connect(self.on_font_style_changed)
        layout.addWidget(self._combo_card("字体样式", "设置界面正文的字重", self.font_style_combo))
        layout.addStretch(1)
        return content

    def _build_logs_page(self) -> QWidget:
        page = QWidget()
        layout = QVBoxLayout(page)
        layout.setContentsMargins(0, 6, 0, 0)
        layout.setSpacing(8)

        header = QHBoxLayout()
        title = QLabel("请求日志")
        title.setObjectName("CardTitle")
        header.addWidget(title)
        header.addStretch(1)
        clear_button = QPushButton("清空")
        clear_button.clicked.connect(lambda: self.log_edit.setPlainText(""))
        header.addWidget(clear_button)
        layout.addLayout(header)

        self.command_label = QLabel("")
        self.command_label.setObjectName("PathLabel")
        self.command_label.setTextInteractionFlags(Qt.TextInteractionFlag.TextSelectableByMouse)
        layout.addWidget(self.command_label)

        self.log_edit = QPlainTextEdit()
        self.log_edit.setObjectName("LogView")
        self.log_edit.setReadOnly(True)
        self.log_edit.setLineWrapMode(QPlainTextEdit.LineWrapMode.NoWrap)
        self.log_edit.setSizePolicy(QSizePolicy.Policy.Expanding, QSizePolicy.Policy.Expanding)
        layout.addWidget(self.log_edit, 1)
        return page

    def _scroll_page(self) -> QWidget:
        scroll = QScrollArea()
        scroll.setWidgetResizable(True)
        scroll.setFrameShape(QFrame.Shape.NoFrame)
        content = QWidget()
        content.setObjectName("PageContent")
        layout = QVBoxLayout(content)
        layout.setContentsMargins(0, 6, 0, 0)
        layout.setSpacing(0)
        scroll.setWidget(content)
        return scroll

    def _scroll_layout(self, scroll: QWidget) -> QVBoxLayout:
        if isinstance(scroll, QScrollArea) and scroll.widget() is not None:
            layout = scroll.widget().layout()
            if isinstance(layout, QVBoxLayout):
                return layout
        raise RuntimeError("scroll page layout was not initialized")

    def _card(self) -> QFrame:
        card = QFrame()
        card.setObjectName("Card")
        card.setFrameShape(QFrame.Shape.NoFrame)
        card.setMinimumHeight(56)
        return card

    def _metric_card(self, title: str, value: QLabel) -> QFrame:
        card = self._card()
        grid = QGridLayout(card)
        grid.setContentsMargins(14, 10, 14, 10)
        grid.addWidget(self._label(title, bold=True), 0, 0)
        value.setObjectName("ValueText")
        grid.addWidget(value, 0, 1)
        grid.setColumnStretch(1, 1)
        return card

    def _field_card(self, title: str, hint: str, editor: QWidget, button: QWidget | None = None) -> QFrame:
        card = self._card()
        grid = QGridLayout(card)
        grid.setContentsMargins(14, 10, 14, 10)
        grid.setHorizontalSpacing(8)
        grid.addWidget(self._label(title, bold=True), 0, 0)
        grid.addWidget(self._hint(hint), 0, 1, 1, 2)
        editor.setSizePolicy(QSizePolicy.Policy.Expanding, QSizePolicy.Policy.Fixed)
        grid.addWidget(editor, 1, 1, 1, 1 if button is not None else 2)
        if button is not None:
            grid.addWidget(button, 1, 2)
        grid.setColumnMinimumWidth(0, 94)
        grid.setColumnStretch(1, 1)
        return card

    def _combo_card(self, title: str, hint: str, combo: QComboBox) -> QFrame:
        return self._field_card(title, hint, combo)

    def _toggle_card(self, title: str, hint: str, toggle: ToggleSwitch) -> QFrame:
        card = self._card()
        grid = QGridLayout(card)
        grid.setContentsMargins(14, 10, 14, 10)
        grid.addWidget(self._label(title, bold=True), 0, 0)
        grid.addWidget(self._hint(hint), 0, 1)
        toggle.setObjectName("Switch")
        toggle.setText("")
        grid.addWidget(toggle, 0, 2)
        grid.setColumnMinimumWidth(0, 94)
        grid.setColumnStretch(1, 1)
        return card

    def _label(self, text: str, bold: bool = False) -> QLabel:
        label = QLabel(text)
        label.setObjectName("CardTitle" if bold else "BodyText")
        return label

    def _hint(self, text: str) -> QLabel:
        label = QLabel(text)
        label.setObjectName("HintText")
        label.setWordWrap(True)
        label.setSizePolicy(QSizePolicy.Policy.Expanding, QSizePolicy.Policy.Preferred)
        return label

    def _theme_display_name(self, name: str) -> str:
        return {"Clash Dark": "深色", "Graphite": "石墨", "Cloud": "浅色"}.get(name, name)

    def show_page(self, page: str) -> None:
        titles = {
            "overview": "常规",
            "telegram": "Telegram",
            "system": "系统",
            "appearance": "外观",
            "logs": "请求日志",
        }
        index = PAGE_KEYS.index(page) if page in PAGE_KEYS else 0
        self.pages.setCurrentIndex(index)
        self.page_title.setText(titles.get(page, "常规"))
        for key, button in self.nav_buttons.items():
            button.setChecked(key == page)
        self.refresh_status()

    def browse_home(self) -> None:
        selected = QFileDialog.getExistingDirectory(self, "选择 PocketAgents home", self.home_edit.text())
        if selected:
            self.home_edit.setText(selected)
            self.reload_from_home()

    def reload_from_home(self) -> None:
        if self.service_process is not None:
            QMessageBox.warning(self, APP_NAME, "服务运行中，停止服务后再切换 home。")
            return
        self.store = ConfigStore(Path(self.home_edit.text()).expanduser())
        self.load_config()

    def load_config(self) -> None:
        self._loading_config = True
        try:
            self.config = self.store.load()
        except Exception as exc:
            QMessageBox.critical(self, APP_NAME, str(exc))
            self.config = default_config()

        self.theme_name = self.config.get("appearance", {}).get("theme") or "Clash Dark"
        if self.theme_name not in THEMES:
            self.theme_name = "Clash Dark"
        appearance = self.config.setdefault("appearance", {})
        self.font_family = str(appearance.get("fontFamily") or QApplication.font().family())
        try:
            self.font_size = max(10, min(22, int(appearance.get("fontSize", 13))))
        except (TypeError, ValueError):
            self.font_size = 13
        try:
            self.font_weight = int(appearance.get("fontWeight", 400))
        except (TypeError, ValueError):
            self.font_weight = 400
        if self.font_weight not in (400, 500, 700):
            self.font_weight = 400
        self.font_combo.blockSignals(True)
        self.font_combo.setCurrentFont(QFont(self.font_family))
        self.font_combo.blockSignals(False)
        self.font_size_spin.blockSignals(True)
        self.font_size_spin.setValue(self.font_size)
        self.font_size_spin.blockSignals(False)
        self.font_style_combo.blockSignals(True)
        self.font_style_combo.setCurrentIndex(max(0, self.font_style_combo.findData(self.font_weight)))
        self.font_style_combo.blockSignals(False)
        self.home_edit.setText(str(self.store.home))
        self.populate_profile_combo()
        self.load_proxy_to_ui()
        self.startup_toggle.setChecked(self.is_startup_enabled())
        self.command_label.setText(self.service_command())
        self.apply_theme()
        self.refresh_status()
        self._loading_config = False
        self.remember_config_mtime()

    def remember_config_mtime(self) -> None:
        try:
            self._config_mtime_ns = self.store.config_path.stat().st_mtime_ns
        except OSError:
            self._config_mtime_ns = 0

    def reload_external_config(self) -> None:
        if self._loading_config:
            return
        try:
            current_mtime = self.store.config_path.stat().st_mtime_ns
        except OSError:
            return
        if current_mtime == self._config_mtime_ns:
            return
        self.load_config()
        self.append_log("[ui] 已同步服务端更新的配置")

    def save_config(self, show_message: bool = True) -> bool:
        self.save_profile_from_ui()
        self.save_proxy_from_ui()
        appearance = self.config.setdefault("appearance", {})
        appearance["theme"] = self.theme_name
        appearance["fontFamily"] = self.font_family
        appearance["fontSize"] = self.font_size
        appearance["fontWeight"] = self.font_weight
        self.config.setdefault("files", {})["workspaceRoot"] = self.workspace_edit.text().strip() or str(REPO_ROOT)
        try:
            self.store.save(self.config)
        except Exception as exc:
            QMessageBox.critical(self, APP_NAME, f"保存配置失败：{exc}")
            return False
        self.remember_config_mtime()
        self.command_label.setText(self.service_command())
        if show_message:
            self.append_log(f"[ui] 配置已保存：{self.store.config_path}")
        self.refresh_status()
        return True

    def save_and_apply(self) -> None:
        was_running = self.service_process is not None
        if not self.save_config(show_message=True):
            return
        if was_running:
            self.restart_service()

    def populate_profile_combo(self) -> None:
        self.profile_combo.blockSignals(True)
        self.profile_combo.clear()
        profiles = self.config.setdefault("botProfiles", [])
        if not profiles:
            profiles.extend(default_config()["botProfiles"])
        for profile in profiles:
            self.profile_combo.addItem(profile_label(profile))
        self.current_profile_index = min(self.current_profile_index, max(0, len(profiles) - 1))
        self.profile_combo.setCurrentIndex(self.current_profile_index)
        self.profile_combo.blockSignals(False)
        self.delete_profile_button.setEnabled(len(profiles) > 1)
        self.load_profile_to_ui(self.current_profile_index)

    def current_profile(self) -> dict[str, Any] | None:
        profiles = self.config.setdefault("botProfiles", [])
        if 0 <= self.current_profile_index < len(profiles):
            return profiles[self.current_profile_index]
        return None

    def on_profile_changed(self, index: int) -> None:
        if index < 0:
            return
        self.save_profile_from_ui()
        self.current_profile_index = index
        self.load_profile_to_ui(index)
        self.refresh_status()

    def load_profile_to_ui(self, index: int) -> None:
        profiles = self.config.setdefault("botProfiles", [])
        if not (0 <= index < len(profiles)):
            return
        profile = profiles[index]
        self._loading_profile = True
        enabled = bool(profile.get("enabled", False))
        self.profile_enabled_check.setChecked(enabled)
        self.id_edit.setText(str(profile.get("id", "")))
        self.display_name_edit.setText(str(profile.get("displayName", "")))
        self.agent_combo.setCurrentText(str(profile.get("agent", "CodexCli")))
        self.token_edit.setText(str(profile.get("botToken", "")))
        self.allowed_user_edit.setText(str(profile.get("allowedUserId", "")))
        self.workspace_edit.setText(str(profile.get("workspace", str(REPO_ROOT))))
        default_cli = "claude" if profile.get("agent") == "ClaudeCli" else "codex"
        self.cli_path_edit.setText(str(profile.get("cliPath", default_cli)))
        self._loading_profile = False

    def save_profile_from_ui(self) -> None:
        if self._loading_profile:
            return
        profile = self.current_profile()
        if profile is None:
            return
        profile["enabled"] = self.profile_enabled_check.isChecked()
        profile["id"] = self.id_edit.text().strip()
        profile["displayName"] = self.display_name_edit.text().strip()
        profile["agent"] = self.agent_combo.currentText().strip() or "CodexCli"
        profile["botToken"] = self.token_edit.text().strip()
        profile["allowedUserId"] = self.allowed_user_edit.text().strip()
        profile["workspace"] = self.workspace_edit.text().strip()
        profile["cliPath"] = self.cli_path_edit.text().strip()
        self.refresh_profile_label()

    def refresh_profile_label(self) -> None:
        profile = self.current_profile()
        if profile is None:
            return
        self.profile_combo.blockSignals(True)
        self.profile_combo.setItemText(self.current_profile_index, profile_label(profile))
        self.profile_combo.blockSignals(False)

    def add_profile(self, agent: str) -> None:
        self.save_profile_from_ui()
        profiles = self.config.setdefault("botProfiles", [])
        new_profile = profile_template(agent)
        existing_ids = {str(item.get("id", "")) for item in profiles}
        base_id = new_profile["id"]
        suffix = 2
        while new_profile["id"] in existing_ids:
            new_profile["id"] = f"{base_id}-{suffix}"
            suffix += 1
        profiles.append(new_profile)
        self.current_profile_index = len(profiles) - 1
        self.populate_profile_combo()

    def delete_current_profile(self) -> None:
        profiles = self.config.setdefault("botProfiles", [])
        if len(profiles) <= 1 or not (0 <= self.current_profile_index < len(profiles)):
            return
        profile = profiles[self.current_profile_index]
        name = str(profile.get("displayName") or profile.get("id") or "当前 Profile")
        reply = QMessageBox.question(self, APP_NAME, f"确定删除 {name}？")
        if reply != QMessageBox.StandardButton.Yes:
            return
        profiles.pop(self.current_profile_index)
        self.current_profile_index = min(self.current_profile_index, len(profiles) - 1)
        self.populate_profile_combo()
        self.save_config(show_message=False)

    def on_agent_changed(self, agent: str) -> None:
        if self._loading_profile:
            return
        if not self.cli_path_edit.text().strip() or self.cli_path_edit.text().strip() in ("codex", "claude"):
            self.cli_path_edit.setText("claude" if agent == "ClaudeCli" else "codex")

    def on_run_toggled(self, enabled: bool) -> None:
        if self._loading_config:
            return
        if enabled:
            self.start_service()
        else:
            self.stop_service()

    def sync_enabled_from_profile_check(self, enabled: bool) -> None:
        if self._loading_profile:
            return
        self.save_profile_from_ui()
        self.refresh_status()

    def toggle_token_visibility(self, visible: bool) -> None:
        mode = QLineEdit.EchoMode.Normal if visible else QLineEdit.EchoMode.Password
        self.token_edit.setEchoMode(mode)

    def browse_workspace(self) -> None:
        current = self.workspace_edit.text().strip() or str(REPO_ROOT)
        selected = QFileDialog.getExistingDirectory(self, "选择 workspace", current)
        if selected:
            self.workspace_edit.setText(selected)

    def load_proxy_to_ui(self) -> None:
        self.proxy_edit.setText(first_proxy(self.config))

    def save_proxy_from_ui(self) -> None:
        proxy = self.proxy_edit.text().strip()
        proxy_config = self.config.setdefault("proxy", {})
        proxy_config["httpProxy"] = proxy
        proxy_config["httpsProxy"] = proxy

    def start_service(self) -> None:
        if self.service_process is not None:
            return
        if not self.save_config(show_message=False):
            return
        errors = config_errors(self.config)
        if errors:
            self.show_page("telegram")
            QMessageBox.warning(self, APP_NAME, "配置完成后才能运行：\n\n" + "\n".join(f"- {error}" for error in errors))
            self.set_running(False)
            return
        program, arguments = resolve_service_command(self.store.home)
        if arguments[:2] == ["run", "--project"] and not SERVICE_PROJECT.exists():
            QMessageBox.critical(self, APP_NAME, f"找不到 service 项目：{SERVICE_PROJECT}")
            return

        self.service_process = QProcess(self)
        self.service_process.setProgram(program)
        self.service_process.setArguments(arguments)
        self.service_process.setWorkingDirectory(str(REPO_ROOT))
        self.service_process.setProcessChannelMode(QProcess.ProcessChannelMode.MergedChannels)
        self.service_process.readyReadStandardOutput.connect(self.read_service_output)
        self.service_process.finished.connect(self.on_service_finished)
        self.service_process.errorOccurred.connect(self.on_service_error)
        self.service_process.start()
        if not self.service_process.waitForStarted(5000):
            QMessageBox.critical(self, APP_NAME, "服务启动失败。请确认 dotnet 在 PATH 中。")
            self.service_process = None
            self.set_running(False)
            return
        self.set_running(True)
        self.append_log("[ui] 服务启动中...")

    def stop_service(self) -> None:
        if self.service_process is None:
            return
        self.append_log("[ui] 正在停止服务...")
        self.service_process.terminate()
        if not self.service_process.waitForFinished(3000):
            self.service_process.kill()

    def restart_service(self) -> None:
        if self.service_process is None:
            return
        self.stop_service()
        QTimer.singleShot(250, self.start_service)

    def read_service_output(self) -> None:
        if self.service_process is None:
            return
        data = bytes(self.service_process.readAllStandardOutput()).decode(errors="replace")
        if data:
            self.append_log(data.rstrip())

    def on_service_finished(self, exit_code: int, _status: QProcess.ExitStatus) -> None:
        self.append_log(f"[ui] 服务已退出，exit code: {exit_code}")
        self.service_process = None
        self.set_running(False)

    def on_service_error(self, error: QProcess.ProcessError) -> None:
        self.append_log(f"[ui] 服务进程错误：{error.name}")

    def set_running(self, running: bool) -> None:
        self.enabled_toggle.blockSignals(True)
        self.enabled_toggle.setChecked(running)
        self.enabled_toggle.blockSignals(False)
        self.refresh_status()

    def refresh_status(self) -> None:
        running = self.service_process is not None
        ready = not config_errors(self.config)
        self.enabled_toggle.blockSignals(True)
        self.enabled_toggle.setChecked(running)
        self.enabled_toggle.setEnabled(True)
        self.enabled_toggle.blockSignals(False)
        run_status = "正在运行" if running else "未在运行"
        if not running and not ready:
            run_status = "等待配置"
        self.status_label.setText(run_status)
        self.runtime_label.setText(run_status)
        profile = self.current_profile() or {}
        provider = profile.get("displayName") or profile.get("id") or profile.get("agent") or "未选择"
        cli = str(profile.get("cliPath", ""))
        if profile.get("agent") == "CodexDesktop":
            cli_state = "app-server"
        else:
            cli_state = "可用" if cli and (Path(cli).exists() if Path(cli).is_absolute() else shutil.which(cli)) else "未检测"
        self.provider_label.setText(f"{provider} / {cli_state}")
        proxy = first_proxy(self.config)
        self.proxy_label.setText(proxy if proxy else "未设置")
        self.command_label.setText(self.service_command())
        self.update_tray_state(running, run_status)

    def update_tray_state(self, running: bool, run_status: str) -> None:
        if self.tray_icon is not None:
            self.tray_icon.setToolTip(f"PocketAgents - {run_status}")
        if self.tray_status_action is not None:
            self.tray_status_action.setText(run_status)
    def service_command(self) -> str:
        program, arguments = resolve_service_command(self.store.home)
        return format_command(program, arguments)

    def append_log(self, text: str) -> None:
        if not text:
            return
        current = self.log_edit.toPlainText().splitlines()
        current.extend(text.splitlines())
        if len(current) > LOG_LIMIT_LINES:
            current = current[-LOG_LIMIT_LINES:]
        self.log_edit.setPlainText("\n".join(current))
        self.log_edit.verticalScrollBar().setValue(self.log_edit.verticalScrollBar().maximum())

    def service_log_text(self) -> str:
        return self.log_edit.toPlainText()

    def set_theme(self, theme_name: str) -> None:
        self.theme_name = theme_name if theme_name in THEMES else "Clash Dark"
        self.config.setdefault("appearance", {})["theme"] = self.theme_name
        self.apply_theme()
        self.save_config(show_message=False)

    def on_font_changed(self, font: QFont) -> None:
        if self._loading_config:
            return
        self.font_family = font.family()
        self.apply_theme()
        self.save_config(show_message=False)

    def on_font_size_changed(self, size: int) -> None:
        if self._loading_config:
            return
        self.font_size = size
        self.apply_theme()
        self.save_config(show_message=False)

    def on_font_style_changed(self, index: int) -> None:
        if self._loading_config or index < 0:
            return
        self.font_weight = int(self.font_style_combo.itemData(index) or 400)
        self.apply_theme()
        self.save_config(show_message=False)

    def apply_theme(self) -> None:
        theme = THEMES[self.theme_name]
        font_family = self.font_family.replace('"', "")
        app_font = QFont(font_family)
        app_font.setPixelSize(self.font_size)
        app_font.setWeight(QFont.Weight(self.font_weight))
        QApplication.instance().setFont(app_font)
        for name, button in self.theme_buttons.items():
            button.setChecked(name == self.theme_name)
        self.setStyleSheet(
            f"""
            QMainWindow, QWidget#Main, QWidget#PageContent {{
                background: {theme["background"]};
                color: {theme["text"]};
                font-family: "{font_family}";
                font-size: {self.font_size}px;
                font-weight: {self.font_weight};
            }}
            QWidget#Sidebar {{
                background: {theme["sidebar"]};
                color: {theme["sidebar_text"]};
            }}
            QPushButton#NavButton {{
                background: transparent;
                color: {theme["sidebar_text"]};
                border: 0;
                font-weight: 700;
                text-align: center;
            }}
            QPushButton#NavButton:hover {{
                background: {theme["nav_hover"]};
            }}
            QPushButton#NavButton:checked {{
                background: {theme["nav_active"]};
            }}
            QLabel#PageTitle {{
                font-size: 17px;
                font-weight: 700;
                color: {theme["text"]};
            }}
            QFrame#Card {{
                background: {theme["surface"]};
                border: 1px solid {theme["border"]};
                border-radius: 7px;
                margin-bottom: 8px;
            }}
            QLabel#CardTitle, QLabel#CardTitleLarge {{
                color: {theme["text"]};
                font-weight: 700;
            }}
            QLabel#CardTitleLarge {{
                font-size: 18px;
            }}
            QLabel#HintText, QLabel#PathLabel {{
                color: {theme["muted"]};
            }}
            QLabel#ValueText {{
                color: {theme["text"]};
            }}
            QLineEdit, QComboBox, QSpinBox, QPlainTextEdit {{
                background: {theme["input"]};
                color: {theme["text"]};
                border: 1px solid {theme["border"]};
                border-radius: 4px;
                padding: 5px;
                selection-background-color: {theme["accent"]};
            }}
            QComboBox QAbstractItemView {{
                background: {theme["input"]};
                color: {theme["text"]};
                border: 1px solid {theme["border"]};
                selection-background-color: {theme["accent"]};
                selection-color: {theme["button_text"]};
                outline: 0;
                font-family: "{font_family}";
                font-size: {self.font_size}px;
            }}
            QPushButton, QToolButton {{
                background: {theme["button"]};
                color: {theme["button_text"]};
                border: 1px solid {theme["border"]};
                border-radius: 5px;
                padding: 6px 10px;
                font-weight: 600;
            }}
            QPushButton:hover, QToolButton:hover {{
                border-color: {theme["accent"]};
            }}
            QPushButton:disabled, QToolButton:disabled {{
                background: {theme["toggle_off"]};
                color: {theme["muted"]};
                border-color: {theme["border"]};
            }}
            QPushButton:checked {{
                background: {theme["accent"]};
            }}
            QPushButton#DeleteButton {{
                background: {theme["danger"]};
                color: #ffffff;
                border-color: {theme["danger"]};
            }}
            QPushButton#DeleteButton:disabled {{
                background: {theme["toggle_off"]};
                color: {theme["muted"]};
                border-color: {theme["border"]};
            }}
            QScrollArea {{
                border: 0;
                background: {theme["background"]};
            }}
            """
        )

    def on_startup_toggled(self, enabled: bool) -> None:
        if self._loading_config:
            return
        try:
            self.set_startup_enabled(enabled)
        except Exception as exc:
            QMessageBox.warning(self, APP_NAME, f"设置开机自启动失败：{exc}")
            self.startup_toggle.blockSignals(True)
            self.startup_toggle.setChecked(self.is_startup_enabled())
            self.startup_toggle.blockSignals(False)

    def startup_command(self) -> str:
        return format_command(self.startup_arguments()[0], self.startup_arguments()[1:])

    def startup_arguments(self) -> list[str]:
        if getattr(sys, "frozen", False):
            return [str(Path(sys.executable).resolve())]
        return [str(Path(sys.executable).resolve()), str(Path(__file__).resolve())]

    @staticmethod
    def mac_launch_agent_path() -> Path:
        return Path.home() / "Library" / "LaunchAgents" / "com.pocketagents.qt.plist"

    def is_startup_enabled(self) -> bool:
        if current_platform() == "Windows":
            try:
                import winreg

                with winreg.OpenKey(winreg.HKEY_CURRENT_USER, r"Software\Microsoft\Windows\CurrentVersion\Run") as key:
                    value, _ = winreg.QueryValueEx(key, "PocketAgents")
                return "QtDesktop" in value or str(Path(__file__).resolve()) in value
            except Exception:
                return False
        if current_platform() == "Darwin":
            return self.mac_launch_agent_path().exists()
        autostart = Path.home() / ".config" / "autostart" / "pocketagents-qt.desktop"
        return autostart.exists()

    def set_startup_enabled(self, enabled: bool) -> None:
        if current_platform() == "Windows":
            import winreg

            with winreg.OpenKey(
                winreg.HKEY_CURRENT_USER,
                r"Software\Microsoft\Windows\CurrentVersion\Run",
                0,
                winreg.KEY_SET_VALUE,
            ) as key:
                if enabled:
                    winreg.SetValueEx(key, "PocketAgents", 0, winreg.REG_SZ, self.startup_command())
                else:
                    try:
                        winreg.DeleteValue(key, "PocketAgents")
                    except FileNotFoundError:
                        pass
            return

        if current_platform() == "Darwin":
            launch_agent = self.mac_launch_agent_path()
            if enabled:
                import plistlib

                payload = {
                    "Label": "com.pocketagents.qt",
                    "ProgramArguments": self.startup_arguments(),
                    "RunAtLoad": True,
                    "KeepAlive": False,
                    "ProcessType": "Interactive",
                }
                write_atomic_text(
                    launch_agent,
                    plistlib.dumps(payload, fmt=plistlib.FMT_XML, sort_keys=True).decode("utf-8"),
                )
            else:
                launch_agent.unlink(missing_ok=True)
            return

        autostart = Path.home() / ".config" / "autostart" / "pocketagents-qt.desktop"
        if enabled:
            autostart.parent.mkdir(parents=True, exist_ok=True)
            autostart.write_text(
                "\n".join(
                    [
                        "[Desktop Entry]",
                        "Type=Application",
                        "Name=PocketAgents",
                        f"Exec={self.startup_command()}",
                        "Terminal=false",
                        "X-GNOME-Autostart-enabled=true",
                        "",
                    ]
                ),
                encoding="utf-8",
            )
        elif autostart.exists():
            autostart.unlink()

    def closeEvent(self, event: QCloseEvent) -> None:
        if self.service_process is not None:
            reply = QMessageBox.question(
                self,
                APP_NAME,
                "服务仍在运行。关闭窗口会停止服务，是否继续？",
            )
            if reply != QMessageBox.StandardButton.Yes:
                event.ignore()
                return
            self.stop_service()
        self.save_config(show_message=False)
        event.accept()


def main() -> int:
    if "--tmux-cli" in sys.argv:
        return run_tmux_cli()

    if "--handoff-request" in sys.argv:
        return run_handoff_request()

    tmux = tmux_runtime_path()
    if tmux is not None:
        os.environ.setdefault("POCKETAGENTS_TMUX_PATH", str(tmux))
        bundled_lib = tmux.parent.parent / "lib"
        if bundled_lib.is_dir():
            current_lib = os.environ.get("LD_LIBRARY_PATH", "")
            os.environ["LD_LIBRARY_PATH"] = f"{bundled_lib}{os.pathsep}{current_lib}" if current_lib else str(bundled_lib)

    if "--self-test" in sys.argv:
        return run_self_test()

    if "--print-service-command" in sys.argv:
        try:
            home = Path(sys.argv[sys.argv.index("--print-service-command") + 1]).expanduser()
        except (ValueError, IndexError):
            home = default_home()
        program, arguments = resolve_service_command(home)
        print(format_command(program, arguments))
        return 0

    screenshot_target: Path | None = None
    screenshot_all_dir: Path | None = None
    smoke_test = "--smoke-test" in sys.argv
    service_smoke_home: Path | None = None
    if "--screenshot" in sys.argv:
        try:
            screenshot_target = Path(sys.argv[sys.argv.index("--screenshot") + 1]).expanduser()
        except (ValueError, IndexError):
            screenshot_target = Path("/tmp/pocketagents-qt.png")
    if "--screenshot-all" in sys.argv:
        try:
            screenshot_all_dir = Path(sys.argv[sys.argv.index("--screenshot-all") + 1]).expanduser()
        except (ValueError, IndexError):
            screenshot_all_dir = Path("/tmp/pocketagents-qt-pages")
    if "--service-smoke" in sys.argv:
        try:
            service_smoke_home = Path(sys.argv[sys.argv.index("--service-smoke") + 1]).expanduser()
        except (ValueError, IndexError):
            service_smoke_home = Path("/tmp/pocketagents-qt-service-smoke")

    app = QApplication(sys.argv)
    app.setApplicationName(APP_NAME)
    window = MainWindow()
    window.show()
    if screenshot_target is not None:
        def capture() -> None:
            screenshot_target.parent.mkdir(parents=True, exist_ok=True)
            window.grab().save(str(screenshot_target))
            app.quit()

        QTimer.singleShot(500, capture)
        return app.exec()

    if screenshot_all_dir is not None:
        def capture_all() -> None:
            screenshot_all_dir.mkdir(parents=True, exist_ok=True)
            for page in PAGE_KEYS:
                window.show_page(page)
                app.processEvents()
                window.grab().save(str(screenshot_all_dir / f"{page}.png"))
            app.quit()

        QTimer.singleShot(500, capture_all)
        return app.exec()

    if service_smoke_home is not None:
        window.store = ConfigStore(service_smoke_home)
        window.home_edit.setText(str(service_smoke_home))
        window.load_config()
        smoke_profile = window.config["botProfiles"][0]
        smoke_profile.update({
            "enabled": True,
            "botToken": "smoke-token",
            "allowedUserId": "42",
            "workspace": str(service_smoke_home),
            "cliPath": sys.executable,
        })
        window.store.save(window.config)
        window.load_config()

        def check_service() -> None:
            text = window.service_log_text()
            if "No enabled bot profiles" in text or "PocketAgents service starting" in text:
                window.service_smoke_ok = True
                window.stop_service()
                app.quit()

        def fail_service() -> None:
            window.stop_service()
            app.quit()

        window.start_service()
        timer = QTimer(window)
        timer.timeout.connect(check_service)
        timer.start(100)
        QTimer.singleShot(10000, fail_service)
        app.exec()
        print(window.service_log_text())
        return 0 if window.service_smoke_ok else 2

    if smoke_test:
        QTimer.singleShot(50, window.show_from_tray)
        QTimer.singleShot(250, app.quit)
    return app.exec()


if __name__ == "__main__":
    raise SystemExit(main())
