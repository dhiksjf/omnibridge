<#
.SYNOPSIS
  Compile the OmniBridge per-user installer (OmniBridge-Setup-<version>.exe) with Inno Setup.

.DESCRIPTION
  Expects dist/OmniBridge.exe (run scripts/build-desktop.ps1 first) and an Inno Setup 6+ compiler (ISCC.exe).
  ISCC lookup order: -Iscc parameter, $env:ISCC_EXE, E:\omb-tools\innosetup\ISCC.exe,
  %LOCALAPPDATA%\Programs\Inno Setup 6\ISCC.exe, %ProgramFiles(x86)%\Inno Setup 6\ISCC.exe, PATH.

.PARAMETER Iscc
  Path to ISCC.exe.
#>
param(
    [string]$Version = '',
    [string]$DistDir = '',
    [string]$Iscc = ''
)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
if (-not $Version) {
    $vfile = Join-Path $root 'VERSION'
    $Version = if (Test-Path $vfile) { (Get-Content $vfile -Raw).Trim() } else { '1.0.0' }
}
if (-not $DistDir) { $DistDir = Join-Path $root 'dist' }
$DistDir = [System.IO.Path]::GetFullPath($DistDir)
$iss = Join-Path $root 'desktop\installer\OmniBridge.iss'

$exe = Join-Path $DistDir 'OmniBridge.exe'
if (-not (Test-Path $exe)) { throw "Missing $exe - run scripts/build-desktop.ps1 first." }

if (-not $Iscc) {
    $candidates = @()
    if ($env:ISCC_EXE) { $candidates += $env:ISCC_EXE }
    $candidates += 'E:\omb-tools\innosetup\ISCC.exe'
    $candidates += (Join-Path $env:LOCALAPPDATA 'Programs\Inno Setup 6\ISCC.exe')
    $candidates += (Join-Path ${env:ProgramFiles(x86)} 'Inno Setup 6\ISCC.exe')
    $candidates += (Join-Path $env:ProgramFiles 'Inno Setup 6\ISCC.exe')
    foreach ($c in $candidates) {
        if ($c -and (Test-Path $c)) { $Iscc = $c; break }
    }
    if (-not $Iscc) {
        $cmd = Get-Command ISCC.exe -ErrorAction SilentlyContinue
        if ($cmd) { $Iscc = $cmd.Source }
    }
}
if (-not $Iscc -or -not (Test-Path $Iscc)) { throw "ISCC.exe not found. Install Inno Setup 6 or pass -Iscc <path>." }

# Inno Setup resolves relative paths against the .iss directory, so forward-slash absolute paths are
# passed through preprocessor defines to keep the script deterministic from any working directory.
$srcForInno = $DistDir.Replace('\', '/')
$outForInno = $DistDir.Replace('\', '/')

Write-Host "[build-installer] ISCC: $Iscc"
Write-Host "[build-installer] version $Version, source $DistDir"
& $Iscc "/DAppVersion=$Version" "/DSourceDir=$srcForInno" "/DOutputDir=$outForInno" $iss
if ($LASTEXITCODE -ne 0) { throw "ISCC failed with exit code $LASTEXITCODE" }

$setup = Join-Path $DistDir ("OmniBridge-Setup-{0}.exe" -f $Version)
if (-not (Test-Path $setup)) { throw "Installer was not produced: $setup" }
$item = Get-Item $setup
$hash = (Get-FileHash $setup -Algorithm SHA256).Hash.ToLowerInvariant()
Write-Host ("[build-installer] built {0}  {1:N0} bytes ({2:N1} MB)" -f $item.FullName, $item.Length, ($item.Length / 1MB))
Write-Host "[build-installer] sha256 $hash"

[pscustomobject]@{ Path = $setup; Size = $item.Length; Sha256 = $hash } | ConvertTo-Json -Compress
