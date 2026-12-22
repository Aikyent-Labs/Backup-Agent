<#
.SYNOPSIS
  Builds the AikySpace Sync PC agent install tree and (if Inno Setup is installed) AikySpaceSyncSetup.exe.
  Only aikyspace-sync.exe is published - no backup worker, engines, watchdog, updater or tray.
.EXAMPLE
  .\scripts\package-sync-windows.ps1 -Version 1.0.0 -DefaultApiBase https://api.cloudorc.example/
#>
param(
    [Parameter(Mandatory = $true)][string]$Version,
    [string]$DefaultApiBase = "",
    [string]$DefaultPortalUrl = "",
    [string]$Iscc = "${env:ProgramFiles(x86)}\Inno Setup 6\ISCC.exe"
)
$ErrorActionPreference = "Stop"
$root = Split-Path -Parent $PSScriptRoot
$rid = "win-x64"
$out = Join-Path $root "dist\$rid\aikyspace-sync"
$bin = Join-Path $out "bin"

Remove-Item -Recurse -Force $out -ErrorAction SilentlyContinue
New-Item -ItemType Directory -Force $bin | Out-Null

Write-Host "--> publish CloudOrc.AikySpace.Sync"
dotnet publish "$root\src\CloudOrc.AikySpace.Sync\CloudOrc.AikySpace.Sync.csproj" -c Release -r $rid --self-contained true `
    -p:Version=$Version -p:PublishSingleFile=false -p:PublishTrimmed=false -p:DebugType=none -o $bin -nologo -v quiet
if ($LASTEXITCODE -ne 0) { throw "publish CloudOrc.AikySpace.Sync failed" }
Set-Content -Path (Join-Path $out "VERSION") -Value $Version -Encoding ascii

$numeric = ($Version -split '[-+]')[0]
if (Test-Path $Iscc) {
    Write-Host "--> AikySpaceSyncSetup.exe"
    & $Iscc "/DMyAppVersion=$Version" "/DNumericVersion=$numeric" "/DSourceDir=$out" `
        "/DDefaultApiBase=$DefaultApiBase" "/DDefaultPortalUrl=$DefaultPortalUrl" `
        (Join-Path $root "installer\windows\AikySpaceSyncSetup.iss")
    if ($LASTEXITCODE -ne 0) { throw "ISCC failed" }
} else {
    Write-Warning "Inno Setup not found ($Iscc): install tree only, in $out"
}
