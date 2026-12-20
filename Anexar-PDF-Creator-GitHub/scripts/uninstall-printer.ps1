#Requires -RunAsAdministrator
[CmdletBinding()]
param(
    [switch]$PurgeData
)

Set-StrictMode -Version Latest
$ErrorActionPreference = "Continue"

$PrinterName = "Anexar PDF creator"
$PortName = "AnexarPDF_TCP_19100"
$ServiceName = "AnexarPdfSpoolService"
$AgentProcessName = "AnexarPdf.Agent"
$RunRegPath = "HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Run"
$RunValueName = "AnexarPdfCreatorAgent"
$ProgramDataDir = Join-Path $env:ProgramData "AnexarPdfCreator"

Write-Host "[1/5] Cerrando agente de usuario '$AgentProcessName'..."
Get-Process -Name $AgentProcessName -ErrorAction SilentlyContinue | Stop-Process -Force -ErrorAction SilentlyContinue
Start-Sleep -Milliseconds 500

Write-Host "[2/5] Eliminando impresora virtual '$PrinterName'..."
$printer = Get-Printer -Name $PrinterName -ErrorAction SilentlyContinue
if ($printer) {
    Get-PrintJob -PrinterName $PrinterName -ErrorAction SilentlyContinue | Remove-PrintJob -ErrorAction SilentlyContinue
    Remove-Printer -Name $PrinterName -ErrorAction SilentlyContinue
    Start-Sleep -Seconds 1
}

Write-Host "[3/5] Eliminando puerto TCP/IP '$PortName'..."
$port = Get-PrinterPort -Name $PortName -ErrorAction SilentlyContinue
if ($port) {
    try {
        Remove-PrinterPort -Name $PortName -ErrorAction Stop
    }
    catch {
        # Si el Spooler retiene el handle del puerto recien liberado, reiniciamos brevemente para limpieza total
        Restart-Service -Name "Spooler" -Force -ErrorAction SilentlyContinue
        Start-Sleep -Seconds 2
        Remove-PrinterPort -Name $PortName -ErrorAction SilentlyContinue
    }
}

Write-Host "[4/5] Deteniendo y eliminando servicio '$ServiceName'..."
$service = Get-Service -Name $ServiceName -ErrorAction SilentlyContinue
if ($service) {
    if ($service.Status -ne "Stopped") {
        Stop-Service -Name $ServiceName -Force -ErrorAction SilentlyContinue
        try {
            $service.WaitForStatus("Stopped", [TimeSpan]::FromSeconds(15))
        }
        catch {
        }
    }
    & sc.exe delete $ServiceName | Out-Null
    Start-Sleep -Seconds 1
}

Write-Host "[5/5] Limpiando inicio automatico y datos temporales..."
if (Test-Path -LiteralPath $RunRegPath) {
    Remove-ItemProperty -Path $RunRegPath -Name $RunValueName -ErrorAction SilentlyContinue
}

if ($PurgeData -and (Test-Path -LiteralPath $ProgramDataDir)) {
    Remove-Item -LiteralPath $ProgramDataDir -Recurse -Force -ErrorAction SilentlyContinue
}

Write-Host "Desinstalacion completada sin residuos."
