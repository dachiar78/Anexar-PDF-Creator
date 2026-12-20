using System.Net;
using System.Net.Sockets;
using System.Security.AccessControl;
using System.Security.Principal;
using AnexarPdf.Core.Configuration;
using AnexarPdf.Core.Ipc;
using AnexarPdf.Core.Logging;
using AnexarPdf.Core.Pdf;
using AnexarPdf.Service.Ipc;
using AnexarPdf.Service.Spooler;

namespace AnexarPdf.Service.Workers;

public sealed class TcpPrintListenerWorker : BackgroundService
{
    private readonly RotatingFileLogger _logger;
    private readonly PdfMergerService _pdfMerger;
    private readonly SpoolerMetadataReader _metadataReader;
    private readonly JobPipeBroker _pipeBroker;

    public TcpPrintListenerWorker(
        RotatingFileLogger logger,
        PdfMergerService pdfMerger,
        SpoolerMetadataReader metadataReader,
        JobPipeBroker pipeBroker)
    {
        _logger = logger;
        _pdfMerger = pdfMerger;
        _metadataReader = metadataReader;
        _pipeBroker = pipeBroker;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        EnsureDirectoriesAndPermissions();

        // Inicia servidor Named Pipe en paralelo al receptor TCP RAW
        Task pipeTask = _pipeBroker.RunPipeAcceptLoopAsync(stoppingToken);

        var listener = new TcpListener(IPAddress.Loopback, AppConstants.TcpListenPort);
        listener.Start();
        _logger.Info($"Servicio iniciado. Escuchando trabajos de impresion en 127.0.0.1:{AppConstants.TcpListenPort}");

        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                TcpClient client = await listener.AcceptTcpClientAsync(stoppingToken);
                _ = Task.Run(() => ProcessIncomingPrintJobAsync(client, stoppingToken), stoppingToken);
            }
        }
        catch (OperationCanceledException)
        {
            _logger.Info("Detencion ordenada del servicio de escucha TCP.");
        }
        catch (Exception ex)
        {
            _logger.Error("Error critico en el receptor TCP de impresion.", ex);
            throw;
        }
        finally
        {
            listener.Stop();
            await pipeTask;
        }
    }

    private async Task ProcessIncomingPrintJobAsync(TcpClient client, CancellationToken cancellationToken)
    {
        string jobId = Guid.NewGuid().ToString("N");
        string receivingPath = Path.Combine(AppConstants.SpoolDirectory, $"{jobId}.receiving");
        string finalSpoolPdfPath = Path.Combine(AppConstants.SpoolDirectory, $"{jobId}.pdf");
        bool dispatched = false;

        using (client)
        {
            try
            {
                // Capturar metadatos del Spooler mientras el trabajo sigue activo
                var metadata = _metadataReader.TryGetActiveJobMetadata();

                await using NetworkStream networkStream = client.GetStream();
                long totalBytes = 0;
                byte[] buffer = new byte[65536];
                byte[] headerBytes = new byte[5];
                int headerCaptured = 0;

                await using (var fileStream = new FileStream(
                    receivingPath,
                    FileMode.CreateNew,
                    FileAccess.Write,
                    FileShare.None,
                    bufferSize: 65536,
                    useAsync: true))
                {
                    while (true)
                    {
                        using var readTimeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                        readTimeoutCts.CancelAfter(TimeSpan.FromSeconds(120));

                        int bytesRead = await networkStream.ReadAsync(buffer, readTimeoutCts.Token);
                        if (bytesRead == 0)
                        {
                            break;
                        }

                        totalBytes += bytesRead;
                        if (totalBytes > AppConstants.MaxPdfSizeBytes)
                        {
                            throw new InvalidDataException($"El trabajo {jobId} excede el limite de 512 MB.");
                        }

                        if (headerCaptured < 5)
                        {
                            int toCopy = Math.Min(5 - headerCaptured, bytesRead);
                            Buffer.BlockCopy(buffer, 0, headerBytes, headerCaptured, toCopy);
                            headerCaptured += toCopy;
                        }

                        await fileStream.WriteAsync(buffer.AsMemory(0, bytesRead), cancellationToken);
                    }

                    await fileStream.FlushAsync(cancellationToken);
                }

                if (totalBytes < 100 || !IsPdfHeader(headerBytes, headerCaptured))
                {
                    _logger.Warn($"Conexion TCP {jobId} descartada: no contiene un stream PDF valido ({totalBytes} bytes).");
                    TryDelete(receivingPath);
                    return;
                }

                File.Move(receivingPath, finalSpoolPdfPath, overwrite: true);

                (int pageCount, string? pdfTitle) = _pdfMerger.InspectIncomingPdf(finalSpoolPdfPath);
                string suggestedName = AppConstants.SanitizeFileName(
                    !string.IsNullOrWhiteSpace(metadata.DocumentName) ? metadata.DocumentName : pdfTitle);

                var notification = new PrintJobNotification(
                    JobId: jobId,
                    TempPdfPath: finalSpoolPdfPath,
                    SuggestedFileName: suggestedName,
                    SubmittedByUser: metadata.UserName,
                    PageCount: pageCount,
                    CreatedUtc: DateTime.UtcNow);

                _logger.Info($"Trabajo recibido: JobId={jobId}, Bytes={totalBytes}, Paginas={pageCount}, Sugerido='{suggestedName}'.");
                await _pipeBroker.DispatchJobAsync(notification, cancellationToken);
                dispatched = true;
            }
            catch (Exception ex)
            {
                _logger.Error($"Error procesando trabajo de impresion {jobId}.", ex);
                TryDelete(receivingPath);
                if (!dispatched)
                {
                    TryDelete(finalSpoolPdfPath);
                }
            }
        }
    }

    private void EnsureDirectoriesAndPermissions()
    {
        Directory.CreateDirectory(AppConstants.ServiceLogsDirectory);
        var spoolDir = Directory.CreateDirectory(AppConstants.SpoolDirectory);

        try
        {
            // Permite que usuarios autenticados (no administradores) lean y borren el PDF temporal tras guardarlo
            DirectorySecurity security = spoolDir.GetAccessControl();
            var rule = new FileSystemAccessRule(
                new SecurityIdentifier(WellKnownSidType.AuthenticatedUserSid, null),
                FileSystemRights.Modify,
                InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
                PropagationFlags.None,
                AccessControlType.Allow);

            security.AddAccessRule(rule);
            spoolDir.SetAccessControl(security);
        }
        catch (Exception ex)
        {
            _logger.Warn($"No se pudieron ajustar ACLs en la carpeta Spool: {ex.Message}");
        }
    }

    private static bool IsPdfHeader(byte[] header, int length) =>
        length >= 5
        && header[0] == '%'
        && header[1] == 'P'
        && header[2] == 'D'
        && header[3] == 'F'
        && header[4] == '-';

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch
        {
        }
    }
}
