#!/usr/bin/env bash
set -euo pipefail

ROOT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
PLUGIN_DIR="${1:-$HOME/.gemini/config/plugins/computer-use}"

echo "==> Checking prerequisites..."
if ! command -v node >/dev/null 2>&1; then
  echo "Error: Node.js 20+ is required. Install from https://nodejs.org/ or via 'brew install node'." >&2
  exit 1
fi
echo "    Node.js: $(node --version)"

if ! command -v swift >/dev/null 2>&1; then
  echo "Error: Swift toolchain is required. Install Xcode Command Line Tools via: xcode-select --install" >&2
  exit 1
fi
echo "    Swift: $(swift --version | head -n 1)"

echo "==> Building MacCuaHelper (Release)..."
(cd "$ROOT_DIR/native/MacCuaHelper" && swift build -c release)
HELPER_BIN="$ROOT_DIR/native/MacCuaHelper/.build/release/MacCuaHelper"

if [ ! -f "$HELPER_BIN" ]; then
  echo "Error: Built MacCuaHelper binary not found at $HELPER_BIN" >&2
  exit 1
fi

echo "==> Stopping any running MacCuaHelper instance..."
pkill -x MacCuaHelper >/dev/null 2>&1 || true
sleep 0.15

echo "==> Installing Antigravity Computer Use plugin to $PLUGIN_DIR..."
mkdir -p \
  "$PLUGIN_DIR/bin" \
  "$PLUGIN_DIR/server" \
  "$PLUGIN_DIR/hooks" \
  "$PLUGIN_DIR/assets" \
  "$PLUGIN_DIR/agents" \
  "$PLUGIN_DIR/rules" \
  "$PLUGIN_DIR/skills/computer-use/docs"

# Remove stale files in managed directories so deleted repo files do not linger
rm -f \
  "$PLUGIN_DIR/server/"*.mjs \
  "$PLUGIN_DIR/hooks/"*.mjs \
  "$PLUGIN_DIR/agents/"*.md \
  "$PLUGIN_DIR/rules/"*.md \
  "$PLUGIN_DIR/skills/computer-use/docs/"*.md

cp "$ROOT_DIR/plugin/plugin.json" "$PLUGIN_DIR/"
cp "$ROOT_DIR/plugin/hooks.json" "$PLUGIN_DIR/"
cp "$ROOT_DIR/plugin/assets/logo.svg" "$PLUGIN_DIR/assets/"
cp "$ROOT_DIR/plugin/agents/"*.md "$PLUGIN_DIR/agents/"
cp "$ROOT_DIR/plugin/rules/"*.md "$PLUGIN_DIR/rules/"
cp "$ROOT_DIR/plugin/skills/computer-use/SKILL.md" "$PLUGIN_DIR/skills/computer-use/"
cp "$ROOT_DIR/plugin/skills/computer-use/docs/"*.md "$PLUGIN_DIR/skills/computer-use/docs/"
cp "$ROOT_DIR/README.md" "$PLUGIN_DIR/"

cp "$ROOT_DIR/server/"*.mjs "$PLUGIN_DIR/server/"
cp "$ROOT_DIR/hooks/"*.mjs "$PLUGIN_DIR/hooks/"
cp "$HELPER_BIN" "$PLUGIN_DIR/bin/MacCuaHelper"
chmod +x "$PLUGIN_DIR/bin/MacCuaHelper"

SERVER_PATH="$PLUGIN_DIR/server/mcp-server.mjs"
INSTALLED_HELPER="$PLUGIN_DIR/bin/MacCuaHelper"

cat > "$PLUGIN_DIR/mcp_config.json" <<EOF
{
  "mcpServers": {
    "cua": {
      "command": "node",
      "args": [
        "$SERVER_PATH"
      ],
      "env": {
        "AGY_CUA_HELPER_PATH": "$INSTALLED_HELPER"
      }
    }
  }
}
EOF

echo ""
echo "Installed successfully!"
echo "  Plugin directory : $PLUGIN_DIR"
echo "  MCP server       : $SERVER_PATH"
echo "  Native helper    : $INSTALLED_HELPER"
echo ""
echo "macOS Permissions Required (one-time):"
echo "  1. System Settings -> Privacy & Security -> Accessibility"
echo "     Allow Antigravity (and/or Terminal / $INSTALLED_HELPER)"
echo "  2. System Settings -> Privacy & Security -> Screen & System Audio Recording"
echo "     Allow Antigravity (and/or Terminal / $INSTALLED_HELPER)"
echo ""
echo "Antigravity discovers the plugin automatically on the next conversation (restart Antigravity if the Plugins UI cache has not refreshed yet)."
