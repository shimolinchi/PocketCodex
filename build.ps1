param(
  [string]$Configuration = "Release",
  [string]$Runtime = "win-x64",
  [switch]$SkipTests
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

  throw "dotnet SDK 8+ is required to build PocketAgents. Install it, then run .\build.ps1 again."
}

$dotnet = Get-DotNet

function Get-Python {
  $candidates = @()
  if ($env:POCKETAGENTS_PYTHON) {
    $candidates += @{ Path = $env:POCKETAGENTS_PYTHON; Args = @() }
  }

  foreach ($name in @("python", "python3")) {
    $command = Get-Command $name -ErrorAction SilentlyContinue
    if ($command) {
      $candidates += @{ Path = $command.Source; Args = @() }
    }
  }

  $py = Get-Command py -ErrorAction SilentlyContinue
  if ($py) {
    $candidates += @{ Path = $py.Source; Args = @("-3") }
  }

  foreach ($candidate in $candidates) {
    try {
      & $candidate.Path @($candidate.Args + @("-c", "import sys; raise SystemExit(0 if sys.version_info >= (3, 9) else 1)")) 2>$null
      if ($LASTEXITCODE -eq 0) {
        return $candidate
      }
    }
    catch {
    }
  }

  throw "Python 3.9+ is required to build/check the Qt frontend. Install Python or set POCKETAGENTS_PYTHON to python.exe."
}

$serviceProject = Join-Path $root "src\Service\Service.csproj"
$testsProject = Join-Path $root "tests\Core.Tests\Core.Tests.csproj"
$solutionFile = Join-Path $root "PocketAgents.slnx"
$qtApp = Join-Path $root "apps\QtDesktop\app.py"
$qtSourceDir = Join-Path $root "apps\QtDesktop"
$appIcon = Join-Path $root "legacy\WindowsForms\Assets\logo.png"
$distDir = Join-Path $root "dist"
$distServiceDir = Join-Path $distDir "service"
$distQtDir = Join-Path $distDir "QtDesktop"

$sdkVersion = ((& $dotnet --version) | Select-Object -First 1).Trim()
$sdkMajor = 0
[void][int]::TryParse(($sdkVersion -split '\.')[0], [ref]$sdkMajor)
if ($sdkMajor -ge 9) {
  & $dotnet build $solutionFile -c $Configuration
  if ($LASTEXITCODE -ne 0) {
    throw "dotnet solution build failed with exit code $LASTEXITCODE."
  }
} else {
  foreach ($project in @($serviceProject, $testsProject)) {
    & $dotnet build $project -c $Configuration
    if ($LASTEXITCODE -ne 0) {
      throw "dotnet project build failed for '$project' with exit code $LASTEXITCODE."
    }
  }
}

if (-not $SkipTests) {
  & $dotnet run --project $testsProject
  if ($LASTEXITCODE -ne 0) {
    throw "Core tests failed with exit code $LASTEXITCODE."
  }
}

$python = Get-Python
& $python.Path @($python.Args + @("-m", "py_compile", $qtApp))
if ($LASTEXITCODE -ne 0) {
  throw "Qt frontend syntax check failed with exit code $LASTEXITCODE."
}

& $python.Path @($python.Args + @($qtApp, "--self-test"))
if ($LASTEXITCODE -ne 0) {
  throw "Qt frontend self-test failed with exit code $LASTEXITCODE."
}

New-Item -ItemType Directory -Path $distDir -Force | Out-Null
& $dotnet publish $serviceProject -c $Configuration -r $Runtime --self-contained true -o $distServiceDir
if ($LASTEXITCODE -ne 0) {
  throw "Service publish failed with exit code $LASTEXITCODE."
}

if (Test-Path -LiteralPath $distQtDir) {
  Remove-Item -LiteralPath $distQtDir -Recurse -Force
}
Copy-Item -LiteralPath $qtSourceDir -Destination $distQtDir -Recurse
$distQtAssetsDir = Join-Path $distQtDir "assets"
New-Item -ItemType Directory -Path $distQtAssetsDir -Force | Out-Null
Copy-Item -LiteralPath $appIcon -Destination (Join-Path $distQtAssetsDir "logo.png") -Force

$distPs1 = Join-Path $distDir "QtDesktop.ps1"
$distCmd = Join-Path $distDir "QtDesktop.cmd"
Set-Content -LiteralPath $distPs1 -Encoding UTF8 -Value @"
param(
  [Parameter(ValueFromRemainingArguments = `$true)]
  [string[]]`$AppArgs
)
`$serviceExe = Join-Path `$PSScriptRoot "service\PocketAgents.Service.exe"
`$serviceDll = Join-Path `$PSScriptRoot "service\PocketAgents.Service.dll"
if (Test-Path -LiteralPath `$serviceExe) {
  `$env:POCKETAGENTS_SERVICE_PATH = `$serviceExe
} elseif (Test-Path -LiteralPath `$serviceDll) {
  `$env:POCKETAGENTS_SERVICE_PATH = `$serviceDll
}
& (Join-Path `$PSScriptRoot "QtDesktop\run.ps1") @AppArgs
"@
Set-Content -LiteralPath $distCmd -Encoding ASCII -Value @"
@echo off
powershell -NoProfile -ExecutionPolicy Bypass -File "%~dp0QtDesktop.ps1" %*
"@

$packageSmokeDir = Join-Path ([System.IO.Path]::GetTempPath()) ("pocketagents-dist-smoke-" + [Guid]::NewGuid().ToString("N"))
New-Item -ItemType Directory -Path $packageSmokeDir -Force | Out-Null
try {
  Copy-Item -Path (Join-Path $distDir "*") -Destination $packageSmokeDir -Recurse -Force
  $packageLauncher = Join-Path $packageSmokeDir "QtDesktop.ps1"
  $packageHome = Join-Path $packageSmokeDir "home"
  $expectedService = Join-Path $packageSmokeDir "service\PocketAgents.Service.exe"
  $actualCommand = ((& $packageLauncher --print-service-command $packageHome) | Out-String).Trim()
  if ($LASTEXITCODE -ne 0) {
    throw "Packaged Qt launcher command check failed with exit code $LASTEXITCODE."
  }

  if (!$actualCommand.Contains($expectedService) -or !$actualCommand.Contains("--home") -or !$actualCommand.Contains($packageHome)) {
    throw "Packaged Qt launcher resolved an unexpected service command. Actual: '$actualCommand'. Expected service under: '$expectedService'. Expected home: '$packageHome'."
  }

  $serviceSmokeHome = Join-Path $packageSmokeDir "service-smoke-home"
  & $packageLauncher --service-smoke $serviceSmokeHome | Out-Host
  if ($LASTEXITCODE -ne 0) {
    throw "Packaged Qt service smoke failed with exit code $LASTEXITCODE."
  }

  $pageSmokeDir = Join-Path $packageSmokeDir "pages"
  & $packageLauncher --screenshot-all $pageSmokeDir | Out-Host
  if ($LASTEXITCODE -ne 0) {
    throw "Packaged Qt page screenshot smoke failed with exit code $LASTEXITCODE."
  }

  $pageCount = @(Get-ChildItem -LiteralPath $pageSmokeDir -Filter "*.png" -File).Count
  if ($pageCount -ne 5) {
    throw "Packaged Qt page screenshot smoke created $pageCount screenshots; expected 5."
  }
}
finally {
  Remove-Item -LiteralPath $packageSmokeDir -Recurse -Force -ErrorAction SilentlyContinue
}

Write-Host ""
Write-Host "Build checks passed."
Write-Host "Service publish:"
Write-Host "  .\dist\service"
Write-Host "Qt publish:"
Write-Host "  .\dist\QtDesktop"
Write-Host "Qt launchers:"
Write-Host "  .\apps\QtDesktop\run.ps1"
Write-Host "  .\apps\QtDesktop\run.cmd"
Write-Host "  .\dist\QtDesktop.ps1"
Write-Host "  .\dist\QtDesktop.cmd"
Write-Host "Package smoke:"
Write-Host "  copied dist to a temporary directory and started the published service"
Write-Host "  rendered all Qt pages from the copied package"
