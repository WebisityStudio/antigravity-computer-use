#Requires -Version 5.1
param(
  [string]$PluginDir = (Join-Path $env:USERPROFILE ".gemini\config\plugins\computer-use")
)

$ErrorActionPreference = 'Stop'

Write-Host "==> Stopping any running WinCuaHelper..." -ForegroundColor Cyan
Get-Process WinCuaHelper -ErrorAction SilentlyContinue | Stop-Process -Force -ErrorAction SilentlyContinue
Start-Sleep -Milliseconds 150

if (Test-Path $PluginDir) {
  Remove-Item -Recurse -Force $PluginDir
  Write-Host "Removed $PluginDir" -ForegroundColor Green
} else {
  Write-Host "Plugin directory not found at $PluginDir (nothing to remove)." -ForegroundColor Yellow
}
