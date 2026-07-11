param(
  [Parameter(ValueFromRemainingArguments = $true)]
  [string[]]$AppArgs
)

$ErrorActionPreference = "Stop"
$scriptDir = Split-Path -Parent $MyInvocation.MyCommand.Path
$app = Join-Path $scriptDir "app.py"

function Get-PythonCommand {
  $python = Get-Command python -ErrorAction SilentlyContinue
  if ($python) {
    return @{ Path = $python.Source; Args = @() }
  }

  $python3 = Get-Command python3 -ErrorAction SilentlyContinue
  if ($python3) {
    return @{ Path = $python3.Source; Args = @() }
  }

  $py = Get-Command py -ErrorAction SilentlyContinue
  if ($py) {
    return @{ Path = $py.Source; Args = @("-3") }
  }

  throw "Python 3 is required to run Qt Desktop."
}

$python = Get-PythonCommand
& $python.Path @($python.Args + @("-c", "import PySide6"))
if ($LASTEXITCODE -ne 0) {
  Write-Host "PySide6 is required. Install it with:"
  Write-Host "  python -m pip install -r `"$scriptDir\requirements.txt`""
  exit $LASTEXITCODE
}

& $python.Path @($python.Args + @($app) + $AppArgs)
