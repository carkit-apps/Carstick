# Builds Carstick.exe into this folder: the car's file server (Go), then the Windows app
# (.NET SDK). The app library is separate: python -I -X utf8 apps\build_library.py
$ErrorActionPreference = "Stop"
Set-Location $PSScriptRoot
if (Get-Process Carstick -ErrorAction SilentlyContinue | Where-Object { $_.Path -eq (Join-Path $PSScriptRoot "Carstick.exe") }) {
    throw "Carstick.exe in this folder is running: quit it from its tray icon first."
}
& "$PSScriptRoot\phone-server\build.ps1"
Set-Location "$PSScriptRoot\windows"
dotnet build -c Release -nologo -v q
if ($LASTEXITCODE -ne 0) { throw "dotnet build failed" }
Copy-Item "$PSScriptRoot\windows\bin\Release\net48\Carstick.exe" "$PSScriptRoot\Carstick.exe" -Force
Set-Location $PSScriptRoot
"Carstick.exe  {0:N0} bytes" -f (Get-Item "$PSScriptRoot\Carstick.exe").Length
if (-not (Test-Path "$PSScriptRoot\apps\files")) { "The app library is empty: run  python -I -X utf8 apps\build_library.py" }
