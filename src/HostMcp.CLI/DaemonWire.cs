using System.Buffers;
using System.Text.Json;

namespace HostMcp.CLI;

internal sealed record RemoteRequest(string Method, JsonElement[] Arguments);

internal sealed record RemoteResponse(bool Success, JsonElement? Result, string? Error);

internal static class DaemonWire
{
    public static JsonSerializerOptions JsonOptions { get; } = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        PropertyNameCaseInsensitive = true,
    };

    public static byte[] CreateRequestLine(string method, ReadOnlySpan<byte> argumentsJson)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(method);
        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WriteString("method", method);
            writer.WritePropertyName("arguments");
            writer.WriteRawValue(argumentsJson, skipInputValidation: false);
            writer.WriteEndObject();
        }

        var line = new byte[buffer.WrittenCount + 1];
        buffer.WrittenSpan.CopyTo(line);
        line[^1] = (byte)'\n';
        return line;
    }
}
