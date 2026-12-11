param (
    [Parameter(Mandatory = $true)]
    [ValidateNotNullOrEmpty()]
    [string] $Port
)

$python = Join-Path $PSScriptRoot '..\local\firmware-smoke-venv\Scripts\python.exe'
if (-not (Test-Path -LiteralPath $python -PathType Leaf)) {
    throw @'
The smoke-test Python environment is missing. Run once from smart-relay-esp32 in an ESP-IDF shell:

    python -m venv ..\local\firmware-smoke-venv
    & ..\local\firmware-smoke-venv\Scripts\python.exe -m pip install pytest-embedded-serial-esp

Then rerun test_boot.ps1 with the same port.
'@
}

$test = Join-Path $PSScriptRoot 'pytest_smart_relay.py'
& $python -m pytest -v $test --embedded-services esp --target esp32s3 --port $Port --skip-autoflash y
exit $LASTEXITCODE
