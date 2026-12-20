using System.Diagnostics;
using AnexarPdf.Core.Configuration;
using AnexarPdf.Core.Logging;
using AnexarPdf.Core.Pdf;
using AnexarPdf.Core.Settings;

namespace AnexarPdf.Agent;

internal static class Program
{
    private const string SingleInstanceMutexName = @"Local\AnexarPdfCreator_Agent_SingleInstance";

    [STAThread]
    private static void Main()
    {
        using var instanceMutex = new Mutex(
            initiallyOwned: true,
            name: SingleInstanceMutexName,
            out bool createdNew);

        if (!createdNew)
        {
            // Ya existe una instancia activa del agente en la sesion actual del usuario.
            return;
        }

        Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);
        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);

        var logger = new RotatingFileLogger(AppConstants.AgentLogsDirectory, "agent");
        var settingsStore = new UserSettingsStore(logger);
        var pdfMerger = new PdfMergerService(logger);

        Application.ThreadException += (_, e) =>
            logger.Error("Excepcion no controlada en el hilo de interfaz.", e.Exception);

        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
            logger.Error("Excepcion fatal no controlada en el dominio del agente.", e.ExceptionObject as Exception);

        logger.Info($"Agente iniciado. Usuario='{Environment.UserName}', Sesion={Process.GetCurrentProcess().SessionId}, PID={Environment.ProcessId}.");

        using var context = new TrayApplicationContext(logger, settingsStore, pdfMerger);
        Application.Run(context);
    }
}
