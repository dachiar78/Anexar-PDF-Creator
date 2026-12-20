[CmdletBinding()]
param(
    [string]$Version = "1.0.0"
)

Set-StrictMode -Version Latest
$ErrorActionPreference = "Stop"

$RepoRoot = (Resolve-Path (Join-Path $PSScriptRoot "..")).Path
$PublishDir = Join-Path $RepoRoot "publish\win-x64"
$DistDir = Join-Path $RepoRoot "dist"
$IssFile = Join-Path $RepoRoot "installer\AnexarPdfCreator.iss"

Write-Host "=== 1. Validando herramientas requeridas ==="
$dotnetVersion = (& dotnet --version).Trim()
if ($LASTEXITCODE -ne 0 -or [Version]($dotnetVersion.Split('-')[0]) -lt [Version]"8.0.100") {
    throw "Se requiere .NET 8 SDK >= 8.0.100. Version detectada: $dotnetVersion"
}
Write-Host "dotnet SDK detectado: $dotnetVersion"

$isccCandidates = @(
    "${env:ProgramFiles(x86)}\Inno Setup 6\ISCC.exe",
    "${env:ProgramFiles}\Inno Setup 6\ISCC.exe",
    "$env:LOCALAPPDATA\Programs\Inno Setup 6\ISCC.exe"
)
$isccPath = $isccCandidates | Where-Object { Test-Path -LiteralPath $_ } | Select-Object -First 1
if (-not $isccPath) {
    $cmd = Get-Command "ISCC.exe" -ErrorAction SilentlyContinue
    if ($cmd) { $isccPath = $cmd.Source }
}
if (-not $isccPath) {
    throw "No se encontro Inno Setup 6 (ISCC.exe). Instalalo desde https://jrsoftware.org/isinfo.php"
}
Write-Host "Inno Setup Compiler detectado: $isccPath"

Write-Host "=== 2. Limpiando artefactos previos ==="
if (Test-Path -LiteralPath $PublishDir) { Remove-Item -LiteralPath $PublishDir -Recurse -Force }
if (Test-Path -LiteralPath $DistDir) { Remove-Item -LiteralPath $DistDir -Recurse -Force }
New-Item -ItemType Directory -Path $PublishDir -Force | Out-Null
New-Item -ItemType Directory -Path $DistDir -Force | Out-Null

# EnableCompressionInSingleFile=false permite que LZMA2 SolidCompression de Inno Setup
# deduplice el runtime .NET 8 compartido entre Service y Agent, reduciendo el instalador final.
$commonPublishArgs = @(
    "-c", "Release",
    "-r", "win-x64",
    "--self-contained", "true",
    "-p:PublishSingleFile=true",
    "-p:IncludeNativeLibrariesForSelfExtract=true",
    "-p:EnableCompressionInSingleFile=false",
    "-p:DebugType=None",
    "-p:DebugSymbols=false",
    "-p:Version=$Version"
)

Write-Host "=== 3. Publicando AnexarPdf.Service (win-x64 self-contained) ==="
& dotnet publish (Join-Path $RepoRoot "src\AnexarPdf.Service\AnexarPdf.Service.csproj") @commonPublishArgs -o $PublishDir
if ($LASTEXITCODE -ne 0) { throw "Fallo la compilacion de AnexarPdf.Service." }

Write-Host "=== 4. Publicando AnexarPdf.Agent (win-x64 self-contained) ==="
& dotnet publish (Join-Path $RepoRoot "src\AnexarPdf.Agent\AnexarPdf.Agent.csproj") @commonPublishArgs -o $PublishDir
if ($LASTEXITCODE -ne 0) { throw "Fallo la compilacion de AnexarPdf.Agent." }

Write-Host "=== 5. Empaquetando instalador .exe con Inno Setup ==="
& $isccPath "/DAppVersion=$Version" "/DPublishDir=$PublishDir" "/DRepoRoot=$RepoRoot" "/DOutputDir=$DistDir" $IssFile
if ($LASTEXITCODE -ne 0) { throw "Fallo el empaquetado con ISCC.exe." }

$outputExe = Get-ChildItem -Path $DistDir -Filter "*.exe" | Select-Object -First 1
Write-Host "=== Compilacion finalizada ==="
Write-Host "Instalador generado: $($outputExe.FullName)"
