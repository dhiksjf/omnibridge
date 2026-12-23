<#
.SYNOPSIS
  Publish the OmniBridge desktop agent as a self-contained single-file Windows executable.

.DESCRIPTION
  Runs `dotnet publish` on desktop/src/OmniBridge.App for win-x64 with PublishSingleFile,
  self-contained runtime and compression. No Python or Node.js is required on the target machine.
  Outputs dist/OmniBridge.exe plus AI_INSTRUCTIONS.md and LICENSE copy.

.PARAMETER OutputDir
  Destination directory (default: <repo>/dist).

.PARAMETER Dotnet
  Path to dotnet.exe. Defaults to $env:DOTNET_EXE, then `dotnet` on PATH, then D:\TEST\dotnet-sdk\dotnet.exe.

.PARAMETER Configuration
  Build configuration (default: Release).
#>
param(
    [string]$Configuration = 'Release',
    [string]$Runtime = 'win-x64',
    [string]$OutputDir = '',
    [string]$Dotnet = ''
)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
if (-not $OutputDir) { $OutputDir = Join-Path $root 'dist' }
$OutputDir = [System.IO.Path]::GetFullPath($OutputDir)

if (-not $Dotnet) {
    if ($env:DOTNET_EXE) { $Dotnet = $env:DOTNET_EXE }
    else {
        $cmd = Get-Command dotnet -ErrorAction SilentlyContinue
        if ($cmd) { $Dotnet = $cmd.Source }
    }
}
if (-not $Dotnet -or -not (Test-Path $Dotnet)) {
    $fallback = 'D:\TEST\dotnet-sdk\dotnet.exe'
    if (Test-Path $fallback) { $Dotnet = $fallback } else { throw "dotnet SDK not found. Pass -Dotnet <path> or set DOTNET_EXE." }
}

$proj = Join-Path $root 'desktop\src\OmniBridge.App\OmniBridge.App.csproj'
New-Item -ItemType Directory -Force -Path $OutputDir | Out-Null

Write-Host "[build-desktop] publishing $proj ($Configuration / $Runtime) -> $OutputDir"
& $Dotnet publish $proj `
    -c $Configuration `
    -r $Runtime `
    --self-contained true `
    -o $OutputDir `
    -p:PublishSingleFile=true `
    -p:IncludeNativeLibrariesForSelfExtract=true `
    -p:EnableCompressionInSingleFile=true `
    -p:DebugType=embedded `
    -p:DebugSymbols=false `
    -p:GenerateDocumentationFile=false
if ($LASTEXITCODE -ne 0) { throw "dotnet publish failed with exit code $LASTEXITCODE" }

# Remove stray debug symbols if the SDK emitted any next to the single file.
Get-ChildItem -Path $OutputDir -Filter '*.pdb' -ErrorAction SilentlyContinue | Remove-Item -Force -ErrorAction SilentlyContinue

$exe = Join-Path $OutputDir 'OmniBridge.exe'
if (-not (Test-Path $exe)) { throw "OmniBridge.exe was not produced in $OutputDir" }

# Ship the AI instructions and license next to the exe.
$ai = Join-Path $root 'docs\AI_INSTRUCTIONS.md'
if (Test-Path $ai) { Copy-Item $ai (Join-Path $OutputDir 'AI_INSTRUCTIONS.md') -Force }
$license = Join-Path $root 'LICENSE'
if (Test-Path $license) { Copy-Item $license (Join-Path $OutputDir 'LICENSE') -Force }

$item = Get-Item $exe
$hash = (Get-FileHash $exe -Algorithm SHA256).Hash.ToLowerInvariant()
$version = (& $Dotnet --version 2>$null | Select-Object -First 1)
Write-Host ("[build-desktop] built {0}  {1:N0} bytes ({2:N1} MB)" -f $item.FullName, $item.Length, ($item.Length / 1MB))
Write-Host "[build-desktop] sha256 $hash"
if ($version) { Write-Host "[build-desktop] dotnet $version" }

[pscustomobject]@{ Path = $exe; Size = $item.Length; Sha256 = $hash } | ConvertTo-Json -Compress
