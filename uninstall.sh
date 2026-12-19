#!/usr/bin/env bash
set -euo pipefail

PLUGIN_DIR="${1:-$HOME/.gemini/config/plugins/computer-use}"

echo "==> Stopping any running MacCuaHelper..."
pkill -x MacCuaHelper >/dev/null 2>&1 || true
rm -f /tmp/antigravity-cua-control.sock

if [ -d "$PLUGIN_DIR" ]; then
  rm -rf "$PLUGIN_DIR"
  echo "Removed $PLUGIN_DIR"
else
  echo "Plugin directory not found at $PLUGIN_DIR (nothing to remove)."
fi
