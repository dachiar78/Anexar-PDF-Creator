using System.Text;

namespace AnexarPdf.Core.Logging;

public sealed class RotatingFileLogger
{
    private readonly string _logDirectory;
    private readonly string _baseFileName;
    private readonly long _maxFileSizeBytes;
    private readonly int _maxRetainedFiles;
    private readonly object _syncLock = new();

    public RotatingFileLogger(
        string logDirectory,
        string baseFileName,
        long maxFileSizeBytes = 5 * 1024 * 1024,
        int maxRetainedFiles = 5)
    {
        _logDirectory = logDirectory;
        _baseFileName = baseFileName;
        _maxFileSizeBytes = maxFileSizeBytes;
        _maxRetainedFiles = Math.Max(1, maxRetainedFiles);
    }

    public string CurrentLogPath => Path.Combine(_logDirectory, $"{_baseFileName}.log");

    public void Info(string message) => Write("INFO", message, null);

    public void Warn(string message) => Write("WARN", message, null);

    public void Error(string message, Exception? exception = null) => Write("ERROR", message, exception);

    private void Write(string level, string message, Exception? exception)
    {
        try
        {
            lock (_syncLock)
            {
                Directory.CreateDirectory(_logDirectory);
                RotateIfNeeded();

                var sb = new StringBuilder(256);
                sb.Append('[')
                  .Append(DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff"))
                  .Append("] [")
                  .Append(level)
                  .Append("] [PID:")
                  .Append(Environment.ProcessId)
                  .Append("] ")
                  .AppendLine(message);

                if (exception is not null)
                {
                    sb.Append("    Exception: ")
                      .Append(exception.GetType().FullName)
                      .Append(": ")
                      .AppendLine(exception.Message);

                    if (!string.IsNullOrWhiteSpace(exception.StackTrace))
                    {
                        sb.AppendLine(exception.StackTrace);
                    }
                }

                File.AppendAllText(CurrentLogPath, sb.ToString(), Encoding.UTF8);
            }
        }
        catch
        {
            // El logging nunca debe interrumpir el flujo critico de impresion.
        }
    }

    private void RotateIfNeeded()
    {
        if (!File.Exists(CurrentLogPath))
        {
            return;
        }

        var fileInfo = new FileInfo(CurrentLogPath);
        if (fileInfo.Length < _maxFileSizeBytes)
        {
            return;
        }

        string oldestPath = Path.Combine(_logDirectory, $"{_baseFileName}.{_maxRetainedFiles}.log");
        if (File.Exists(oldestPath))
        {
            File.Delete(oldestPath);
        }

        for (int i = _maxRetainedFiles - 1; i >= 1; i--)
        {
            string source = Path.Combine(_logDirectory, $"{_baseFileName}.{i}.log");
            string destination = Path.Combine(_logDirectory, $"{_baseFileName}.{i + 1}.log");
            if (File.Exists(source))
            {
                File.Move(source, destination, overwrite: true);
            }
        }

        string firstRotated = Path.Combine(_logDirectory, $"{_baseFileName}.1.log");
        File.Move(CurrentLogPath, firstRotated, overwrite: true);
    }
}
