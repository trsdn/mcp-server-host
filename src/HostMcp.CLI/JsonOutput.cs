using System.Buffers;
using System.Text;
using System.Text.Json;

namespace HostMcp.CLI;

/// <summary>
/// Shared output formatting for the managed CLI and the NativeAOT fast client.
/// </summary>
internal static class JsonOutput
{
    public static string WithoutNulls(JsonElement element, string? preserveNullsIn = null)
    {
        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            Write(writer, element, preserveNullsIn);
        }

        return Encoding.UTF8.GetString(buffer.WrittenSpan);
    }

    public static string WithoutNulls(string json)
    {
        using var document = JsonDocument.Parse(json);
        return WithoutNulls(document.RootElement);
    }

    public static int WriteBatchError(TextWriter output, string? message)
    {
        // Preserve Spectre's stdout and exit code without its terminal-width-dependent line wrapping.
        output.WriteLine($"Error: {message}");
        return -1;
    }

    /// <summary>Joins <c>--step</c> texts and the items of a steps JSON array into one compact JSON array.</summary>
    /// <exception cref="ArgumentException">The steps JSON is not a JSON array.</exception>
    public static string CombineSteps(IReadOnlyList<string> steps, string? stepsJson)
    {
        ArgumentNullException.ThrowIfNull(steps);
        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartArray();
            foreach (var step in steps)
            {
                writer.WriteStringValue(step);
            }

            if (stepsJson is not null)
            {
                JsonDocument document;
                try
                {
                    document = JsonDocument.Parse(stepsJson);
                }
                catch (JsonException ex)
                {
                    throw new ArgumentException("--steps-json must contain a JSON array of steps.", nameof(stepsJson), ex);
                }

                using (document)
                {
                    if (document.RootElement.ValueKind != JsonValueKind.Array)
                    {
                        throw new ArgumentException("--steps-json must contain a JSON array of steps.", nameof(stepsJson));
                    }

                    foreach (var item in document.RootElement.EnumerateArray())
                    {
                        item.WriteTo(writer);
                    }
                }
            }

            writer.WriteEndArray();
        }

        return Encoding.UTF8.GetString(buffer.WrittenSpan);
    }

    private static void Write(Utf8JsonWriter writer, JsonElement element, string? preserveNullsIn)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                writer.WriteStartObject();
                foreach (var property in element.EnumerateObject())
                {
                    if (property.Value.ValueKind == JsonValueKind.Null)
                    {
                        continue;
                    }

                    writer.WritePropertyName(property.Name);
                    if (preserveNullsIn is not null && property.NameEquals(preserveNullsIn))
                    {
                        property.Value.WriteTo(writer);
                    }
                    else
                    {
                        Write(writer, property.Value, preserveNullsIn);
                    }
                }

                writer.WriteEndObject();
                break;
            case JsonValueKind.Array:
                writer.WriteStartArray();
                foreach (var item in element.EnumerateArray())
                {
                    Write(writer, item, preserveNullsIn);
                }

                writer.WriteEndArray();
                break;
            case JsonValueKind.String:
                writer.WriteStringValue(element.GetString());
                break;
            case JsonValueKind.Number:
                writer.WriteRawValue(element.GetRawText(), skipInputValidation: true);
                break;
            case JsonValueKind.True:
                writer.WriteBooleanValue(true);
                break;
            case JsonValueKind.False:
                writer.WriteBooleanValue(false);
                break;
            default:
                writer.WriteNullValue();
                break;
        }
    }
}
