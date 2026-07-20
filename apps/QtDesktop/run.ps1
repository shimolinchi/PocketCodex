param(
  [Parameter(ValueFromRemainingArguments = $true)]
  [string[]]$AppArgs
)

$ErrorActionPreference = "Stop"
$scriptDir = Split-Path -Parent $MyInvocation.MyCommand.Path
$app = Join-Path $scriptDir "app.py"

function Get-PythonCommand {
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

  throw "Python 3.9+ is required to run Qt Desktop. Install Python or set POCKETAGENTS_PYTHON to python.exe."
}

$python = Get-PythonCommand
& $python.Path @($python.Args + @("-c", "import PySide6"))
if ($LASTEXITCODE -ne 0) {
  Write-Host "PySide6 is required. Install it with:"
  Write-Host "  python -m pip install -r `"$scriptDir\requirements.txt`""
  exit $LASTEXITCODE
}

& $python.Path @($python.Args + @($app) + $AppArgs)
