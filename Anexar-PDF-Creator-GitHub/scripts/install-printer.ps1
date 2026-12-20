#Requires -RunAsAdministrator
[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)]
    [string]$InstallDir
)

Set-StrictMode -Version Latest
$ErrorActionPreference = "Stop"

$PrinterName = "Anexar PDF creator"
$DriverName = "Microsoft Print To PDF"
$PortName = "AnexarPDF_TCP_19100"
$PortHost = "127.0.0.1"
$PortNumber = 19100
$ServiceName = "AnexarPdfSpoolService"
$ServiceDisplayName = "Anexar PDF creator - Servicio de Captura"
$ServiceExe = Join-Path $InstallDir "AnexarPdf.Service.exe"

if (-not (Test-Path -LiteralPath $ServiceExe)) {
    throw "No se encontro el ejecutable del servicio en: $ServiceExe"
}

Write-Host "[1/5] Verificando servicio Windows Print Spooler..."
$spooler = Get-Service -Name "Spooler" -ErrorAction Stop
if ($spooler.Status -ne "Running") {
    Start-Service -Name "Spooler"
    $spooler.WaitForStatus("Running", [TimeSpan]::FromSeconds(15))
}

Write-Host "[2/5] Verificando driver nativo '$DriverName'..."
$driver = Get-PrinterDriver -Name $DriverName -ErrorAction SilentlyContinue
if (-not $driver) {
    Write-Host "Habilitando caracteristica opcional nativa Printing-PrintToPDFServices-Features..."
    Enable-WindowsOptionalFeature -Online -FeatureName "Printing-PrintToPDFServices-Features" -NoRestart -ErrorAction Stop | Out-Null
    Start-Sleep -Seconds 3
    $driver = Get-PrinterDriver -Name $DriverName -ErrorAction SilentlyContinue
    if (-not $driver) {
        throw "No se encontro el driver '$DriverName' tras habilitar la caracteristica de Windows."
    }
}

Write-Host "[3/5] Instalando o actualizando servicio '$ServiceName'..."
$existingService = Get-Service -Name $ServiceName -ErrorAction SilentlyContinue
if ($existingService) {
    if ($existingService.Status -ne "Stopped") {
        Stop-Service -Name $ServiceName -Force -ErrorAction SilentlyContinue
        $existingService.WaitForStatus("Stopped", [TimeSpan]::FromSeconds(15))
    }
    & sc.exe delete $ServiceName | Out-Null
    Start-Sleep -Seconds 2
}

$binPathArg = "`"$ServiceExe`""
$createResult = & sc.exe create $ServiceName binPath= $binPathArg start= auto DisplayName= "`"$ServiceDisplayName`""
if ($LASTEXITCODE -ne 0) {
    throw "Error al crear el servicio Windows ($LASTEXITCODE): $createResult"
}

& sc.exe description $ServiceName "Recibe trabajos de la impresora virtual Anexar PDF creator en 127.0.0.1:19100 y los entrega a la sesion del usuario." | Out-Null
& sc.exe failure $ServiceName reset= 86400 actions= restart/5000/restart/10000/restart/30000 | Out-Null

Start-Service -Name $ServiceName
(Get-Service -Name $ServiceName).WaitForStatus("Running", [TimeSpan]::FromSeconds(15))

Write-Host "[4/5] Configurando puerto Standard TCP/IP '$PortName' ($PortHost`:$PortNumber RAW, SNMP desactivado)..."
$existingPort = Get-PrinterPort -Name $PortName -ErrorAction SilentlyContinue
if (-not $existingPort) {
    Add-PrinterPort -Name $PortName -PrinterHostAddress $PortHost -PortNumber $PortNumber
}

$portRegPath = "HKLM:\SYSTEM\CurrentControlSet\Control\Print\Monitors\Standard TCP/IP Port\Ports\$PortName"
if (Test-Path -LiteralPath $portRegPath) {
    Set-ItemProperty -Path $portRegPath -Name "Protocol" -Type DWord -Value 1
    Set-ItemProperty -Path $portRegPath -Name "PortNumber" -Type DWord -Value $PortNumber
    Set-ItemProperty -Path $portRegPath -Name "SNMP Enabled" -Type DWord -Value 0
    Set-ItemProperty -Path $portRegPath -Name "HostName" -Type String -Value $PortHost
    Set-ItemProperty -Path $portRegPath -Name "IPAddress" -Type String -Value $PortHost
}

Write-Host "[5/5] Registrando impresora virtual '$PrinterName'..."
$existingPrinter = Get-Printer -Name $PrinterName -ErrorAction SilentlyContinue
if ($existingPrinter) {
    Get-PrintJob -PrinterName $PrinterName -ErrorAction SilentlyContinue | Remove-PrintJob -ErrorAction SilentlyContinue
    Remove-Printer -Name $PrinterName -ErrorAction Stop
    Start-Sleep -Seconds 1
}

Add-Printer -Name $PrinterName -DriverName $DriverName -PortName $PortName
Set-Printer -Name $PrinterName -Comment "Impresora virtual local para crear y anexar documentos PDF sin abrir el archivo destino."

Write-Host "Instalacion de impresora virtual completada correctamente."
