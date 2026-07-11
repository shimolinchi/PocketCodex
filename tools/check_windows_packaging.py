#!/usr/bin/env python3
from __future__ import annotations

import sys
from pathlib import Path


ROOT = Path(__file__).resolve().parents[1]


def read(relative: str) -> str:
    return (ROOT / relative).read_text(encoding="utf-8")


def require(text: str, needle: str, label: str) -> None:
    if needle not in text:
        raise AssertionError(f"{label} is missing expected text: {needle}")


def reject(text: str, needle: str, label: str) -> None:
    if needle in text:
        raise AssertionError(f"{label} contains forbidden text: {needle}")


def main() -> int:
    build = read("build.ps1")
    install = read("install.ps1")
    qt_run_cmd = read("apps/QtDesktop/run.cmd")
    qt_app = read("apps/QtDesktop/app.py")

    require(build, '[string]$Runtime = "win-x64"', "build.ps1")
    require(build, "--self-contained false", "build.ps1")
    require(build, "-r $Runtime", "build.ps1")
    require(build, "-o $distServiceDir", "build.ps1")
    require(build, 'legacy\\WindowsForms\\Assets\\logo.png', "build.ps1")
    require(build, '$distQtAssetsDir = Join-Path $distQtDir "assets"', "build.ps1")
    require(build, 'Copy-Item -LiteralPath $appIcon', "build.ps1")

    require(build, "service\\PocketAgents.Service.exe", "build.ps1")
    require(build, "service\\PocketAgents.Service.dll", "build.ps1")
    require(build, '$PSScriptRoot "QtDesktop\\run.ps1"', "build.ps1")
    require(build, 'POCKETAGENTS_SERVICE_PATH', "build.ps1")

    require(build, '%~dp0QtDesktop.ps1', "build.ps1")
    reject(build, '-File "$distPs1" %*', "build.ps1")

    require(build, 'Copy-Item -Path (Join-Path $distDir "*")', "build.ps1")
    require(build, "--print-service-command", "build.ps1")
    require(build, "--service-smoke", "build.ps1")
    require(build, "service-smoke-home", "build.ps1")
    require(build, "--screenshot-all", "build.ps1")
    require(build, 'Get-ChildItem -LiteralPath $pageSmokeDir -Filter "*.png" -File', "build.ps1")
    require(build, "$pageCount -ne 5", "build.ps1")

    require(qt_run_cmd, '%~dp0run.ps1', "apps/QtDesktop/run.cmd")
    require(qt_app, 'POCKETAGENTS_PLATFORM_OVERRIDE="Windows"', "apps/QtDesktop/app.py")
    require(qt_app, "Windows resolver should prefer exe", "apps/QtDesktop/app.py")
    require(qt_app, "Windows command formatting should quote paths with spaces", "apps/QtDesktop/app.py")

    reject(install, "Get-DotNet", "install.ps1")
    require(install, 'dist\\QtDesktop\\assets\\logo.png', "install.ps1")
    require(install, 'legacy\\WindowsForms\\Assets\\logo.png', "install.ps1")
    require(install, "$shortcut.IconLocation = $iconPath", "install.ps1")

    print("Windows packaging static checks passed.")
    return 0


if __name__ == "__main__":
    try:
        raise SystemExit(main())
    except AssertionError as ex:
        print(f"Windows packaging static checks failed: {ex}", file=sys.stderr)
        raise SystemExit(2)
