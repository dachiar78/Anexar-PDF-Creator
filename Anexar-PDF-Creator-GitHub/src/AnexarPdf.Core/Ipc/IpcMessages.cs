using System.Buffers.Binary;
using System.Text;
using System.Text.Json;
using AnexarPdf.Core.Configuration;

namespace AnexarPdf.Core.Ipc;

public sealed record AgentRegistrationMessage(
    int SessionId,
    string UserName,
    int ProcessId);

public sealed record PrintJobNotification(
    string JobId,
    string TempPdfPath,
    string SuggestedFileName,
    string? SubmittedByUser,
    int PageCount,
    DateTime CreatedUtc);

public sealed record JobAckMessage(
    string JobId,
    bool Accepted,
    string? ErrorMessage = null);

public static class PipeMessageFraming
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    public static async Task WriteAsync<T>(Stream stream, T payload, CancellationToken cancellationToken)
    {
        byte[] jsonBytes = JsonSerializer.SerializeToUtf8Bytes(payload, JsonOptions);
        if (jsonBytes.Length > AppConstants.MaxIpcFrameBytes)
        {
            throw new InvalidOperationException("El mensaje IPC excede el tamano maximo permitido.");
        }

        byte[] lengthPrefix = new byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(lengthPrefix, jsonBytes.Length);

        await stream.WriteAsync(lengthPrefix, cancellationToken);
        await stream.WriteAsync(jsonBytes, cancellationToken);
        await stream.FlushAsync(cancellationToken);
    }

    public static async Task<T?> ReadAsync<T>(Stream stream, CancellationToken cancellationToken)
    {
        byte[] lengthPrefix = new byte[4];
        bool headerRead = await ReadExactAsync(stream, lengthPrefix, cancellationToken);
        if (!headerRead)
        {
            return default;
        }

        int payloadLength = BinaryPrimitives.ReadInt32LittleEndian(lengthPrefix);
        if (payloadLength <= 0 || payloadLength > AppConstants.MaxIpcFrameBytes)
        {
            throw new InvalidDataException($"Tamano de trama IPC invalido: {payloadLength}");
        }

        byte[] payloadBytes = new byte[payloadLength];
        bool bodyRead = await ReadExactAsync(stream, payloadBytes, cancellationToken);
        if (!bodyRead)
        {
            return default;
        }

        return JsonSerializer.Deserialize<T>(payloadBytes, JsonOptions);
    }

    private static async Task<bool> ReadExactAsync(Stream stream, byte[] buffer, CancellationToken cancellationToken)
    {
        int totalRead = 0;
        while (totalRead < buffer.Length)
        {
            int bytesRead = await stream.ReadAsync(
                buffer.AsMemory(totalRead, buffer.Length - totalRead),
                cancellationToken);

            if (bytesRead == 0)
            {
                return false;
            }

            totalRead += bytesRead;
        }

        return true;
    }
}
