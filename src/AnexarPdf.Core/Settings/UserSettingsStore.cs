using System.Text.Json;
using AnexarPdf.Core.Configuration;
using AnexarPdf.Core.Logging;

namespace AnexarPdf.Core.Settings;

public sealed class UserSettings
{
    public string? LastUsedDirectory { get; set; }
}

public sealed class UserSettingsStore
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true
    };

    private readonly RotatingFileLogger _logger;

    public UserSettingsStore(RotatingFileLogger logger)
    {
        _logger = logger;
    }

    public string GetInitialDirectory()
    {
        try
        {
            if (File.Exists(AppConstants.UserSettingsFilePath))
            {
                string json = File.ReadAllText(AppConstants.UserSettingsFilePath);
                var settings = JsonSerializer.Deserialize<UserSettings>(json, JsonOptions);
                if (!string.IsNullOrWhiteSpace(settings?.LastUsedDirectory)
                    && Directory.Exists(settings.LastUsedDirectory))
                {
                    return settings.LastUsedDirectory;
                }
            }
        }
        catch (Exception ex)
        {
            _logger.Warn($"No se pudo leer la configuracion de usuario; se usara Documentos. Detalle: {ex.Message}");
        }

        return Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
    }

    public void SaveLastUsedDirectory(string directoryPath)
    {
        if (string.IsNullOrWhiteSpace(directoryPath) || !Directory.Exists(directoryPath))
        {
            return;
        }

        try
        {
            Directory.CreateDirectory(AppConstants.UserDataRoot);
            var settings = new UserSettings { LastUsedDirectory = directoryPath };
            string tempPath = Path.Combine(
                AppConstants.UserDataRoot,
                $"settings.{Guid.NewGuid():N}.tmp");

            File.WriteAllText(tempPath, JsonSerializer.Serialize(settings, JsonOptions));
            File.Move(tempPath, AppConstants.UserSettingsFilePath, overwrite: true);
        }
        catch (Exception ex)
        {
            _logger.Warn($"No se pudo guardar la ultima carpeta utilizada: {ex.Message}");
        }
    }
}
