param(
  [switch]$Build,
  [switch]$DesktopShortcut,
  [switch]$Run
)

$ErrorActionPreference = "Stop"
$root = Split-Path -Parent $MyInvocation.MyCommand.Path
Set-Location $root

if ($Build) {
  & (Join-Path $root "build.ps1")
}

$distLauncher = Join-Path $root "dist\QtDesktop.ps1"
$sourceLauncher = Join-Path $root "apps\QtDesktop\run.ps1"
$launcher = if (Test-Path -LiteralPath $distLauncher) { $distLauncher } else { $sourceLauncher }
if (-not (Test-Path -LiteralPath $launcher)) {
  throw "Qt launcher not found: $launcher"
}

$distIcon = Join-Path $root "dist\QtDesktop\assets\logo.png"
$sourceIcon = Join-Path $root "legacy\WindowsForms\Assets\logo.png"
$iconPath = if (Test-Path -LiteralPath $distIcon) { $distIcon } elseif (Test-Path -LiteralPath $sourceIcon) { $sourceIcon } else { $null }

if ($DesktopShortcut) {
  $desktop = [Environment]::GetFolderPath("Desktop")
  $shortcutPath = Join-Path $desktop "PocketAgents.lnk"
  $shell = New-Object -ComObject WScript.Shell
  $shortcut = $shell.CreateShortcut($shortcutPath)
  $shortcut.TargetPath = "powershell.exe"
  $shortcut.Arguments = "-NoProfile -ExecutionPolicy Bypass -File `"$launcher`""
  $shortcut.WorkingDirectory = $root
  if ($iconPath) {
    $shortcut.IconLocation = $iconPath
  }
  $shortcut.Save()
  Write-Host "Desktop shortcut created: $shortcutPath"
}

Write-Host "PocketAgents is ready:"
Write-Host "  $launcher"

if ($Run) {
  Start-Process -FilePath "powershell.exe" -ArgumentList "-NoProfile -ExecutionPolicy Bypass -File `"$launcher`"" -WorkingDirectory $root
}
