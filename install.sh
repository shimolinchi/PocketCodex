#!/usr/bin/env bash
set -euo pipefail

ROOT="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd)"
BUILD=0
DESKTOP_SHORTCUT=0
RUN_APP=0

usage() {
  cat <<'EOF'
Usage: ./install.sh [--build] [--desktop-shortcut] [--run]

Options:
  --build             Run ./build.sh first.
  --desktop-shortcut  Create a user desktop application entry.
  --run               Launch PocketAgents Qt Desktop.
  -h, --help          Show this help.
EOF
}

while [[ $# -gt 0 ]]; do
  case "$1" in
    --build)
      BUILD=1
      ;;
    --desktop-shortcut)
      DESKTOP_SHORTCUT=1
      ;;
    --run)
      RUN_APP=1
      ;;
    -h|--help)
      usage
      exit 0
      ;;
    *)
      echo "Unknown option: $1" >&2
      usage >&2
      exit 2
      ;;
  esac
  shift
done

if [[ "$BUILD" -eq 1 ]]; then
  "$ROOT/build.sh"
fi

DIST_LAUNCHER="$ROOT/dist/QtDesktop.sh"
SOURCE_LAUNCHER="$ROOT/apps/QtDesktop/run.sh"
if [[ -x "$DIST_LAUNCHER" ]]; then
  LAUNCHER="$DIST_LAUNCHER"
elif [[ -x "$SOURCE_LAUNCHER" ]]; then
  LAUNCHER="$SOURCE_LAUNCHER"
else
  echo "Qt launcher not found. Run ./build.sh first or restore apps/QtDesktop/run.sh." >&2
  exit 1
fi

DIST_ICON="$ROOT/dist/QtDesktop/assets/logo.png"
SOURCE_ICON="$ROOT/legacy/WindowsForms/Assets/logo.png"
if [[ -f "$DIST_ICON" ]]; then
  APP_ICON="$DIST_ICON"
elif [[ -f "$SOURCE_ICON" ]]; then
  APP_ICON="$SOURCE_ICON"
else
  APP_ICON=""
fi

desktop_exec_escape() {
  local value="$1"
  value="${value//\\/\\\\}"
  value="${value//\"/\\\"}"
  printf '"%s"' "$value"
}

if [[ "$DESKTOP_SHORTCUT" -eq 1 ]]; then
  if [[ "$(uname -s)" == "Darwin" ]]; then
    APP_BUNDLE="$HOME/Applications/PocketAgents.app"
    APP_CONTENTS="$APP_BUNDLE/Contents"
    APP_MACOS="$APP_CONTENTS/MacOS"
    APP_RESOURCES="$APP_CONTENTS/Resources"
    mkdir -p "$APP_MACOS" "$APP_RESOURCES"
    tee "$APP_MACOS/PocketAgents" >/dev/null <<EOF
#!/usr/bin/env bash
export PATH="/opt/homebrew/bin:/usr/local/bin:\$PATH"
exec $(printf '%q' "$LAUNCHER") "\$@"
EOF
    chmod +x "$APP_MACOS/PocketAgents"
    if [[ -n "$APP_ICON" ]]; then
      cp "$APP_ICON" "$APP_RESOURCES/logo.png"
    fi
    tee "$APP_CONTENTS/Info.plist" >/dev/null <<'EOF'
<?xml version="1.0" encoding="UTF-8"?>
<!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
<plist version="1.0">
<dict>
  <key>CFBundleDisplayName</key><string>PocketAgents</string>
  <key>CFBundleExecutable</key><string>PocketAgents</string>
  <key>CFBundleIdentifier</key><string>com.pocketagents.qt</string>
  <key>CFBundleName</key><string>PocketAgents</string>
  <key>CFBundlePackageType</key><string>APPL</string>
  <key>CFBundleShortVersionString</key><string>1.0</string>
  <key>LSMinimumSystemVersion</key><string>12.0</string>
  <key>NSHighResolutionCapable</key><true/>
</dict>
</plist>
EOF
    echo "macOS application created: $APP_BUNDLE"
  else
    DATA_HOME="${XDG_DATA_HOME:-$HOME/.local/share}"
    APPLICATIONS_DIR="$DATA_HOME/applications"
    DESKTOP_FILE="$APPLICATIONS_DIR/pocketagents.desktop"
    mkdir -p "$APPLICATIONS_DIR"
    cat > "$DESKTOP_FILE" <<EOF
[Desktop Entry]
Type=Application
Name=PocketAgents
Comment=Telegram controller for local Codex and Claude CLI agents
Exec=$(desktop_exec_escape "$LAUNCHER")
Path=$ROOT
Terminal=false
$(if [[ -n "$APP_ICON" ]]; then printf 'Icon=%s\n' "$APP_ICON"; fi)
Categories=Development;
StartupNotify=true
EOF
    chmod 0644 "$DESKTOP_FILE"
    echo "Desktop entry created: $DESKTOP_FILE"
  fi
fi

echo "PocketAgents is ready:"
echo "  $LAUNCHER"

if [[ "$RUN_APP" -eq 1 ]]; then
  "$LAUNCHER" >/dev/null 2>&1 &
  echo "PocketAgents started with PID $!"
fi
