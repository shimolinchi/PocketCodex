#!/usr/bin/env python3
from __future__ import annotations

import re
import sys
from pathlib import Path


ROOT = Path(__file__).resolve().parents[1]


def read(relative: str) -> str:
    return (ROOT / relative).read_text(encoding="utf-8")


def require(text: str, needle: str, label: str) -> None:
    if needle not in text:
        raise AssertionError(f"{label} is missing expected text: {needle}")


def require_regex(text: str, pattern: str, label: str) -> None:
    if not re.search(pattern, text, flags=re.MULTILINE | re.DOTALL):
        raise AssertionError(f"{label} does not match expected pattern: {pattern}")


def forbid(text: str, needle: str, label: str) -> None:
    if needle in text:
        raise AssertionError(f"{label} contains removed text: {needle}")


def main() -> int:
    qt = read("apps/QtDesktop/app.py")
    legacy = read("legacy/WindowsForms/MainForm.cs")

    shared_labels = [
        "PocketAgents",
        "常规",
        "Telegram",
        "系统",
        "外观",
        "日志",
        "请求日志",
        "Bot Token",
        "用户 ID",
        "开关状态",
        "网络代理",
        "工作目录",
        "开机自启动",
        "主题配色",
        "深色",
        "石墨",
        "浅色",
        "清空",
        "运行状态",
        "当前代理",
        "未在运行",
        "正在运行",
        "显示窗口",
        "退出",
    ]
    for label in shared_labels:
        require(legacy, label, "legacy MainForm")
        require(qt, label, "Qt app")

    qt_only_cli_labels = [
        "添加 Codex",
        "添加 Claude",
        "删除",
        "Profile ID",
        "显示名称",
        "Agent",
        "CLI 路径",
        "Claude Code",
        "Codex CLI",
        "界面字体",
        "字体大小",
        "字体样式",
        "保存 Telegram 配置",
        "保存系统配置",
    ]
    for label in qt_only_cli_labels:
        require(qt, label, "Qt app")

    for page_key in ("overview", "telegram", "system", "appearance", "logs"):
        require(qt, f'"{page_key}"', "Qt page keys")

    require_regex(qt, r"QSystemTrayIcon.*?显示窗口.*?退出", "Qt tray behavior")
    require_regex(qt, r"PAGE_KEYS\s*=\s*\[\s*\"overview\",\s*\"telegram\",\s*\"system\",\s*\"appearance\",\s*\"logs\"\s*\]", "Qt page order")
    require_regex(qt, r"self\.profile_combo\s*=\s*(?:NoWheel)?ComboBox\(\).*?添加 Codex.*?添加 Claude.*?delete_current_profile", "Qt profile selector")
    require_regex(qt, r"self\.enabled_toggle\s*=\s*ToggleSwitch\(\).*?self\.enabled_toggle\.toggled\.connect\(self\.on_run_toggled\)", "Qt service control")
    forbid(qt, 'QPushButton("保存并应用")', "Qt app")
    forbid(qt, 'QPushButton("启动服务")', "Qt app")
    forbid(qt, 'QPushButton("停止服务")', "Qt app")

    print("Qt legacy parity static checks passed.")
    return 0


if __name__ == "__main__":
    try:
        raise SystemExit(main())
    except AssertionError as ex:
        print(f"Qt legacy parity static checks failed: {ex}", file=sys.stderr)
        raise SystemExit(2)
