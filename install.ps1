#Requires -Version 5.1
<#
.SYNOPSIS
  Builds the native Windows helper (WinCuaHelper) and installs the Computer Use plugin for Antigravity.
.PARAMETER PluginDir
  Optional custom plugin install directory. Defaults to $env:USERPROFILE\.gemini\config\plugins\computer-use
.PARAMETER SkipBuild
  Skip `dotnet build` if WinCuaHelper.exe is already built.
#>
param(
  [string]$PluginDir = (Join-Path $env:USERPROFILE ".gemini\config\plugins\computer-use"),
  [switch]$SkipBuild
)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $MyInvocation.MyCommand.Path

Write-Host "==> Checking prerequisites..." -ForegroundColor Cyan
if (-not (Get-Command node -ErrorAction SilentlyContinue)) {
  throw "Node.js 20+ is required. Install from https://nodejs.org/"
}
$nodeVer = (& node --version).Trim()
Write-Host "    Node.js: $nodeVer"

$csproj = Join-Path $root "native\WinCuaHelper\WinCuaHelper.csproj"
$buildOut = Join-Path $root "native\WinCuaHelper\bin\Release\net8.0-windows"

if (-not $SkipBuild) {
  if (-not (Get-Command dotnet -ErrorAction SilentlyContinue)) {
    throw ".NET 8 SDK is required to build WinCuaHelper. Install from https://dotnet.microsoft.com/download/dotnet/8.0"
  }
  $dotnetVer = (& dotnet --version).Trim()
  Write-Host "    .NET SDK: $dotnetVer"
  Write-Host "==> Building WinCuaHelper (Release)..." -ForegroundColor Cyan
  & dotnet build $csproj -c Release -v minimal
  if ($LASTEXITCODE -ne 0) { throw "dotnet build failed." }
}

if (-not (Test-Path (Join-Path $buildOut "WinCuaHelper.exe"))) {
  throw "WinCuaHelper.exe not found at $buildOut"
}

Write-Host "==> Stopping any running WinCuaHelper instance..." -ForegroundColor Cyan
Get-Process WinCuaHelper -ErrorAction SilentlyContinue | Stop-Process -Force -ErrorAction SilentlyContinue
Start-Sleep -Milliseconds 150

Write-Host "==> Installing Antigravity Computer Use plugin to $PluginDir..." -ForegroundColor Cyan
foreach ($sub in @("bin", "server", "hooks", "assets", "agents", "rules", "skills\computer-use\docs")) {
  New-Item -ItemType Directory -Force -Path (Join-Path $PluginDir $sub) | Out-Null
}

# Remove stale files in managed directories so deleted repo files do not linger
foreach ($cleanSpec in @(
  @("server", "*.mjs"),
  @("hooks", "*.mjs"),
  @("agents", "*.md"),
  @("rules", "*.md"),
  @("skills\computer-use\docs", "*.md")
)) {
  Remove-Item -Force -ErrorAction SilentlyContinue (Join-Path $PluginDir (Join-Path $cleanSpec[0] $cleanSpec[1]))
}

# Copy plugin templates
Copy-Item -Force (Join-Path $root "plugin\plugin.json") $PluginDir
Copy-Item -Force (Join-Path $root "plugin\hooks.json") $PluginDir
Copy-Item -Force (Join-Path $root "plugin\assets\logo.svg") (Join-Path $PluginDir "assets\")
Copy-Item -Force (Join-Path $root "plugin\agents\*.md") (Join-Path $PluginDir "agents\")
Copy-Item -Force (Join-Path $root "plugin\rules\*.md") (Join-Path $PluginDir "rules\")
Copy-Item -Force (Join-Path $root "plugin\skills\computer-use\SKILL.md") (Join-Path $PluginDir "skills\computer-use\")
Copy-Item -Force (Join-Path $root "plugin\skills\computer-use\docs\*.md") (Join-Path $PluginDir "skills\computer-use\docs\")
Copy-Item -Force (Join-Path $root "README.md") $PluginDir

# Copy server, hooks, and native binaries
Copy-Item -Force (Join-Path $root "server\*.mjs") (Join-Path $PluginDir "server\")
Copy-Item -Force (Join-Path $root "hooks\*.mjs") (Join-Path $PluginDir "hooks\")

foreach ($f in @("WinCuaHelper.exe", "WinCuaHelper.dll", "WinCuaHelper.runtimeconfig.json", "WinCuaHelper.deps.json")) {
  Copy-Item -Force (Join-Path $buildOut $f) (Join-Path $PluginDir "bin\")
}

# Generate user-specific mcp_config.json with forward slashes
$serverPath = (Join-Path $PluginDir "server\mcp-server.mjs") -replace '\\', '/'
$helperPath = (Join-Path $PluginDir "bin\WinCuaHelper.exe") -replace '\\', '/'

$mcpConfig = [ordered]@{
  mcpServers = [ordered]@{
    cua = [ordered]@{
      command = "node"
      args    = @($serverPath)
      env     = [ordered]@{
        AGY_CUA_HELPER_PATH = $helperPath
      }
    }
  }
} | ConvertTo-Json -Depth 5

# Write UTF-8 without BOM (PowerShell 5.1 Set-Content -Encoding UTF8 writes a BOM)
$utf8NoBom = New-Object System.Text.UTF8Encoding($false)
[System.IO.File]::WriteAllText((Join-Path $PluginDir "mcp_config.json"), ($mcpConfig + "`n"), $utf8NoBom)

Write-Host ""
Write-Host "Installed successfully!" -ForegroundColor Green
Write-Host "  Plugin directory : $PluginDir"
Write-Host "  MCP server       : $serverPath"
Write-Host "  Native helper    : $helperPath"
Write-Host ""
Write-Host "Antigravity discovers the plugin automatically on the next conversation (restart Antigravity if the Plugins UI cache has not refreshed yet)."
