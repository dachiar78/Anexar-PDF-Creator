using AnexarPdf.Core.Logging;
using PdfSharp.Pdf;
using PdfSharp.Pdf.IO;

namespace AnexarPdf.Core.Pdf;

public enum PdfOperationErrorKind
{
    None = 0,
    FileLocked = 1,
    PasswordProtected = 2,
    AccessDenied = 3,
    CorruptedOrUnsupportedPdf = 4,
    IoFailure = 5
}

public sealed record PdfOperationResult(
    bool Success,
    PdfOperationErrorKind ErrorKind,
    string UserMessage,
    int TotalPages = 0)
{
    public static PdfOperationResult Ok(int totalPages, string message) =>
        new(true, PdfOperationErrorKind.None, message, totalPages);

    public static PdfOperationResult Fail(PdfOperationErrorKind kind, string message) =>
        new(false, kind, message, 0);
}

public sealed class PdfMergerService
{
    private const int ErrorSharingViolation = unchecked((int)0x80070020);
    private const int ErrorLockViolation = unchecked((int)0x80070021);

    private readonly RotatingFileLogger _logger;

    public PdfMergerService(RotatingFileLogger logger)
    {
        _logger = logger;
    }

    public (int PageCount, string? Title) InspectIncomingPdf(string pdfPath)
    {
        using var document = PdfReader.Open(pdfPath, PdfDocumentOpenMode.Import);
        string? title = string.IsNullOrWhiteSpace(document.Info.Title) ? null : document.Info.Title.Trim();
        return (document.PageCount, title);
    }

    public PdfOperationResult SaveAsNewAtomic(string incomingPdfPath, string targetPdfPath)
    {
        return WriteSingleAtomic(incomingPdfPath, targetPdfPath, allowOverwrite: false);
    }

    public PdfOperationResult OverwriteAtomic(string incomingPdfPath, string targetPdfPath)
    {
        return WriteSingleAtomic(incomingPdfPath, targetPdfPath, allowOverwrite: true);
    }

    public PdfOperationResult AppendToExistingAtomic(string existingPdfPath, string incomingPdfPath)
    {
        string? tempMergedPath = null;
        string? backupPath = null;

        try
        {
            string normalizedExisting = Path.GetFullPath(existingPdfPath);
            string normalizedIncoming = Path.GetFullPath(incomingPdfPath);

            if (string.Equals(normalizedExisting, normalizedIncoming, StringComparison.OrdinalIgnoreCase))
            {
                return PdfOperationResult.Fail(
                    PdfOperationErrorKind.IoFailure,
                    "El archivo destino no puede coincidir con el archivo temporal de impresion.");
            }

            if (!File.Exists(normalizedExisting))
            {
                return WriteSingleAtomic(normalizedIncoming, normalizedExisting, allowOverwrite: false);
            }

            // 1. Validar bloqueo exclusivo y permisos antes de invertir CPU en la fusion
            var probeResult = ProbeWritableAndUnlocked(normalizedExisting);
            if (!probeResult.Success)
            {
                return probeResult;
            }

            string targetDirectory = Path.GetDirectoryName(normalizedExisting)
                ?? throw new InvalidOperationException("No se pudo resolver la carpeta destino.");

            // 2. Abrir ambos documentos y detectar archivos cifrados o con contrasena
            bool passwordRequested = false;
            PdfDocument? existingDoc = null;
            try
            {
                existingDoc = PdfReader.Open(
                    normalizedExisting,
                    PdfDocumentOpenMode.Import,
                    args =>
                    {
                        passwordRequested = true;
                        args.Abort = true;
                    });
            }
            catch (PdfReaderException ex)
            {
                if (passwordRequested || IsEncryptionException(ex))
                {
                    _logger.Warn($"PDF protegido con contrasena o cifrado: {normalizedExisting}");
                    return PdfOperationResult.Fail(
                        PdfOperationErrorKind.PasswordProtected,
                        "El archivo PDF seleccionado esta protegido con contrasena o restringido contra modificaciones.");
                }

                _logger.Error($"PDF destino corrupto o no compatible: {normalizedExisting}", ex);
                return PdfOperationResult.Fail(
                    PdfOperationErrorKind.CorruptedOrUnsupportedPdf,
                    "El archivo PDF existente esta danado o utiliza un formato interno no compatible para anexado.");
            }

            if (passwordRequested || existingDoc is null)
            {
                return PdfOperationResult.Fail(
                    PdfOperationErrorKind.PasswordProtected,
                    "El archivo PDF seleccionado esta protegido con contrasena.");
            }

            int expectedTotalPages;
            using (existingDoc)
            using (var incomingDoc = PdfReader.Open(normalizedIncoming, PdfDocumentOpenMode.Import))
            {
                if (existingDoc.PageCount <= 0 || incomingDoc.PageCount <= 0)
                {
                    return PdfOperationResult.Fail(
                        PdfOperationErrorKind.CorruptedOrUnsupportedPdf,
                        "Uno de los documentos PDF no contiene paginas validas.");
                }

                expectedTotalPages = existingDoc.PageCount + incomingDoc.PageCount;

                // Archivo temporal en la MISMA carpeta/volumen NTFS para garantizar atomicidad en File.Replace
                tempMergedPath = Path.Combine(
                    targetDirectory,
                    $".{Path.GetFileName(normalizedExisting)}.{Guid.NewGuid():N}.tmp");

                using (var outputDoc = new PdfDocument())
                {
                    CopyMetadata(existingDoc, outputDoc);

                    for (int i = 0; i < existingDoc.PageCount; i++)
                    {
                        outputDoc.AddPage(existingDoc.Pages[i]);
                    }

                    for (int i = 0; i < incomingDoc.PageCount; i++)
                    {
                        outputDoc.AddPage(incomingDoc.Pages[i]);
                    }

                    outputDoc.Save(tempMergedPath);
                }
            }

            // 3. Verificacion estricta de integridad antes de tocar el archivo original
            ValidatePdfIntegrity(tempMergedPath, expectedTotalPages);

            // 4. Reemplazo atomico preservando respaldo transitorio del original
            backupPath = Path.Combine(
                targetDirectory,
                $".{Path.GetFileName(normalizedExisting)}.{Guid.NewGuid():N}.bak");

            File.Replace(tempMergedPath, normalizedExisting, backupPath, ignoreMetadataErrors: true);
            tempMergedPath = null; // Ya promovido al archivo final

            TryDeleteFile(backupPath);
            backupPath = null;

            _logger.Info($"Anexado completado: '{normalizedExisting}' ahora contiene {expectedTotalPages} paginas.");
            return PdfOperationResult.Ok(
                expectedTotalPages,
                $"Se anexaron las paginas correctamente. Total del documento: {expectedTotalPages} paginas.");
        }
        catch (UnauthorizedAccessException ex)
        {
            _logger.Warn($"Sin permisos de escritura al anexar '{existingPdfPath}': {ex.Message}");
            return PdfOperationResult.Fail(
                PdfOperationErrorKind.AccessDenied,
                "No tienes permisos de escritura sobre el archivo o la carpeta seleccionada (o el archivo es de solo lectura).");
        }
        catch (IOException ex) when (IsFileLockException(ex))
        {
            _logger.Warn($"Archivo bloqueado por otro proceso '{existingPdfPath}': {ex.Message}");
            return PdfOperationResult.Fail(
                PdfOperationErrorKind.FileLocked,
                "El archivo PDF esta abierto o bloqueado por otro programa. Cierralo para continuar.");
        }
        catch (Exception ex)
        {
            _logger.Error($"Error inesperado al anexar en '{existingPdfPath}'.", ex);
            return PdfOperationResult.Fail(
                PdfOperationErrorKind.IoFailure,
                $"No se pudo completar el anexado del PDF: {ex.Message}");
        }
        finally
        {
            if (tempMergedPath is not null)
            {
                TryDeleteFile(tempMergedPath);
            }
        }
    }

    private PdfOperationResult WriteSingleAtomic(string incomingPdfPath, string targetPdfPath, bool allowOverwrite)
    {
        string? tempPath = null;
        string? backupPath = null;

        try
        {
            string normalizedTarget = Path.GetFullPath(targetPdfPath);
            string targetDirectory = Path.GetDirectoryName(normalizedTarget)
                ?? throw new InvalidOperationException("No se pudo resolver la carpeta destino.");

            Directory.CreateDirectory(targetDirectory);

            if (allowOverwrite && File.Exists(normalizedTarget))
            {
                var probe = ProbeWritableAndUnlocked(normalizedTarget);
                if (!probe.Success)
                {
                    return probe;
                }
            }

            (int incomingPages, _) = InspectIncomingPdf(incomingPdfPath);
            if (incomingPages <= 0)
            {
                return PdfOperationResult.Fail(
                    PdfOperationErrorKind.CorruptedOrUnsupportedPdf,
                    "El documento impreso no contiene paginas validas.");
            }

            tempPath = Path.Combine(
                targetDirectory,
                $".{Path.GetFileName(normalizedTarget)}.{Guid.NewGuid():N}.tmp");

            File.Copy(incomingPdfPath, tempPath, overwrite: true);
            ValidatePdfIntegrity(tempPath, incomingPages);

            if (allowOverwrite && File.Exists(normalizedTarget))
            {
                backupPath = Path.Combine(
                    targetDirectory,
                    $".{Path.GetFileName(normalizedTarget)}.{Guid.NewGuid():N}.bak");

                File.Replace(tempPath, normalizedTarget, backupPath, ignoreMetadataErrors: true);
                tempPath = null;
                TryDeleteFile(backupPath);
            }
            else
            {
                File.Move(tempPath, normalizedTarget, overwrite: false);
                tempPath = null;
            }

            _logger.Info($"PDF guardado correctamente en '{normalizedTarget}' ({incomingPages} paginas).");
            return PdfOperationResult.Ok(
                incomingPages,
                $"Archivo guardado correctamente ({incomingPages} paginas).");
        }
        catch (UnauthorizedAccessException ex)
        {
            _logger.Warn($"Sin permisos de escritura en '{targetPdfPath}': {ex.Message}");
            return PdfOperationResult.Fail(
                PdfOperationErrorKind.AccessDenied,
                "No tienes permisos de escritura en la ubicacion seleccionada o el archivo es de solo lectura.");
        }
        catch (IOException ex) when (IsFileLockException(ex))
        {
            _logger.Warn($"Archivo bloqueado '{targetPdfPath}': {ex.Message}");
            return PdfOperationResult.Fail(
                PdfOperationErrorKind.FileLocked,
                "El archivo destino esta abierto o bloqueado por otro programa.");
        }
        catch (Exception ex)
        {
            _logger.Error($"Error al guardar '{targetPdfPath}'.", ex);
            return PdfOperationResult.Fail(
                PdfOperationErrorKind.IoFailure,
                $"No se pudo guardar el archivo PDF: {ex.Message}");
        }
        finally
        {
            if (tempPath is not null)
            {
                TryDeleteFile(tempPath);
            }
        }
    }

    private PdfOperationResult ProbeWritableAndUnlocked(string filePath)
    {
        try
        {
            FileAttributes attributes = File.GetAttributes(filePath);
            if ((attributes & FileAttributes.ReadOnly) != 0)
            {
                return PdfOperationResult.Fail(
                    PdfOperationErrorKind.AccessDenied,
                    "El archivo PDF destino tiene el atributo de solo lectura activado.");
            }

            using var stream = new FileStream(
                filePath,
                FileMode.Open,
                FileAccess.ReadWrite,
                FileShare.None);

            return PdfOperationResult.Ok(0, string.Empty);
        }
        catch (UnauthorizedAccessException)
        {
            return PdfOperationResult.Fail(
                PdfOperationErrorKind.AccessDenied,
                "No tienes permisos de escritura sobre el archivo PDF seleccionado.");
        }
        catch (IOException ex) when (IsFileLockException(ex))
        {
            return PdfOperationResult.Fail(
                PdfOperationErrorKind.FileLocked,
                "El archivo PDF esta abierto o bloqueado por otro programa. Cierralo antes de anexar.");
        }
        catch (Exception ex)
        {
            return PdfOperationResult.Fail(
                PdfOperationErrorKind.IoFailure,
                $"No fue posible acceder al archivo destino: {ex.Message}");
        }
    }

    private static void ValidatePdfIntegrity(string pdfPath, int expectedPages)
    {
        var info = new FileInfo(pdfPath);
        if (!info.Exists || info.Length < 100)
        {
            throw new InvalidDataException("El archivo PDF generado esta vacio o incompleto.");
        }

        byte[] header = new byte[5];
        using (var fs = new FileStream(pdfPath, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            if (fs.Read(header, 0, 5) != 5 ||
                header[0] != '%' || header[1] != 'P' || header[2] != 'D' || header[3] != 'F' || header[4] != '-')
            {
                throw new InvalidDataException("El archivo generado no contiene una cabecera PDF valida.");
            }
        }

        using var verificationDoc = PdfReader.Open(pdfPath, PdfDocumentOpenMode.Import);
        if (verificationDoc.PageCount != expectedPages)
        {
            throw new InvalidDataException(
                $"Validacion fallida: se esperaban {expectedPages} paginas y se leyeron {verificationDoc.PageCount}.");
        }
    }

    private static void CopyMetadata(PdfDocument source, PdfDocument destination)
    {
        if (!string.IsNullOrWhiteSpace(source.Info.Title))
            destination.Info.Title = source.Info.Title;
        if (!string.IsNullOrWhiteSpace(source.Info.Author))
            destination.Info.Author = source.Info.Author;
        if (!string.IsNullOrWhiteSpace(source.Info.Subject))
            destination.Info.Subject = source.Info.Subject;
        if (!string.IsNullOrWhiteSpace(source.Info.Keywords))
            destination.Info.Keywords = source.Info.Keywords;
    }

    private static bool IsFileLockException(IOException ex) =>
        ex.HResult == ErrorSharingViolation || ex.HResult == ErrorLockViolation;

    private static bool IsEncryptionException(Exception ex)
    {
        string msg = ex.Message;
        return msg.Contains("password", StringComparison.OrdinalIgnoreCase)
            || msg.Contains("encrypt", StringComparison.OrdinalIgnoreCase)
            || msg.Contains("security handler", StringComparison.OrdinalIgnoreCase)
            || msg.Contains("protected", StringComparison.OrdinalIgnoreCase);
    }

    private static void TryDeleteFile(string path)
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
            // Limpieza best-effort
        }
    }
}
