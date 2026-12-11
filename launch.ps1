param(
    [switch]$Rebuild
)

$ErrorActionPreference = "Stop"
$proj = Join-Path $PSScriptRoot "src\ChorusCode.Desktop\ChorusCode.Desktop.csproj"
$exe = Join-Path $PSScriptRoot "src\ChorusCode.Desktop\bin\Debug\net10.0-windows\ChorusCode.exe"

if ($Rebuild -or -not (Test-Path $exe)) {
    Write-Host "Building ChorusCode Desktop..." -ForegroundColor Cyan
    dotnet build $proj -c Debug
    if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
}

Write-Host "Launching ChorusCode Desktop..." -ForegroundColor Green
Start-Process -FilePath $exe -WorkingDirectory (Split-Path $exe)
