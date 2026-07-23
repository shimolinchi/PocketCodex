#!/usr/bin/env bash
set -euo pipefail

CONFIGURATION="${1:-Release}"
ROOT="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd)"
cd "$ROOT"

SERVICE_PROJECT="$ROOT/src/Service/Service.csproj"
TESTS_PROJECT="$ROOT/tests/Core.Tests/Core.Tests.csproj"
SOLUTION_FILE="$ROOT/PocketAgents.slnx"
QT_APP="$ROOT/apps/QtDesktop/app.py"
APP_ICON="$ROOT/legacy/WindowsForms/Assets/logo.png"
DIST_DIR="$ROOT/dist"
DIST_SERVICE_DIR="$DIST_DIR/service"
DIST_QT_DIR="$DIST_DIR/QtDesktop"

command -v dotnet >/dev/null 2>&1 || {
  echo "dotnet SDK 8+ is required to build PocketAgents." >&2
  exit 127
}

command -v python3 >/dev/null 2>&1 || {
  echo "Python 3 is required to build/check the Qt frontend." >&2
  exit 127
}

require_text() {
  local file="$1"
  local text="$2"
  if ! grep -Fq -- "$text" "$file"; then
    echo "Expected to find text in $file:" >&2
    echo "  $text" >&2
    exit 1
  fi
}

reject_text() {
  local file="$1"
  local text="$2"
  if grep -Fq -- "$text" "$file"; then
    echo "Unexpected text found in $file:" >&2
    echo "  $text" >&2
    exit 1
  fi
}

verify_systemd_unit() {
  if ! command -v systemd-analyze >/dev/null 2>&1; then
    return
  fi

  local root
  root="$(mktemp -d "${TMPDIR:-/tmp}/pocketagents-systemd.XXXXXX")"
  mkdir -p "$root/etc/systemd/system" "$root/opt/pocketagents"
  cp "$ROOT/src/Service/systemd/pocketagents.service" "$root/etc/systemd/system/pocketagents.service"
  touch "$root/opt/pocketagents/PocketAgents.Service"
  chmod +x "$root/opt/pocketagents/PocketAgents.Service"
  for unit in sysinit.target basic.target multi-user.target network-online.target; do
    printf '[Unit]\nDescription=%s\n' "$unit" > "$root/etc/systemd/system/$unit"
  done

  if ! systemd-analyze verify --root="$root" /etc/systemd/system/pocketagents.service; then
    rm -rf "$root"
    exit 1
  fi
  rm -rf "$root"
}

verify_service_cli() {
  local help
  help="$(dotnet run --project "$SERVICE_PROJECT" -- --help)"
  if [[ "$help" != *"src/Service/Service.csproj"* || "$help" != *"--init-config"* || "$help" != *"botProfiles"* ]]; then
    echo "Service --help output did not include expected usage guidance." >&2
    echo "$help" >&2
    exit 1
  fi

  local home
  home="$(mktemp -d "${TMPDIR:-/tmp}/pocketagents-service-cli.XXXXXX")"
  dotnet run --project "$SERVICE_PROJECT" -- --init-config --home "$home" >/dev/null
  require_text "$home/data/config.json" '"id": "codex"'
  require_text "$home/data/config.json" '"agent": "CodexCli"'
  require_text "$home/data/config.json" '"id": "claude"'
  require_text "$home/data/config.json" '"agent": "ClaudeCli"'
  reject_text "$home/data/config.json" '"effectiveId"'
  reject_text "$home/data/config.json" '"effectiveName"'
  reject_text "$home/data/config.json" '"effectiveWorkspace"'
  reject_text "$home/data/config.json" '"effectiveCliPath"'
  rm -rf "$home"
}

dotnet build "$SOLUTION_FILE" -c "$CONFIGURATION"
dotnet run --project "$TESTS_PROJECT"
verify_service_cli
python3 -m py_compile "$QT_APP"
python3 "$QT_APP" --self-test
python3 "$ROOT/tools/check_module_naming.py"
python3 "$ROOT/tools/check_qt_legacy_parity.py"
python3 "$ROOT/tools/check_windows_packaging.py"
verify_systemd_unit
require_text "$ROOT/build.ps1" "QtDesktop\\run.ps1"
require_text "$ROOT/build.ps1" "service\\PocketAgents.Service.exe"
require_text "$ROOT/build.ps1" "%~dp0QtDesktop.ps1"
require_text "$ROOT/build.ps1" '$Runtime = "win-x64"'
require_text "$ROOT/build.ps1" "--self-contained false"
require_text "$ROOT/build.ps1" "--service-smoke"
require_text "$ROOT/build.ps1" 'Copy-Item -LiteralPath $qtSourceDir'
reject_text "$ROOT/install.ps1" "Get-DotNet"
QT_QPA_PLATFORM="${QT_QPA_PLATFORM:-offscreen}" "$ROOT/apps/QtDesktop/run.sh" --smoke-test
SOURCE_SCREENSHOT_DIR="$(mktemp -d "${TMPDIR:-/tmp}/pocketagents-qt-pages.XXXXXX")"
QT_QPA_PLATFORM="${QT_QPA_PLATFORM:-offscreen}" "$ROOT/apps/QtDesktop/run.sh" --screenshot-all "$SOURCE_SCREENSHOT_DIR"
if [[ "$(find "$SOURCE_SCREENSHOT_DIR" -maxdepth 1 -name '*.png' | wc -l)" -ne 5 ]]; then
  echo "Qt all-page screenshot smoke did not create all expected screenshots." >&2
  exit 1
fi
rm -rf "$SOURCE_SCREENSHOT_DIR"

if [[ "$(uname -s)" == "Darwin" ]]; then
  command -v pyinstaller >/dev/null 2>&1 || {
    echo "PyInstaller is required for the portable macOS package." >&2
    echo "Install it with: python3 -m pip install pyinstaller" >&2
    exit 127
  }

  case "$(uname -m)" in
    arm64)
      RUNTIME="osx-arm64"
      ;;
    x86_64)
      RUNTIME="osx-x64"
      ;;
    *)
      echo "Unsupported macOS architecture: $(uname -m)" >&2
      exit 2
      ;;
  esac

  PACKAGE_NAME="PocketAgents-$RUNTIME"
  PACKAGE_DIR="$DIST_DIR/$PACKAGE_NAME"
  PACKAGE_SERVICE_DIR="$PACKAGE_DIR/service"
  PACKAGE_GUI_DIR="$PACKAGE_DIR/gui"
  PYINSTALLER_ROOT="$(mktemp -d "${TMPDIR:-/tmp}/pocketagents-pyinstaller.XXXXXX")"
  trap 'rm -rf "$PYINSTALLER_ROOT"' EXIT

  rm -rf "$PACKAGE_DIR" "$DIST_SERVICE_DIR" "$DIST_QT_DIR"
  mkdir -p "$PACKAGE_SERVICE_DIR" "$PACKAGE_GUI_DIR" "$PACKAGE_DIR/assets"

  dotnet publish "$SERVICE_PROJECT" \
    -c "$CONFIGURATION" \
    -r "$RUNTIME" \
    --self-contained true \
    -p:PublishSingleFile=true \
    -p:DebugType=None \
    -o "$PACKAGE_SERVICE_DIR"

  pyinstaller \
    --noconfirm \
    --clean \
    --onedir \
    --name PocketAgents.GUI \
    --distpath "$PYINSTALLER_ROOT/dist" \
    --workpath "$PYINSTALLER_ROOT/work" \
    --specpath "$PYINSTALLER_ROOT/spec" \
    --add-data "$APP_ICON:assets" \
    "$QT_APP"
  cp -R "$PYINSTALLER_ROOT/dist/PocketAgents.GUI"/. "$PACKAGE_GUI_DIR/"
  cp "$APP_ICON" "$PACKAGE_DIR/assets/logo.png"
  cp "$ROOT/README.md" "$PACKAGE_DIR/README.md"

  tee "$PACKAGE_DIR/PocketAgents" >/dev/null <<'SH'
#!/usr/bin/env bash
set -euo pipefail

SCRIPT_DIR="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd)"
export PYINSTALLER_RESET_ENVIRONMENT=1
unset _PYI_APPLICATION_HOME_DIR _PYI_ARCHIVE_FILE _PYI_PARENT_PROCESS_LEVEL _PYI_SPLASH_IPC _MEIPASS2 LD_LIBRARY_PATH LD_LIBRARY_PATH_ORIG || true
export POCKETAGENTS_SERVICE_PATH="$SCRIPT_DIR/service/PocketAgents.Service"
export POCKETAGENTS_LAUNCHER_PATH="$SCRIPT_DIR/PocketAgents"
export PATH="/opt/homebrew/bin:/usr/local/bin:$PATH"
if [[ "${1-}" == "--tmux-cli" && "${2-}" == "CodexCli" && "${3-}" == "--" ]]; then
  exec "$SCRIPT_DIR/gui/PocketAgents.GUI" "$1" "$2" "$3" --no-alt-screen "${@:4}"
fi
exec "$SCRIPT_DIR/gui/PocketAgents.GUI" "$@"
SH
  chmod +x "$PACKAGE_DIR/PocketAgents" "$PACKAGE_SERVICE_DIR/PocketAgents.Service" "$PACKAGE_GUI_DIR/PocketAgents.GUI"

  rm -f "$DIST_DIR/QtDesktop.sh"
  ln -s "$PACKAGE_NAME/PocketAgents" "$DIST_DIR/QtDesktop.sh"
  tar -C "$DIST_DIR" -czf "$DIST_DIR/$PACKAGE_NAME.tar.gz" "$PACKAGE_NAME"

  PACKAGE_SMOKE_DIR="$(mktemp -d "${TMPDIR:-/tmp}/pocketagents-dist-smoke.XXXXXX")"
  cp -R "$PACKAGE_DIR" "$PACKAGE_SMOKE_DIR/"
  COPIED_PACKAGE="$PACKAGE_SMOKE_DIR/$PACKAGE_NAME"
  PACKAGE_COMMAND="$("$COPIED_PACKAGE/PocketAgents" --print-service-command "$PACKAGE_SMOKE_DIR/home")"
  EXPECTED_SERVICE="$COPIED_PACKAGE/service/PocketAgents.Service"
  if [[ "$PACKAGE_COMMAND" != "$EXPECTED_SERVICE --home $PACKAGE_SMOKE_DIR/home" ]]; then
    echo "Portable macOS launcher resolved an unexpected service command:" >&2
    echo "  $PACKAGE_COMMAND" >&2
    exit 1
  fi
  QT_QPA_PLATFORM=offscreen "$COPIED_PACKAGE/PocketAgents" --self-test >/dev/null
  QT_QPA_PLATFORM=offscreen "$COPIED_PACKAGE/PocketAgents" --service-smoke "$PACKAGE_SMOKE_DIR/service-smoke-home" >/dev/null
  QT_QPA_PLATFORM=offscreen "$COPIED_PACKAGE/PocketAgents" --screenshot-all "$PACKAGE_SMOKE_DIR/pages" >/dev/null
  if [[ "$(find "$PACKAGE_SMOKE_DIR/pages" -maxdepth 1 -name '*.png' | wc -l)" -ne 5 ]]; then
    echo "Portable macOS package did not render all expected Qt pages." >&2
    exit 1
  fi
  rm -rf "$PACKAGE_SMOKE_DIR"

  cat <<EOF

Build checks passed.
Portable macOS directory:
  ./dist/$PACKAGE_NAME
One-command GUI launcher:
  ./dist/$PACKAGE_NAME/PocketAgents
Portable archive:
  ./dist/$PACKAGE_NAME.tar.gz
Install tmux with Homebrew for CLI terminal handoff: brew install tmux
Codex Desktop uses the bundled Codex app-server when available; Codex CLI and Claude Code CLI remain host prerequisites for CLI profiles.
EOF
  exit 0
fi


command -v pyinstaller >/dev/null 2>&1 || {
  echo "PyInstaller is required for the portable Ubuntu package." >&2
  echo "Install it with: python3 -m pip install pyinstaller" >&2
  exit 127
}

RUNTIME="linux-x64"
PACKAGE_NAME="PocketAgents-$RUNTIME"
PACKAGE_DIR="$DIST_DIR/$PACKAGE_NAME"
PACKAGE_SERVICE_DIR="$PACKAGE_DIR/service"
PACKAGE_GUI_DIR="$PACKAGE_DIR/gui"
PACKAGE_TMUX_DIR="$PACKAGE_DIR/tools/tmux"
PACKAGE_XCLIP_DIR="$PACKAGE_DIR/tools/xclip"
PYINSTALLER_ROOT="$(mktemp -d "${TMPDIR:-/tmp}/pocketagents-pyinstaller.XXXXXX")"
trap 'rm -rf "$PYINSTALLER_ROOT"' EXIT

rm -rf "$PACKAGE_DIR" "$DIST_SERVICE_DIR" "$DIST_QT_DIR"
mkdir -p "$PACKAGE_SERVICE_DIR" "$PACKAGE_GUI_DIR" "$PACKAGE_DIR/assets"

dotnet publish "$SERVICE_PROJECT" \
  -c "$CONFIGURATION" \
  -r "$RUNTIME" \
  --self-contained true \
  -p:PublishSingleFile=true \
  -p:DebugType=None \
  -o "$PACKAGE_SERVICE_DIR"

pyinstaller \
  --noconfirm \
  --clean \
  --onedir \
  --name PocketAgents.GUI \
  --distpath "$PYINSTALLER_ROOT/dist" \
  --workpath "$PYINSTALLER_ROOT/work" \
  --specpath "$PYINSTALLER_ROOT/spec" \
  --add-data "$APP_ICON:assets" \
  "$QT_APP"
cp -R "$PYINSTALLER_ROOT/dist/PocketAgents.GUI"/. "$PACKAGE_GUI_DIR/"
cp "$APP_ICON" "$PACKAGE_DIR/assets/logo.png"
cp "$ROOT/README.md" "$PACKAGE_DIR/README.md"

TMUX_PACKAGE_ROOT="$(mktemp -d "${TMPDIR:-/tmp}/pocketagents-tmux.XXXXXX")"
if ! command -v apt-get >/dev/null 2>&1 || ! command -v dpkg-deb >/dev/null 2>&1; then
  echo "apt-get and dpkg-deb are required to bundle the Ubuntu tmux runtime." >&2
  exit 127
fi
(
  cd "$TMUX_PACKAGE_ROOT"
  apt-get download tmux libevent-core-2.1-7t64 libutempter0 libtinfo6 xclip >/dev/null
  mkdir -p extracted
  for package in ./*.deb; do
    dpkg-deb -x "$package" extracted
  done
)
mkdir -p "$PACKAGE_TMUX_DIR/bin" "$PACKAGE_TMUX_DIR/lib" "$PACKAGE_TMUX_DIR/licenses"
mkdir -p "$PACKAGE_XCLIP_DIR/bin" "$PACKAGE_XCLIP_DIR/licenses"
cp "$TMUX_PACKAGE_ROOT/extracted/usr/bin/tmux" "$PACKAGE_TMUX_DIR/bin/tmux"
cp "$TMUX_PACKAGE_ROOT/extracted/usr/bin/xclip" "$PACKAGE_XCLIP_DIR/bin/xclip"
tee "$PACKAGE_TMUX_DIR/tmux.conf" >/dev/null <<'TMUX'
set-option -g status off
set-option -g prefix None
set-option -g prefix2 None
set-option -g mouse off
set-option -g terminal-overrides '*:smcup@:rmcup@'
set-option -s set-clipboard external
TMUX
find "$TMUX_PACKAGE_ROOT/extracted" \( -type f -o -type l \) \( -name 'libevent_core-*.so.*' -o -name 'libutempter.so.*' -o -name 'libtinfo.so.*' \) \
  -exec cp -a {} "$PACKAGE_TMUX_DIR/lib/" \;
for package_name in tmux libevent-core-2.1-7t64 libutempter0 libtinfo6; do
  copyright="$TMUX_PACKAGE_ROOT/extracted/usr/share/doc/$package_name/copyright"
  if [[ -f "$copyright" ]]; then
    cp "$copyright" "$PACKAGE_TMUX_DIR/licenses/$package_name.copyright"
  fi
done
cp "$TMUX_PACKAGE_ROOT/extracted/usr/share/doc/xclip/copyright" "$PACKAGE_XCLIP_DIR/licenses/xclip.copyright"
rm -rf "$TMUX_PACKAGE_ROOT"
TMUX_VERSION="$(LD_LIBRARY_PATH="$PACKAGE_TMUX_DIR/lib" "$PACKAGE_TMUX_DIR/bin/tmux" -V)"
if [[ "$TMUX_VERSION" != tmux\ * ]]; then
  echo "Bundled tmux runtime failed its version check: $TMUX_VERSION" >&2
  exit 1
fi

tee "$PACKAGE_DIR/PocketAgents" >/dev/null <<'SH'
#!/usr/bin/env bash
set -euo pipefail

SCRIPT_DIR="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd)"
export POCKETAGENTS_ORIGINAL_LD_LIBRARY_PATH="${LD_LIBRARY_PATH-}"
export PYINSTALLER_RESET_ENVIRONMENT=1
unset _PYI_APPLICATION_HOME_DIR _PYI_ARCHIVE_FILE _PYI_PARENT_PROCESS_LEVEL _PYI_SPLASH_IPC _MEIPASS2 LD_LIBRARY_PATH_ORIG || true
export POCKETAGENTS_SERVICE_PATH="$SCRIPT_DIR/service/PocketAgents.Service"
export POCKETAGENTS_TMUX_PATH="$SCRIPT_DIR/tools/tmux/bin/tmux"
export POCKETAGENTS_LAUNCHER_PATH="$SCRIPT_DIR/PocketAgents"
export PATH="$SCRIPT_DIR/tools/xclip/bin:$PATH"
export LD_LIBRARY_PATH="$SCRIPT_DIR/tools/tmux/lib${LD_LIBRARY_PATH:+:$LD_LIBRARY_PATH}"
if [[ "${1-}" == "--tmux-cli" && "${2-}" == "CodexCli" && "${3-}" == "--" ]]; then
  exec "$SCRIPT_DIR/gui/PocketAgents.GUI" "$1" "$2" "$3" --no-alt-screen "${@:4}"
fi
exec "$SCRIPT_DIR/gui/PocketAgents.GUI" "$@"
SH
chmod +x "$PACKAGE_DIR/PocketAgents" "$PACKAGE_SERVICE_DIR/PocketAgents.Service" "$PACKAGE_GUI_DIR/PocketAgents.GUI" "$PACKAGE_TMUX_DIR/bin/tmux" "$PACKAGE_XCLIP_DIR/bin/xclip"

# Keep the established dist launcher name as a convenience alias.
rm -f "$DIST_DIR/QtDesktop.sh"
ln -s "$PACKAGE_NAME/PocketAgents" "$DIST_DIR/QtDesktop.sh"

tar -C "$DIST_DIR" -czf "$DIST_DIR/$PACKAGE_NAME.tar.gz" "$PACKAGE_NAME"

PACKAGE_SMOKE_DIR="$(mktemp -d "${TMPDIR:-/tmp}/pocketagents-dist-smoke.XXXXXX")"
cp -R "$PACKAGE_DIR" "$PACKAGE_SMOKE_DIR/"
COPIED_PACKAGE="$PACKAGE_SMOKE_DIR/$PACKAGE_NAME"
PACKAGE_COMMAND="$("$COPIED_PACKAGE/PocketAgents" --print-service-command "$PACKAGE_SMOKE_DIR/home")"
EXPECTED_SERVICE="$COPIED_PACKAGE/service/PocketAgents.Service"
if [[ "$PACKAGE_COMMAND" != "$EXPECTED_SERVICE --home $PACKAGE_SMOKE_DIR/home" ]]; then
  echo "Portable launcher resolved an unexpected service command:" >&2
  echo "  $PACKAGE_COMMAND" >&2
  echo "Expected:" >&2
  echo "  $EXPECTED_SERVICE --home $PACKAGE_SMOKE_DIR/home" >&2
  exit 1
fi
COPIED_TMUX_VERSION="$(LD_LIBRARY_PATH="$COPIED_PACKAGE/tools/tmux/lib" "$COPIED_PACKAGE/tools/tmux/bin/tmux" -V)"
if [[ "$COPIED_TMUX_VERSION" != tmux\ * ]]; then
  echo "Copied package tmux runtime failed: $COPIED_TMUX_VERSION" >&2
  exit 1
fi
COPIED_XCLIP_VERSION="$("$COPIED_PACKAGE/tools/xclip/bin/xclip" -version 2>&1)"
if [[ "$COPIED_XCLIP_VERSION" != *"xclip version"* ]]; then
  echo "Copied package xclip runtime failed: $COPIED_XCLIP_VERSION" >&2
  exit 1
fi
CONTAMINATED_SELF_TEST="$(
  QT_QPA_PLATFORM=offscreen \
  _PYI_APPLICATION_HOME_DIR=/invalid/pocketagents \
  _PYI_ARCHIVE_FILE=/invalid/pocketagents.pkg \
  _PYI_PARENT_PROCESS_LEVEL=1 \
  LD_LIBRARY_PATH_ORIG=/invalid/pocketagents-libs \
  "$COPIED_PACKAGE/PocketAgents" --self-test
)"
if [[ "$CONTAMINATED_SELF_TEST" != *"Qt self-test passed."* ]]; then
  echo "PocketAgents could not restart from a managed CLI with inherited PyInstaller state." >&2
  echo "$CONTAMINATED_SELF_TEST" >&2
  exit 1
fi
if command -v script >/dev/null 2>&1; then
  FAKE_CLI_DIR="$PACKAGE_SMOKE_DIR/fake-cli"
  SMOKE_TMUX_DIR="$PACKAGE_SMOKE_DIR/tmux-sockets"
  SMOKE_CLI_ENV="$PACKAGE_SMOKE_DIR/tmux-child.env"
  mkdir -p "$FAKE_CLI_DIR"
  mkdir -m 700 "$SMOKE_TMUX_DIR"
  tee "$FAKE_CLI_DIR/codex" >/dev/null <<'SH'
#!/usr/bin/env sh
env > "$POCKETAGENTS_SMOKE_ENV_FILE"
SH
  chmod +x "$FAKE_CLI_DIR/codex"
  timeout 10 script -qec "env TMUX_TMPDIR=$SMOKE_TMUX_DIR POCKETAGENTS_SMOKE_ENV_FILE=$SMOKE_CLI_ENV PATH=$FAKE_CLI_DIR:$PATH $COPIED_PACKAGE/PocketAgents --tmux-cli CodexCli" /dev/null >/dev/null
  if ! grep -Fq 'POCKETAGENTS_TMUX_SESSION=pocketagents-codex-' "$SMOKE_CLI_ENV"; then
    echo "Copied package did not launch an interactive CLI inside bundled tmux." >&2
    cat "$SMOKE_CLI_ENV" >&2
    exit 1
  fi
  if grep -q '^TMUX=' "$SMOKE_CLI_ENV"; then
    echo "Managed CLI still detects TMUX and will divert clipboard writes to the tmux buffer." >&2
    exit 1
  fi
  if grep -q '^_PYI_' "$SMOKE_CLI_ENV"; then
    echo "Managed CLI inherited private PyInstaller state." >&2
    exit 1
  fi
  if ! grep -q "^PATH=$COPIED_PACKAGE/tools/xclip/bin:" "$SMOKE_CLI_ENV"; then
    echo "Managed CLI cannot discover the bundled system clipboard helper." >&2
    exit 1
  fi
fi
QT_QPA_PLATFORM="${QT_QPA_PLATFORM:-offscreen}" "$COPIED_PACKAGE/PocketAgents" --service-smoke "$PACKAGE_SMOKE_DIR/service-smoke-home" >/dev/null
QT_QPA_PLATFORM="${QT_QPA_PLATFORM:-offscreen}" "$COPIED_PACKAGE/PocketAgents" --screenshot-all "$PACKAGE_SMOKE_DIR/pages" >/dev/null
if [[ "$(find "$PACKAGE_SMOKE_DIR/pages" -maxdepth 1 -name "*.png" | wc -l)" -ne 5 ]]; then
  echo "Portable package did not render all expected Qt pages." >&2
  exit 1
fi
rm -rf "$PACKAGE_SMOKE_DIR"

cat <<EOF

Build checks passed.
Portable Ubuntu directory:
  ./dist/$PACKAGE_NAME
One-command GUI launcher:
  ./dist/$PACKAGE_NAME/PocketAgents
Portable archive:
  ./dist/$PACKAGE_NAME.tar.gz
The copied package includes the Qt/Python and .NET runtimes.
Codex CLI or Claude Code CLI must still be installed on the target host.
EOF
