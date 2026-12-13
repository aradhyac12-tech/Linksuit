# Builds a self-contained LinkSuite.Service.exe. Installs the .NET 8 SDK for this user if it is missing.
$ErrorActionPreference = "Stop"
Set-Location $PSScriptRoot
function Step($text) { Write-Host "`n=== $text ===" -ForegroundColor Cyan }
Step "1/5 Checking .NET 8 SDK"
[Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::Tls12

function Test-Sdk8($exe) {
  try { return [bool]((& $exe --list-sdks) -match '^8\.') } catch { return $false }
}

$localDir = Join-Path $env:LOCALAPPDATA "Microsoft\dotnet"
$dotnet = @("dotnet", "$env:ProgramFiles\dotnet\dotnet.exe", "$localDir\dotnet.exe") |
  Where-Object { Test-Sdk8 $_ } | Select-Object -First 1

if (-not $dotnet) {
  Write-Host ".NET 8 SDK not found. Downloading and installing it (needs internet, a few minutes)..."
  $installer = Join-Path $env:TEMP "dotnet-install.ps1"
  Invoke-WebRequest "https://dot.net/v1/dotnet-install.ps1" -OutFile $installer -UseBasicParsing
  & $installer -Channel 8.0 -InstallDir $localDir
  $dotnet = "$localDir\dotnet.exe"
  if (-not (Test-Sdk8 $dotnet)) { throw ".NET 8 SDK install failed. Check your internet connection and run again." }
}
$env:DOTNET_ROOT = Split-Path (Get-Command $dotnet).Source

Step "2/5 Closing LinkSuite and deleting old build files"
# Remove leftovers from earlier builds (close a running LinkSuite first so its files are not locked).
Get-Process LinkSuite.Service -ErrorAction SilentlyContinue | Stop-Process -Force
Start-Sleep -Seconds 1
foreach ($old in "bin", "obj", "publish") { if (Test-Path $old) { Remove-Item $old -Recurse -Force } }

Step "3/5 Downloading packages and building"
& $dotnet publish -c Release -r win-x64 --self-contained true `
  -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true `
  --source https://api.nuget.org/v3/index.json -o .\publish
if ($LASTEXITCODE -ne 0) { throw "Build failed. Copy the errors above and send them for fixing." }

Step "4/5 Installing"
$installDir = Join-Path $env:LOCALAPPDATA "Programs\LinkSuite"
if (Test-Path $installDir) { Remove-Item $installDir -Recurse -Force }
New-Item $installDir -ItemType Directory -Force | Out-Null
Copy-Item .\publish\* $installDir -Recurse
foreach ($old in "bin", "obj", "publish") { if (Test-Path $old) { Remove-Item $old -Recurse -Force } }

Step "5/5 Starting LinkSuite"
$exe = Join-Path $installDir "LinkSuite.Service.exe"
Start-Process $exe
Write-Host "`nDone. Installed at $exe"
Write-Host "LinkSuite is in the tray near the clock. Pairing and settings are kept."
