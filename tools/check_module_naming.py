#!/usr/bin/env python3
from __future__ import annotations

import sys
from pathlib import Path


ROOT = Path(__file__).resolve().parents[1]
ACTIVE_ROOTS = ["src", "apps", "tests", "build.sh", "build.ps1", "install.sh", "install.ps1", "README.md", "PocketAgents.slnx"]
FORBIDDEN_ACTIVE_TEXT = ["PocketCodex", "PocketCodex.App", "PocketAgents.App"]
EXPECTED_SOLUTION_PROJECTS = {
    'Path="src/Core/Core.csproj"',
    'Path="src/Service/Service.csproj"',
    'Path="tests/Core.Tests/Core.Tests.csproj"',
}


def read_text(path: Path) -> str:
    return path.read_text(encoding="utf-8", errors="replace")


def iter_active_files() -> list[Path]:
    files: list[Path] = []
    for root_name in ACTIVE_ROOTS:
        root = ROOT / root_name
        if root.is_file():
            files.append(root)
            continue
        if not root.exists():
            continue
        for path in root.rglob("*"):
            if path.is_file() and not any(part in {"bin", "obj", "__pycache__", "dist"} for part in path.parts):
                files.append(path)
    return files


def main() -> int:
    solution = read_text(ROOT / "PocketAgents.slnx")
    for project in EXPECTED_SOLUTION_PROJECTS:
        if project not in solution:
            raise AssertionError(f"solution is missing expected project {project}")
    if "legacy/WindowsForms" in solution or "WindowsForms.csproj" in solution:
        raise AssertionError("legacy WindowsForms project must not be part of the active solution")

    for path in iter_active_files():
        relative = path.relative_to(ROOT).as_posix()
        text = read_text(path)
        for forbidden in FORBIDDEN_ACTIVE_TEXT:
            if forbidden in text:
                raise AssertionError(f"active file {relative} contains old module name {forbidden}")
        if "PocketAgents.slnx" in relative and "PocketAgents.App" in text:
            raise AssertionError("solution should not reference old app namespace")

    service_project = read_text(ROOT / "src" / "Service" / "Service.csproj")
    if "<AssemblyName>PocketAgents.Service</AssemblyName>" not in service_project:
        raise AssertionError("service assembly should be explicitly named PocketAgents.Service")
    if "PocketAgents.App" in service_project:
        raise AssertionError("service project should not use old app namespace")

    print("Module naming static checks passed.")
    return 0


if __name__ == "__main__":
    try:
        raise SystemExit(main())
    except AssertionError as ex:
        print(f"Module naming static checks failed: {ex}", file=sys.stderr)
        raise SystemExit(2)
