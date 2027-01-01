# Build Installer.ps1 - builds "Output\PlayVault Setup.exe".
# Method: (1) publishes PlayVault self-contained for 64-bit Windows into "Staging" (the app plus the .NET runtime), then (2) compiles PlayVault.iss
#         with Inno Setup. Nothing else in the project is touched.
# Run it only when a new installer is wanted:   powershell -File "Build Installer.ps1"
$ErrorActionPreference = 'Stop'
$here = Split-Path -Parent $MyInvocation.MyCommand.Path
$proj = Join-Path $here '..\Source Code\PlayVault.csproj'
$stage = Join-Path $here 'Staging'
$iscc = 'C:\Program Files (x86)\Inno Setup 6\ISCC.exe'
if (-not (Test-Path -LiteralPath $iscc)) { throw "Inno Setup 6 was not found at $iscc" }

Write-Host "[DEBUG] publishing (self-contained, win-x64) to $stage"
if (Test-Path -LiteralPath $stage) { Remove-Item -LiteralPath $stage -Recurse -Force }
dotnet publish $proj -c Release -r win-x64 --self-contained true -o $stage --nologo -v q
if ($LASTEXITCODE -ne 0) { throw 'dotnet publish failed' }

Write-Host "[DEBUG] compiling the installer"
& $iscc (Join-Path $here 'PlayVault.iss')
if ($LASTEXITCODE -ne 0) { throw 'Inno Setup failed' }
$out = Join-Path $here 'Output\PlayVault Setup.exe'
Write-Host ("[DEBUG] done: {0} ({1:N1} MB)" -f $out, ((Get-Item -LiteralPath $out).Length / 1MB))
