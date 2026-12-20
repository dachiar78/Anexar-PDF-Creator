# Anexar PDF Creator (Windows 10/11)

Impresora virtual local y gratuita para Windows 10/11 (x64) que permite **crear un PDF nuevo o anexar páginas al final de un PDF existente directamente desde el cuadro de Imprimir**, sin abrir el archivo destino, sin suscripciones y 100% offline.

Ideal para flujos de oficina donde combinas documentos de **Word, Excel, páginas web o cualquier aplicación con opción de impresión** en un solo expediente PDF.

> 📺 **Video paso a paso en YouTube:** [Creé una Impresora PDF con Gemini Neon: Anexa sin Abrir](https://youtu.be/ZCBgyaf-rjl)

---

## Características principales

- **Anexado directo desde Imprimir:** Elige un PDF existente y selecciona **Anexar al final (predeterminado)**, **Sobrescribir** o **Cancelar**.
- **100% local y privado:** Funciona sin conexión a internet; tus documentos nunca salen de tu equipo.
- **Arquitectura nativa de Windows:** Aprovecha el driver nativo *Microsoft Print To PDF* con un puerto TCP loopback (`127.0.0.1:19100`), un servicio de captura (`AnexarPdf.Service`) y un agente en la bandeja del sistema (`AnexarPdf.Agent`).
- **Fusión atómica y segura:** Valida la integridad del PDF resultante antes de reemplazar el original y detecta archivos bloqueados o protegidos con contraseña sin perder el documento recién impreso.
- **Desinstalación limpia:** Elimina impresora, puerto, servicio, agente e inicio automático sin dejar residuos.

---

## Descarga e instalación rápida (sin compilar)

1. Ve a la sección [**Releases**](https://github.com/dachiar78/Anexar-PDF-Creator/releases) de este repositorio.
2. Descarga el instalador `AnexarPdfCreator-Setup-1.0.0-x64.exe`.
3. Ejecútalo como administrador y sigue el asistente.

> **Nota sobre Windows Defender SmartScreen:**  
> Al ser un proyecto gratuito y de código abierto sin certificado comercial de firma de código (*Code Signing*), Windows puede mostrar el aviso *"Windows protegió su PC"*. Haz clic en **Más información → Ejecutar de todas formas**, o compila el instalador tú mismo desde el código fuente siguiendo los pasos de abajo.

---

## Compilar desde el código fuente

### Requisitos previos (gratuitos)
- Windows 10 / Windows 11 (64 bits)
- [.NET 8 SDK](https://dotnet.microsoft.com/download/dotnet/8.0) (`>= 8.0.100`)
- [Inno Setup 6](https://jrsoftware.org/isinfo.php)

Puedes instalar ambos desde **PowerShell como administrador** con `winget`:

```powershell
winget install Microsoft.DotNet.SDK.8 JRSoftware.InnoSetup
```

### Generar el instalador `.exe`

Cierra y vuelve a abrir PowerShell para actualizar las variables de entorno, luego ejecuta desde la raíz del repositorio:

```powershell
Set-ExecutionPolicy -Scope Process -ExecutionPolicy Bypass
.\scripts\build-installer.ps1
```

El instalador final quedará generado en `dist\AnexarPdfCreator-Setup-1.0.0-x64.exe`.

---

## Estructura del proyecto

```text
├── installer/
│   └── AnexarPdfCreator.iss          # Script de empaquetado Inno Setup 6
├── scripts/
│   ├── build-installer.ps1           # Compilacion self-contained y empaquetado
│   ├── install-printer.ps1           # Registro de servicio, puerto e impresora
│   └── uninstall-printer.ps1         # Desinstalacion completa sin residuos
├── src/
│   ├── AnexarPdf.Core/               # Constantes, IPC, configuracion y fusion atomica (PDFsharp)
│   ├── AnexarPdf.Service/            # Servicio Windows receptor (127.0.0.1:19100 + Named Pipe)
│   └── AnexarPdf.Agent/              # Agente de bandeja y dialogos nativos de usuario
└── AnexarPdfCreator.sln
```

---

## Desinstalación

Desinstala **Anexar PDF creator** normalmente desde **Configuración → Aplicaciones** o **Panel de control**. El desinstalador ejecuta automáticamente `uninstall-printer.ps1 -PurgeData` para limpiar la impresora virtual, el puerto TCP/IP, el servicio de Windows y los datos temporales.

---

## Licencia

Distribuido bajo licencia **MIT**. Consulta el archivo `LICENSE` para más información.
