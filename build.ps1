param(
  [string]$Configuration = "Release",
  [string]$Runtime = "win-x64"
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

  throw "dotnet SDK 8+ is required to build PocketCodex. Install it, then run .\build.ps1 again."
}

$dotnet = Get-DotNet
$project = Join-Path $root "PocketCodex.App\PocketCodex.App.csproj"
$publishDir = Join-Path $root "PocketCodex.App\bin\$Configuration\net8.0-windows\$Runtime\publish"
$publishedExe = Join-Path $publishDir "PocketCodex.exe"
$distDir = Join-Path $root "dist"
$distExe = Join-Path $distDir "PocketCodex.exe"

& $dotnet publish $project `
  -c $Configuration `
  -r $Runtime `
  --self-contained true `
  /p:PublishSingleFile=true `
  /p:IncludeNativeLibrariesForSelfExtract=true `
  /p:EnableCompressionInSingleFile=true

if ($LASTEXITCODE -ne 0) {
  throw "dotnet publish failed with exit code $LASTEXITCODE."
}

if (-not (Test-Path -LiteralPath $publishedExe)) {
  throw "Published executable was not created: $publishedExe"
}

New-Item -ItemType Directory -Path $distDir -Force | Out-Null
Copy-Item -LiteralPath $publishedExe -Destination $distExe -Force

$publishedPdb = Join-Path $publishDir "PocketCodex.pdb"
if (Test-Path -LiteralPath $publishedPdb) {
  Copy-Item -LiteralPath $publishedPdb -Destination (Join-Path $distDir "PocketCodex.pdb") -Force
}

Write-Host ""
Write-Host "Build output:"
Write-Host "  $distExe"
