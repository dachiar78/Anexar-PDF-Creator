using AnexarPdf.Core.Configuration;
using AnexarPdf.Core.Ipc;
using AnexarPdf.Core.Logging;
using AnexarPdf.Core.Pdf;
using AnexarPdf.Core.Settings;

namespace AnexarPdf.Agent.Ui;

public sealed record JobProcessingOutcome(bool Completed, bool Cancelled, string Message);

public sealed class PrintJobDialogHandler
{
    private enum ExistingFileAction
    {
        Append,
        Overwrite,
        Cancel
    }

    private enum ErrorRecoveryAction
    {
        Retry,
        SaveAsNew,
        Cancel
    }

    private readonly RotatingFileLogger _logger;
    private readonly UserSettingsStore _settingsStore;
    private readonly PdfMergerService _pdfMerger;

    public PrintJobDialogHandler(
        RotatingFileLogger logger,
        UserSettingsStore settingsStore,
        PdfMergerService pdfMerger)
    {
        _logger = logger;
        _settingsStore = settingsStore;
        _pdfMerger = pdfMerger;
    }

    public JobProcessingOutcome HandleJob(PrintJobNotification job)
    {
        using var owner = CreateTopMostOwnerForm();
        owner.Show();
        owner.Activate();

        string currentSuggestedName = job.SuggestedFileName;
        string? activeTargetPath = null;
        ExistingFileAction? pendingAction = null;

        while (true)
        {
            if (activeTargetPath is null)
            {
                string? chosenPath = ShowSavePdfDialog(owner, currentSuggestedName, job.PageCount);
                if (chosenPath is null)
                {
                    _logger.Info($"Trabajo {job.JobId} cancelado por el usuario en el cuadro de guardado.");
                    return new JobProcessingOutcome(false, true, "Operacion cancelada por el usuario.");
                }

                activeTargetPath = EnsurePdfExtension(chosenPath);

                string? selectedDirectory = Path.GetDirectoryName(activeTargetPath);
                if (!string.IsNullOrWhiteSpace(selectedDirectory))
                {
                    _settingsStore.SaveLastUsedDirectory(selectedDirectory);
                }

                if (File.Exists(activeTargetPath))
                {
                    var decision = ShowExistingFileDialog(owner, activeTargetPath, job.PageCount);
                    if (decision == ExistingFileAction.Cancel)
                    {
                        _logger.Info($"Trabajo {job.JobId} cancelado al detectar archivo existente '{activeTargetPath}'.");
                        return new JobProcessingOutcome(false, true, "Operacion cancelada por el usuario.");
                    }

                    pendingAction = decision;
                }
                else
                {
                    pendingAction = null;
                }
            }

            PdfOperationResult result = ExecutePdfOperation(job.TempPdfPath, activeTargetPath, pendingAction);

            if (result.Success)
            {
                return new JobProcessingOutcome(true, false, result.UserMessage);
            }

            // Ante archivo bloqueado, PDF protegido con contrasena o falta de permisos,
            // se preserva el documento recien impreso y se ofrecen opciones claras de recuperacion.
            var recovery = ShowErrorRecoveryDialog(owner, activeTargetPath, result);

            switch (recovery)
            {
                case ErrorRecoveryAction.Retry:
                    continue;

                case ErrorRecoveryAction.SaveAsNew:
                    currentSuggestedName = $"{Path.GetFileNameWithoutExtension(activeTargetPath)}_copia";
                    activeTargetPath = null;
                    pendingAction = null;
                    continue;

                case ErrorRecoveryAction.Cancel:
                default:
                    _logger.Warn($"Trabajo {job.JobId} cancelado tras error ({result.ErrorKind}) sobre '{activeTargetPath}'.");
                    return new JobProcessingOutcome(false, true, "Impresion descartada tras error de escritura.");
            }
        }
    }

    private PdfOperationResult ExecutePdfOperation(
        string incomingPdfPath,
        string targetPdfPath,
        ExistingFileAction? existingAction)
    {
        return existingAction switch
        {
            ExistingFileAction.Append => _pdfMerger.AppendToExistingAtomic(targetPdfPath, incomingPdfPath),
            ExistingFileAction.Overwrite => _pdfMerger.OverwriteAtomic(incomingPdfPath, targetPdfPath),
            _ => _pdfMerger.SaveAsNewAtomic(incomingPdfPath, targetPdfPath)
        };
    }

    private string? ShowSavePdfDialog(IWin32Window owner, string suggestedFileName, int pageCount)
    {
        using var dialog = new SaveFileDialog
        {
            Title = $"{AppConstants.ProductName} - Seleccionar o crear PDF ({pageCount} pág.)",
            Filter = "Archivos PDF (*.pdf)|*.pdf",
            DefaultExt = "pdf",
            AddExtension = true,
            // Desactivamos el aviso nativo de sobrescritura para presentar nuestro dialogo de Anexar / Sobrescribir / Cancelar
            OverwritePrompt = false,
            CheckPathExists = true,
            RestoreDirectory = false,
            InitialDirectory = _settingsStore.GetInitialDirectory(),
            FileName = $"{suggestedFileName}.pdf"
        };

        return dialog.ShowDialog(owner) == DialogResult.OK ? dialog.FileName : null;
    }

    private static ExistingFileAction ShowExistingFileDialog(
        IWin32Window owner,
        string targetPdfPath,
        int incomingPages)
    {
        string fileName = Path.GetFileName(targetPdfPath);

        var appendButton = new TaskDialogCommandLinkButton(
            text: "Anexar al final (predeterminado)",
            descriptionText: $"Agrega las {incomingPages} página(s) nuevas al final de \"{fileName}\" sin abrir el documento.");

        var overwriteButton = new TaskDialogCommandLinkButton(
            text: "Sobrescribir archivo",
            descriptionText: $"Reemplaza por completo el contenido actual de \"{fileName}\".");

        var cancelButton = new TaskDialogCommandLinkButton(
            text: "Cancelar",
            descriptionText: "No modifica el archivo existente y descarta este trabajo de impresión.");

        var page = new TaskDialogPage
        {
            Caption = AppConstants.ProductName,
            Heading = "El archivo PDF ya existe",
            Text = $"Ubicación: {targetPdfPath}\n\nSeleccione cómo desea guardar el documento impreso:",
            Icon = TaskDialogIcon.Information,
            AllowCancel = true,
            DefaultButton = appendButton,
            Buttons = { appendButton, overwriteButton, cancelButton }
        };

        TaskDialogButton selected = TaskDialog.ShowDialog(owner, page);

        if (selected == appendButton)
        {
            return ExistingFileAction.Append;
        }

        if (selected == overwriteButton)
        {
            return ExistingFileAction.Overwrite;
        }

        return ExistingFileAction.Cancel;
    }

    private static ErrorRecoveryAction ShowErrorRecoveryDialog(
        IWin32Window owner,
        string targetPdfPath,
        PdfOperationResult errorResult)
    {
        string heading = errorResult.ErrorKind switch
        {
            PdfOperationErrorKind.FileLocked => "El archivo PDF está en uso por otro programa",
            PdfOperationErrorKind.PasswordProtected => "El archivo PDF está protegido con contraseña",
            PdfOperationErrorKind.AccessDenied => "Sin permisos de escritura en el archivo o carpeta",
            PdfOperationErrorKind.CorruptedOrUnsupportedPdf => "No se pudo leer el PDF existente",
            _ => "No se pudo completar el guardado del PDF"
        };

        var retryButton = new TaskDialogCommandLinkButton(
            text: "Reintentar",
            descriptionText: errorResult.ErrorKind == PdfOperationErrorKind.FileLocked
                ? "Cierre el PDF en el visor o navegador que lo tenga abierto y haga clic aquí para intentarlo de nuevo."
                : "Volver a intentar la operación sobre el mismo archivo.");

        var saveAsNewButton = new TaskDialogCommandLinkButton(
            text: "Guardar como nuevo archivo",
            descriptionText: "Conserva las páginas recién impresas y permite elegir otro nombre o carpeta.");

        var cancelButton = new TaskDialogCommandLinkButton(
            text: "Cancelar",
            descriptionText: "Descarta el documento recién impreso sin alterar el archivo existente.");

        var page = new TaskDialogPage
        {
            Caption = AppConstants.ProductName,
            Heading = heading,
            Text = $"{errorResult.UserMessage}\n\nArchivo destino: {targetPdfPath}\n\nSu documento recién impreso sigue protegido; elija cómo continuar:",
            Icon = TaskDialogIcon.Warning,
            AllowCancel = true,
            DefaultButton = errorResult.ErrorKind == PdfOperationErrorKind.PasswordProtected
                ? saveAsNewButton
                : retryButton,
            Buttons = { retryButton, saveAsNewButton, cancelButton }
        };

        TaskDialogButton selected = TaskDialog.ShowDialog(owner, page);

        if (selected == retryButton)
        {
            return ErrorRecoveryAction.Retry;
        }

        if (selected == saveAsNewButton)
        {
            return ErrorRecoveryAction.SaveAsNew;
        }

        return ErrorRecoveryAction.Cancel;
    }

    private static string EnsurePdfExtension(string path)
    {
        return path.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase)
            ? path
            : $"{path}.pdf";
    }

    private static Form CreateTopMostOwnerForm()
    {
        return new Form
        {
            ShowInTaskbar = false,
            TopMost = true,
            Opacity = 0,
            FormBorderStyle = FormBorderStyle.None,
            StartPosition = FormStartPosition.CenterScreen,
            Size = new Size(1, 1)
        };
    }
}
