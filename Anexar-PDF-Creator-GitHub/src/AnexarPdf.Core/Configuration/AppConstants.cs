namespace AnexarPdf.Core.Configuration;

public static class AppConstants
{
    public const string ProductName = "Anexar PDF creator";
    public const string PrinterName = "Anexar PDF creator";
    public const string PrinterDriverName = "Microsoft Print To PDF";
    public const string PrinterPortName = "AnexarPDF_TCP_19100";
    public const string ServiceName = "AnexarPdfSpoolService";
    public const string AgentExecutableName = "AnexarPdf.Agent.exe";

    public const int TcpListenPort = 19100;
    public const string PipeName = "AnexarPdfCreator_Jobs";

    // Limite defensivo de 512 MB por trabajo para evitar agotamiento de disco
    public const long MaxPdfSizeBytes = 512L * 1024 * 1024;
    public const int MaxIpcFrameBytes = 1024 * 1024;

    public static string ProgramDataRoot => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
        "AnexarPdfCreator");

    public static string SpoolDirectory => Path.Combine(ProgramDataRoot, "Spool");
    public static string ServiceLogsDirectory => Path.Combine(ProgramDataRoot, "Logs");

    public static string UserDataRoot => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "AnexarPdfCreator");

    public static string AgentLogsDirectory => Path.Combine(UserDataRoot, "Logs");
    public static string UserSettingsFilePath => Path.Combine(UserDataRoot, "settings.json");

    public static string SanitizeFileName(string? rawName)
    {
        if (string.IsNullOrWhiteSpace(rawName))
        {
            return $"Documento_{DateTime.Now:yyyyMMdd_HHmmss}";
        }

        string cleaned = rawName.Trim();

        // Elimina extension .pdf redundante si la app origen ya la incluyo en el titulo
        if (cleaned.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase))
        {
            cleaned = cleaned[..^4];
        }

        char[] invalidChars = Path.GetInvalidFileNameChars();
        Span<char> buffer = cleaned.Length <= 120 ? stackalloc char[cleaned.Length] : new char[120];
        int length = Math.Min(cleaned.Length, 120);

        for (int i = 0; i < length; i++)
        {
            char c = cleaned[i];
            buffer[i] = Array.IndexOf(invalidChars, c) >= 0 || char.IsControl(c) ? '_' : c;
        }

        string result = new string(buffer[..length]).Trim().TrimEnd('.');
        if (string.IsNullOrWhiteSpace(result) || IsReservedWindowsDeviceName(result))
        {
            return $"Documento_{DateTime.Now:yyyyMMdd_HHmmss}";
        }

        return result;
    }

    private static bool IsReservedWindowsDeviceName(string name)
    {
        string upper = name.ToUpperInvariant();
        return upper is "CON" or "PRN" or "AUX" or "NUL"
            or "COM1" or "COM2" or "COM3" or "COM4" or "COM5" or "COM6" or "COM7" or "COM8" or "COM9"
            or "LPT1" or "LPT2" or "LPT3" or "LPT4" or "LPT5" or "LPT6" or "LPT7" or "LPT8" or "LPT9";
    }
}
