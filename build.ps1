<#
.SYNOPSIS
  Reproducible build for BrowseDesk: restore, test, publish a self-contained win-x64 build, and create the
  installer and a portable zip.

.EXAMPLE
  ./build.ps1                      # test + publish + installer + zip
  ./build.ps1 -SkipTests           # publish + installer + zip
  ./build.ps1 -Version 0.1.3       # stamp a version (releases: GitDesk passes it, see .gitdesk/pipeline.json)
  ./build.ps1 -NoInstaller         # publish + zip only (artifacts/publish/win-x64)

  The installer is what BrowseDesk's automatic updates download and run (Services/Updater.cs), so its name
  (BrowseDesk-<version>-win-x64-setup.exe) must not change.
#>
param(
    [string]$Version = "0.1.0",
    [string]$Configuration = "Release",
    [switch]$SkipTests,
    [switch]$NoInstaller
)

$ErrorActionPreference = "Stop"
$root = $PSScriptRoot
$publish = Join-Path $root "artifacts\publish\win-x64"
$results = Join-Path $root "artifacts\test-results"

if (-not (Get-Command dotnet -ErrorAction SilentlyContinue)) {
    $default = "C:\Program Files\dotnet"
    if (Test-Path "$default\dotnet.exe") { $env:PATH = "$default;$env:PATH" } else { throw "The .NET 10 SDK is required: https://dotnet.microsoft.com/download/dotnet/10.0" }
}
$env:DOTNET_CLI_TELEMETRY_OPTOUT = "1"

Write-Host "== Restore" -ForegroundColor Cyan
dotnet restore "$root\BrowseDesk.slnx"
if ($LASTEXITCODE) { throw "restore failed" }

if (-not $SkipTests) {
    Write-Host "== Tests" -ForegroundColor Cyan
    foreach ($tests in "BrowseDesk.Tests", "BrowseDesk.Audio.Tests") {
        dotnet test "$root\tests\$tests\$tests.csproj" -c $Configuration --nologo `
            --logger "trx;LogFileName=$tests.trx" --logger "console;verbosity=normal" --results-directory $results
        if ($LASTEXITCODE) { throw "$tests failed" }
    }
}

Write-Host "== Publish self-contained win-x64 $Version" -ForegroundColor Cyan
if (Test-Path $publish) { Remove-Item $publish -Recurse -Force }
dotnet publish "$root\src\BrowseDesk.App\BrowseDesk.App.csproj" -c $Configuration -r win-x64 --self-contained true `
    -p:Version=$Version -p:PublishReadyToRun=true -p:DebugType=none -o $publish --nologo
if ($LASTEXITCODE) { throw "publish failed" }
if (-not (Test-Path (Join-Path $publish "BrowseDesk.exe"))) { throw "BrowseDesk.exe is missing from the publish output" }

$zip = Join-Path $root "artifacts\BrowseDesk-$Version-win-x64-portable.zip"
if (Test-Path $zip) { Remove-Item $zip -Force }
Compress-Archive -Path "$publish\*" -DestinationPath $zip -CompressionLevel Optimal
Write-Host "Portable zip: $zip ($([math]::Round((Get-Item $zip).Length / 1MB, 1)) MB)" -ForegroundColor Green

if (-not $NoInstaller) {
    $iscc = @("$env:LOCALAPPDATA\Programs\Inno Setup 6\ISCC.exe", "${env:ProgramFiles(x86)}\Inno Setup 6\ISCC.exe", "$env:ProgramFiles\Inno Setup 6\ISCC.exe") |
        Where-Object { Test-Path $_ } | Select-Object -First 1
    if (-not $iscc) { throw "Inno Setup 6 is required for the installer (winget install JRSoftware.InnoSetup), or use -NoInstaller." }
    Write-Host "== Installer" -ForegroundColor Cyan
    $installerOut = Join-Path $root "artifacts\installer"
    if (Test-Path $installerOut) { Remove-Item $installerOut -Recurse -Force }
    & $iscc "/Q" "/DAppVersion=$Version" "/DPublishDir=$publish" "$root\installer\BrowseDesk.iss"
    if ($LASTEXITCODE) { throw "installer build failed" }
    Get-ChildItem "$installerOut\*.exe" | ForEach-Object { Write-Host "Installer: $($_.FullName) ($([math]::Round($_.Length / 1MB, 1)) MB)" -ForegroundColor Green }
}

Write-Host "Portable build: $publish\BrowseDesk.exe" -ForegroundColor Green
