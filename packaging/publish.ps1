# Portable publish: self-contained win-x64 folder (not MSI / not forced single-file)
param([string]$Out)
$ErrorActionPreference = "Stop"
$Root = Split-Path -Parent $PSScriptRoot
if (-not $Out) { $Out = Join-Path $Root "publish\AutoProdScripts" }

Write-Host "Publishing AutoProdScripts -> $Out" -ForegroundColor Cyan

dotnet publish (Join-Path $Root "src\AutoProdScripts\AutoProdScripts.csproj") `
  -c Release `
  -r win-x64 `
  --self-contained true `
  -o $Out

if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }

# Сервер MCP ищет AutoProdScripts.exe уровнем выше: подпапку не переименовывать и не переносить отдельно.
dotnet publish (Join-Path $Root "src\AutoProdScripts.McpServer\AutoProdScripts.McpServer.csproj") `
  -c Release `
  -r win-x64 `
  --self-contained true `
  -o (Join-Path $Out "mcp")

if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }

Write-Host ""
Write-Host "Готово. Скопируйте папку:" -ForegroundColor Green
Write-Host "  $Out"
Write-Host "и запустите AutoProdScripts.exe"
