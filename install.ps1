param(
  [switch]$Build,
  [switch]$DesktopShortcut,
  [switch]$Run
)

$ErrorActionPreference = "Stop"
$root = Split-Path -Parent $MyInvocation.MyCommand.Path
Set-Location $root

function Get-DotNet {
  $cmd = Get-Command dotnet -ErrorAction SilentlyContinue
  if ($cmd) {
    return $cmd.Source
  }

  $candidates = @(
    "C:\Program Files\dotnet\dotnet.exe",
    "C:\Program Files (x86)\dotnet\dotnet.exe"
  )

  foreach ($candidate in $candidates) {
    if (Test-Path -LiteralPath $candidate) {
      return $candidate
    }
  }

  throw "dotnet SDK 8+ is required. Install it first, then run install.ps1 again."
}

$dotnet = Get-DotNet

if ($Build) {
  & (Join-Path $root "build.ps1")
}

$exe = Join-Path $root "dist\PocketCodex.exe"
if (-not (Test-Path -LiteralPath $exe)) {
  $project = Join-Path $root "PocketCodex.App\PocketCodex.App.csproj"
  $publishDir = Join-Path $root "PocketCodex.App\bin\Release\net8.0-windows\win-x64\publish"
  $publishedExe = Join-Path $publishDir "PocketCodex.exe"

  & $dotnet publish $project `
    -c Release `
    -r win-x64 `
    --self-contained true `
    /p:PublishSingleFile=true `
    /p:IncludeNativeLibrariesForSelfExtract=true `
    /p:EnableCompressionInSingleFile=true

  New-Item -ItemType Directory -Path (Split-Path -Parent $exe) -Force | Out-Null
  Copy-Item -LiteralPath $publishedExe -Destination $exe -Force
}

if (-not (Test-Path -LiteralPath $exe)) {
  Write-Host "Published exe not found. Run:"
  Write-Host "  .\install.ps1 -Build"
  exit 0
}

if ($DesktopShortcut) {
  $desktop = [Environment]::GetFolderPath("Desktop")
  $shortcutPath = Join-Path $desktop "PocketCodex.lnk"
  $shell = New-Object -ComObject WScript.Shell
  $shortcut = $shell.CreateShortcut($shortcutPath)
  $shortcut.TargetPath = $exe
  $shortcut.WorkingDirectory = Split-Path -Parent $exe
  $shortcut.Save()
  Write-Host "Desktop shortcut created: $shortcutPath"
}

Write-Host "PocketCodex is ready:"
Write-Host "  $exe"

if ($Run) {
  Start-Process -FilePath $exe -WorkingDirectory (Split-Path -Parent $exe)
}
