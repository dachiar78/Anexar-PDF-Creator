using System.Diagnostics;
using System.IO.Pipes;
using System.Threading.Channels;
using AnexarPdf.Agent.Ui;
using AnexarPdf.Core.Configuration;
using AnexarPdf.Core.Ipc;
using AnexarPdf.Core.Logging;
using AnexarPdf.Core.Pdf;
using AnexarPdf.Core.Settings;

namespace AnexarPdf.Agent;

public sealed class TrayApplicationContext : ApplicationContext
{
    private readonly RotatingFileLogger _logger;
    private readonly UserSettingsStore _settingsStore;
    private readonly PrintJobDialogHandler _dialogHandler;
    private readonly NotifyIcon _notifyIcon;
    private readonly Control _uiInvoker;
    private readonly CancellationTokenSource _shutdownCts = new();
    private readonly Channel<PrintJobNotification> _jobQueue = Channel.CreateUnbounded<PrintJobNotification>(
        new UnboundedChannelOptions { SingleReader = true, SingleWriter = false });

    private readonly Task _pipeClientTask;
    private readonly Task _jobConsumerTask;

    public TrayApplicationContext(
        RotatingFileLogger logger,
        UserSettingsStore settingsStore,
        PdfMergerService pdfMerger)
    {
        _logger = logger;
        _settingsStore = settingsStore;
        _dialogHandler = new PrintJobDialogHandler(logger, settingsStore, pdfMerger);

        // Control oculto creado en el hilo STA para serializar llamadas al hilo de interfaz
        _uiInvoker = new Control();
        _ = _uiInvoker.Handle;

        _notifyIcon = new NotifyIcon
        {
            Icon = SystemIcons.Application,
            Text = $"{AppConstants.ProductName} - Listo para imprimir",
            Visible = true,
            ContextMenuStrip = BuildContextMenu()
        };

        _pipeClientTask = Task.Run(() => RunPipeClientLoopAsync(_shutdownCts.Token));
        _jobConsumerTask = Task.Run(() => RunJobConsumerLoopAsync(_shutdownCts.Token));
    }

    private ContextMenuStrip BuildContextMenu()
    {
        var menu = new ContextMenuStrip();

        var headerItem = new ToolStripMenuItem($"{AppConstants.ProductName} (Activo)")
        {
            Enabled = false
        };

        var openLastDirItem = new ToolStripMenuItem("Abrir última carpeta usada", null, (_, _) =>
        {
            string dir = _settingsStore.GetInitialDirectory();
            OpenFolderInExplorer(dir);
        });

        var openLogsItem = new ToolStripMenuItem("Abrir carpeta de registros (Logs)", null, (_, _) =>
        {
            Directory.CreateDirectory(AppConstants.AgentLogsDirectory);
            OpenFolderInExplorer(AppConstants.AgentLogsDirectory);
        });

        var exitItem = new ToolStripMenuItem("Salir", null, (_, _) => ExitApplication());

        menu.Items.Add(headerItem);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(openLastDirItem);
        menu.Items.Add(openLogsItem);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(exitItem);

        return menu;
    }

    private async Task RunPipeClientLoopAsync(CancellationToken cancellationToken)
    {
        int backoffSeconds = 1;

        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                using var pipe = new NamedPipeClientStream(
                    serverName: ".",
                    pipeName: AppConstants.PipeName,
                    direction: PipeDirection.InOut,
                    options: PipeOptions.Asynchronous);

                await pipe.ConnectAsync(5000, cancellationToken);
                backoffSeconds = 1;

                var registration = new AgentRegistrationMessage(
                    SessionId: Process.GetCurrentProcess().SessionId,
                    UserName: Environment.UserName,
                    ProcessId: Environment.ProcessId);

                await PipeMessageFraming.WriteAsync(pipe, registration, cancellationToken);
                _logger.Info($"Conectado al servicio '{AppConstants.ServiceName}' via Named Pipe.");

                while (pipe.IsConnected && !cancellationToken.IsCancellationRequested)
                {
                    var notification = await PipeMessageFraming.ReadAsync<PrintJobNotification>(pipe, cancellationToken);
                    if (notification is null)
                    {
                        break;
                    }

                    if (!IsValidSpoolPdfPath(notification.TempPdfPath))
                    {
                        _logger.Warn($"Ruta de spool rechazada por validacion de seguridad: '{notification.TempPdfPath}'");
                        await PipeMessageFraming.WriteAsync(
                            pipe,
                            new JobAckMessage(notification.JobId, Accepted: false, "Ruta temporal invalida."),
                            cancellationToken);
                        continue;
                    }

                    // Confirmamos recepcion inmediata para no bloquear al servicio mientras el usuario interactua con el dialogo
                    await PipeMessageFraming.WriteAsync(
                        pipe,
                        new JobAckMessage(notification.JobId, Accepted: true),
                        cancellationToken);

                    await _jobQueue.Writer.WriteAsync(notification, cancellationToken);
                }
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (TimeoutException)
            {
                // El servicio puede estar iniciando; reintentamos con espera progresiva
            }
            catch (Exception ex)
            {
                _logger.Warn($"Conexion IPC interrumpida; reintentando en {backoffSeconds}s. Detalle: {ex.Message}");
            }

            try
            {
                await Task.Delay(TimeSpan.FromSeconds(backoffSeconds), cancellationToken);
                backoffSeconds = Math.Min(backoffSeconds * 2, 5);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    private async Task RunJobConsumerLoopAsync(CancellationToken cancellationToken)
    {
        try
        {
            await foreach (var job in _jobQueue.Reader.ReadAllAsync(cancellationToken))
            {
                var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

                _uiInvoker.BeginInvoke(() =>
                {
                    try
                    {
                        ProcessJobOnUiThread(job);
                        tcs.TrySetResult(true);
                    }
                    catch (Exception ex)
                    {
                        _logger.Error($"Error procesando trabajo {job.JobId} en hilo UI.", ex);
                        tcs.TrySetResult(false);
                    }
                });

                await tcs.Task;
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    private void ProcessJobOnUiThread(PrintJobNotification job)
    {
        try
        {
            if (!File.Exists(job.TempPdfPath))
            {
                _logger.Warn($"El archivo temporal del trabajo {job.JobId} ya no existe: '{job.TempPdfPath}'.");
                return;
            }

            JobProcessingOutcome outcome = _dialogHandler.HandleJob(job);

            if (outcome.Completed)
            {
                ShowBalloon(AppConstants.ProductName, outcome.Message, ToolTipIcon.Info);
            }
        }
        finally
        {
            TryDeleteSpoolFile(job.TempPdfPath);
        }
    }

    private static bool IsValidSpoolPdfPath(string? candidatePath)
    {
        if (string.IsNullOrWhiteSpace(candidatePath))
        {
            return false;
        }

        try
        {
            string fullCandidate = Path.GetFullPath(candidatePath);
            string fullSpoolRoot = Path.GetFullPath(AppConstants.SpoolDirectory)
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                + Path.DirectorySeparatorChar;

            return fullCandidate.StartsWith(fullSpoolRoot, StringComparison.OrdinalIgnoreCase)
                && fullCandidate.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase)
                && File.Exists(fullCandidate);
        }
        catch
        {
            return false;
        }
    }

    private void ShowBalloon(string title, string message, ToolTipIcon icon)
    {
        try
        {
            _notifyIcon.BalloonTipTitle = title;
            _notifyIcon.BalloonTipText = message;
            _notifyIcon.BalloonTipIcon = icon;
            _notifyIcon.ShowBalloonTip(4000);
        }
        catch
        {
        }
    }

    private void OpenFolderInExplorer(string directoryPath)
    {
        try
        {
            if (Directory.Exists(directoryPath))
            {
                var startInfo = new ProcessStartInfo
                {
                    FileName = "explorer.exe",
                    UseShellExecute = false
                };
                startInfo.ArgumentList.Add(directoryPath);
                Process.Start(startInfo);
            }
        }
        catch (Exception ex)
        {
            _logger.Warn($"No se pudo abrir la carpeta '{directoryPath}': {ex.Message}");
        }
    }

    private void TryDeleteSpoolFile(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (Exception ex)
        {
            _logger.Warn($"No se pudo limpiar el archivo temporal '{path}': {ex.Message}");
        }
    }

    private void ExitApplication()
    {
        _shutdownCts.Cancel();
        _jobQueue.Writer.TryComplete();
        _notifyIcon.Visible = false;
        ExitThread();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _shutdownCts.Cancel();
            _jobQueue.Writer.TryComplete();
            _notifyIcon.Visible = false;
            _notifyIcon.Dispose();
            _uiInvoker.Dispose();
            _shutdownCts.Dispose();
        }

        base.Dispose(disposing);
    }
}
