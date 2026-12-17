using System.Buffers;
using System.Globalization;
using System.Text.Json;

namespace HostMcp.CLI.Native;

internal sealed record NativeRoutedCommand(
    string Command,
    string Method,
    byte[] ArgumentsJson,
    bool Json,
    string? ProviderOverride,
    bool? StdinBatchStopOnError = null);

internal static class NativeCommandRouter
{
    private enum ValueKind
    {
        Null,
        String,
        Number,
        Boolean,
        Double,
        Raw,
    }

    private readonly record struct Value(ValueKind Kind, string? Text = null, int Number = 0, bool Boolean = false, double Real = 0)
    {
        public static Value Null => new(ValueKind.Null);

        public static Value String(string? value) => value is null
            ? Null
            : new Value(ValueKind.String, Text: value);

        public static Value NumberValue(int value) => new(ValueKind.Number, Number: value);

        public static Value BooleanValue(bool value) => new(ValueKind.Boolean, Boolean: value);

        public static Value DoubleValue(double value) => new(ValueKind.Double, Real: value);

        public static Value RawJson(string json) => new(ValueKind.Raw, Text: json);

        public void Write(Utf8JsonWriter writer)
        {
            switch (Kind)
            {
                case ValueKind.Null:
                    writer.WriteNullValue();
                    break;
                case ValueKind.String:
                    writer.WriteStringValue(Text);
                    break;
                case ValueKind.Number:
                    writer.WriteNumberValue(Number);
                    break;
                case ValueKind.Boolean:
                    writer.WriteBooleanValue(Boolean);
                    break;
                case ValueKind.Double:
                    writer.WriteNumberValue(Real);
                    break;
                case ValueKind.Raw:
                    writer.WriteRawValue(Text!, skipInputValidation: false);
                    break;
                default:
                    throw new InvalidOperationException("Unsupported native argument type.");
            }
        }
    }

    public static bool TryRoute(string[] args, out NativeRoutedCommand? route)
    {
        ArgumentNullException.ThrowIfNull(args);
        route = null;

        // -q/--quiet is a global no-op flag the managed CLI also accepts.
        args = Array.FindAll(args, argument => argument is not ("-q" or "--quiet"));
        if (args.Length == 0)
        {
            return false;
        }

        var command = args[0].Trim().ToLowerInvariant() switch
        {
            "list-sessions" => "sessions",
            "connect-session" => "connect",
            "disconnect-session" => "disconnect",
            "get-screen" => "screen",
            "send-keys" => "send",
            "wait-for-ready" => "wait-ready",
            "wait-for-text" => "wait-text",
            var value => value,
        };
        var optionAliases = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["-p"] = "provider",
            ["--provider"] = "provider",
        };
        var flagAliases = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["--json"] = "json",
            ["--persistent"] = "persistent",
            ["--no-persistent"] = "no-persistent",
        };

        AddCommandOptions(command, optionAliases, flagAliases);
        if (!TryParseArguments(
            args.AsSpan(1),
            optionAliases,
            flagAliases,
            out var positional,
            out var options,
            out var flags,
            out var stepTexts))
        {
            return false;
        }

        if (flags.Contains("no-persistent"))
        {
            return false;
        }

        foreach (var key in new[] { "field-index", "row", "column", "length", "timeout" })
        {
            if (options.TryGetValue(key, out var raw) &&
                !int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out _))
            {
                return false;
            }
        }

        var json = flags.Contains("json");
        var provider = options.GetValueOrDefault("provider");
        string method;
        Value[] values;

        switch (command)
        {
            case "sessions":
                if (!json || positional.Count != 0)
                {
                    return false;
                }

                method = "ListSessionsAsync";
                values = [Value.String(provider)];
                break;
            case "connect":
                if (positional.Count != 1)
                {
                    return false;
                }

                method = "ConnectSessionAsync";
                values = [Value.String(positional[0]), Value.String(provider)];
                break;
            case "disconnect":
                if (positional.Count != 1)
                {
                    return false;
                }

                method = "DisconnectSessionAsync";
                values = [Value.String(positional[0])];
                break;
            case "screen":
                if (!json || positional.Count != 1)
                {
                    return false;
                }

                method = "GetScreenAsync";
                values = [Value.String(positional[0])];
                break;
            case "read-field":
                if (positional.Count != 1)
                {
                    return false;
                }

                method = "ReadFieldAsync";
                values =
                [
                    Value.String(positional[0]),
                    OptionalNumber(options, "field-index"),
                    OptionalNumber(options, "row"),
                    OptionalNumber(options, "column"),
                ];
                break;
            case "write-field":
                if (positional.Count != 2)
                {
                    return false;
                }

                method = "WriteFieldAsync";
                values =
                [
                    Value.String(positional[0]),
                    Value.String(positional[1]),
                    OptionalNumber(options, "field-index"),
                    OptionalNumber(options, "row"),
                    OptionalNumber(options, "column"),
                ];
                break;
            case "get-text":
                if (positional.Count != 1)
                {
                    return false;
                }

                method = "GetTextAsync";
                values =
                [
                    Value.String(positional[0]),
                    Number(options, "row", 1),
                    Number(options, "column", 1),
                    Number(options, "length", 80),
                ];
                break;
            case "set-text":
                if (positional.Count != 2)
                {
                    return false;
                }

                method = "SetTextAsync";
                values =
                [
                    Value.String(positional[0]),
                    Number(options, "row", 1),
                    Number(options, "column", 1),
                    Value.String(positional[1]),
                ];
                break;
            case "send":
                if (!json || positional.Count != 2)
                {
                    return false;
                }

                method = "SendKeysAsync";
                values =
                [
                    Value.String(positional[0]),
                    Value.String(positional[1]),
                    Value.BooleanValue(!flags.Contains("no-wait")),
                    OptionalNumber(options, "timeout"),
                ];
                break;
            case "wait-ready":
                if (positional.Count != 1)
                {
                    return false;
                }

                method = "WaitForReadyAsync";
                values = [Value.String(positional[0]), OptionalNumber(options, "timeout")];
                break;
            case "wait-text":
                if (!json || positional.Count != 2)
                {
                    return false;
                }

                method = "WaitForTextAsync";
                values =
                [
                    Value.String(positional[0]),
                    Value.String(positional[1]),
                    OptionalNumber(options, "row"),
                    OptionalNumber(options, "column"),
                    Value.BooleanValue(flags.Contains("ignore-case")),
                    OptionalNumber(options, "timeout"),
                ];
                break;
            case "search-text":
                if (positional.Count != 2)
                {
                    return false;
                }

                method = "SearchTextAsync";
                values =
                [
                    Value.String(positional[0]),
                    Value.String(positional[1]),
                    Value.BooleanValue(flags.Contains("ignore-case")),
                ];
                break;
            case "get-cursor":
                if (positional.Count != 1)
                {
                    return false;
                }

                method = "GetCursorAsync";
                values = [Value.String(positional[0])];
                break;
            case "set-cursor":
                if (positional.Count != 1)
                {
                    return false;
                }

                method = "SetCursorAsync";
                values =
                [
                    Value.String(positional[0]),
                    Number(options, "row", 1),
                    Number(options, "column", 1),
                ];
                break;
            case "batch":
                if (positional.Count > 1)
                {
                    return false;
                }

                var stopOnError = !flags.Contains("continue-on-error");
                var steps = positional.SingleOrDefault();
                if (string.IsNullOrWhiteSpace(steps))
                {
                    var input = options.GetValueOrDefault("input");
                    if (string.IsNullOrWhiteSpace(input) || input == "-")
                    {
                        // The managed fallback must inherit untouched stdin if the daemon is unavailable.
                        route = new NativeRoutedCommand(command, "BatchAsync", [], json, provider, stopOnError);
                        return true;
                    }

                    steps = ReadInputFile(input);
                    if (steps is null)
                    {
                        return false;
                    }
                }

                route = new NativeRoutedCommand(command, "BatchAsync", SerializeBatchArguments(steps, stopOnError), json, provider);
                return true;
            case "choose":
                // Text output stays with the managed CLI; the fast path renders JSON only.
                if (!json || positional.Count != 1 || !options.TryGetValue("goal", out var chooseGoal))
                {
                    return false;
                }

                var planSteps = Value.Null;
                if (options.TryGetValue("steps", out var planJson))
                {
                    if (!TryStringArray(planJson, out var normalizedPlan))
                    {
                        return false;
                    }

                    planSteps = Value.RawJson(normalizedPlan);
                }

                method = "HostChooseAsync";
                values =
                [
                    Value.String(positional[0]),
                    Value.String(chooseGoal),
                    Value.String(options.GetValueOrDefault("target-labels")),
                    Value.BooleanValue(flags.Contains("allow-cloud")),
                    planSteps,
                    Value.BooleanValue(flags.Contains("auto-labels")),
                    Value.String(options.GetValueOrDefault("model")),
                    Value.String(options.GetValueOrDefault("account")),
                    Value.String(options.GetValueOrDefault("escalate")),
                ];
                break;
            case "run-steps":
                if (positional.Count != 1 ||
                    !options.TryGetValue("goal", out var runGoal) ||
                    !TryThreshold(options, out var runThreshold))
                {
                    return false;
                }

                string? runSteps = null;
                if (options.TryGetValue("allowed", out var allowed))
                {
                    if (stepTexts.Count != 0 || options.ContainsKey("steps-json") || flags.Contains("auto-labels"))
                    {
                        return false;
                    }
                }
                else
                {
                    string? stepsFile = null;
                    if (options.TryGetValue("steps-json", out var stepsPath))
                    {
                        stepsFile = stepsPath == "-" ? null : ReadInputFile(stepsPath);
                        if (stepsFile is null)
                        {
                            return false;
                        }
                    }

                    if (stepTexts.Count == 0 && stepsFile is null)
                    {
                        return false;
                    }

                    try
                    {
                        runSteps = JsonOutput.CombineSteps(stepTexts, stepsFile);
                    }
                    catch (ArgumentException)
                    {
                        return false;
                    }
                }

                method = "HostRunStepsAsync";
                values =
                [
                    Value.String(positional[0]),
                    Value.String(runGoal),
                    Value.String(runSteps),
                    Value.BooleanValue(flags.Contains("allow-cloud")),
                    Value.DoubleValue(runThreshold),
                    Value.BooleanValue(flags.Contains("auto-labels")),
                    Value.String(options.GetValueOrDefault("model")),
                    Value.String(options.GetValueOrDefault("account")),
                    Value.String(options.GetValueOrDefault("escalate")),
                ];
                if (allowed is not null)
                {
                    values = [.. values, Value.String(allowed)];
                }

                break;
            case "verify":
                if (positional.Count != 1 ||
                    !options.TryGetValue("expect", out var expectation) ||
                    !TryThreshold(options, out var verifyThreshold))
                {
                    return false;
                }

                method = "HostVerifyAsync";
                values =
                [
                    Value.String(positional[0]),
                    Value.String(expectation),
                    Value.BooleanValue(flags.Contains("allow-cloud")),
                    Value.DoubleValue(verifyThreshold),
                    Value.String(options.GetValueOrDefault("model")),
                    Value.String(options.GetValueOrDefault("account")),
                    Value.String(options.GetValueOrDefault("escalate")),
                ];
                break;
            default:
                return false;
        }

        route = new NativeRoutedCommand(command, method, SerializeArguments(values), json, provider);
        return true;
    }

    public static byte[] SerializeBatchArguments(string steps, bool stopOnError)
        => SerializeArguments([Value.String(steps), Value.BooleanValue(stopOnError)]);

    public static int RenderResult(NativeRoutedCommand route, JsonElement result, TextWriter output, TextWriter error)
    {
        if (result.ValueKind != JsonValueKind.Object)
        {
            error.WriteLine("The persistent terminal session manager returned an invalid result.");
            return 1;
        }

        var failed = TryGetProperty(result, "success", out var success) && success.ValueKind == JsonValueKind.False;
        if (route.Command == "batch")
        {
            // The managed proxy reserializes the batch and step DTOs, but each step result stays a JsonElement.
            output.WriteLine(JsonOutput.WithoutNulls(result, preserveNullsIn: "result"));
            return failed ? 1 : 0;
        }

        if (failed)
        {
            var message = TryGetProperty(result, "error_message", out var errorMessage) && errorMessage.ValueKind == JsonValueKind.String
                ? errorMessage.GetString()
                : "The terminal operation failed.";
            error.WriteLine(message);
            return 1;
        }

        if (route.Command is "choose" or "run-steps" or "verify")
        {
            output.WriteLine(JsonOutput.WithoutNulls(result));
            var completed = TryGetProperty(result, "outcome", out var outcome) &&
                outcome.ValueKind == JsonValueKind.String &&
                outcome.GetString() == "completed";
            return route.Command == "run-steps" && !completed ? 1 : 0;
        }

        if (route.Json)
        {
            output.WriteLine(result.GetRawText());
            return 0;
        }

        switch (route.Command)
        {
            case "connect":
                output.WriteLine(string.Create(
                    CultureInfo.InvariantCulture,
                    $"Connected to session {GetString(result, "session")} via {GetString(result, "provider")} ({GetInt(result, "rows")}x{GetInt(result, "columns")})."));
                return 0;
            case "disconnect":
                output.WriteLine($"Disconnected session {GetString(result, "session")}.");
                return 0;
            case "get-text":
            case "set-text":
                output.WriteLine(GetString(result, "text"));
                return 0;
            case "read-field":
            case "write-field":
                if (!TryGetProperty(result, "field", out var field) || field.ValueKind != JsonValueKind.Object)
                {
                    error.WriteLine("The terminal returned no field.");
                    return 1;
                }

                output.WriteLine(string.Create(
                    CultureInfo.InvariantCulture,
                    $"field #{GetInt(field, "index")} ({GetInt(field, "row")},{GetInt(field, "column")} len {GetInt(field, "length")} prot={GetBool(field, "protected")} num={GetBool(field, "numeric")} hid={GetBool(field, "hidden")}): {GetString(field, "text")}"));
                return 0;
            case "search-text":
                output.WriteLine(GetBool(result, "found")
                    ? string.Create(CultureInfo.InvariantCulture, $"Found at ({GetInt(result, "row")},{GetInt(result, "column")}).")
                    : "Not found.");
                return 0;
            case "get-cursor":
            case "set-cursor":
                output.WriteLine(string.Create(
                    CultureInfo.InvariantCulture,
                    $"{GetInt(result, "row")},{GetInt(result, "column")}"));
                return 0;
            case "wait-ready":
                output.WriteLine(string.Create(
                    CultureInfo.InvariantCulture,
                    $"Session {GetString(result, "session")} ready after {GetInt(result, "elapsed_milliseconds")} ms."));
                return 0;
            default:
                error.WriteLine($"No native output renderer is available for '{route.Command}'.");
                return 1;
        }
    }

    private static void AddCommandOptions(
        string command,
        Dictionary<string, string> optionAliases,
        Dictionary<string, string> flagAliases)
    {
        switch (command)
        {
            case "read-field":
            case "write-field":
                Add(optionAliases, "field-index", "-i", "--field-index");
                Add(optionAliases, "row", "-r", "--row");
                Add(optionAliases, "column", "-c", "--column");
                break;
            case "get-text":
                Add(optionAliases, "row", "-r", "--row");
                Add(optionAliases, "column", "-c", "--column");
                Add(optionAliases, "length", "-l", "--length");
                break;
            case "set-text":
            case "set-cursor":
                Add(optionAliases, "row", "-r", "--row");
                Add(optionAliases, "column", "-c", "--column");
                break;
            case "send":
                Add(optionAliases, "timeout", "-t", "--timeout");
                flagAliases["--no-wait"] = "no-wait";
                break;
            case "wait-ready":
                Add(optionAliases, "timeout", "-t", "--timeout");
                break;
            case "wait-text":
                Add(optionAliases, "row", "-r", "--row");
                Add(optionAliases, "column", "-c", "--column");
                Add(optionAliases, "timeout", "-t", "--timeout");
                flagAliases["-i"] = "ignore-case";
                flagAliases["--ignore-case"] = "ignore-case";
                break;
            case "search-text":
                flagAliases["-i"] = "ignore-case";
                flagAliases["--ignore-case"] = "ignore-case";
                break;
            case "batch":
                Add(optionAliases, "input", "-i", "--input");
                flagAliases["--continue-on-error"] = "continue-on-error";
                break;
            case "choose":
                Add(optionAliases, "goal", "--goal");
                Add(optionAliases, "target-labels", "--target-labels");
                Add(optionAliases, "steps", "--steps");
                AddDecisionOptions(optionAliases, flagAliases);
                flagAliases["--auto-labels"] = "auto-labels";
                break;
            case "run-steps":
                Add(optionAliases, "goal", "--goal");
                Add(optionAliases, "allowed", "--allowed");
                Add(optionAliases, "step", "--step");
                Add(optionAliases, "steps-json", "--steps-json");
                Add(optionAliases, "threshold", "--threshold");
                AddDecisionOptions(optionAliases, flagAliases);
                flagAliases["--auto-labels"] = "auto-labels";
                break;
            case "verify":
                Add(optionAliases, "expect", "--expect");
                Add(optionAliases, "threshold", "--threshold");
                AddDecisionOptions(optionAliases, flagAliases);
                break;
        }
    }

    private static void AddDecisionOptions(Dictionary<string, string> optionAliases, Dictionary<string, string> flagAliases)
    {
        Add(optionAliases, "model", "--model");
        Add(optionAliases, "account", "--account");
        Add(optionAliases, "escalate", "--escalate");
        flagAliases["--allow-cloud"] = "allow-cloud";
    }

    private static bool TryThreshold(Dictionary<string, string> options, out double threshold)
    {
        threshold = 0.75;
        return !options.TryGetValue("threshold", out var raw) ||
            (double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out threshold) && double.IsFinite(threshold));
    }

    private static bool TryStringArray(string json, out string normalized)
    {
        normalized = string.Empty;
        try
        {
            using var document = JsonDocument.Parse(json);
            if (document.RootElement.ValueKind != JsonValueKind.Array)
            {
                return false;
            }

            foreach (var item in document.RootElement.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.String)
                {
                    return false;
                }
            }

            normalized = document.RootElement.GetRawText();
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static void Add(Dictionary<string, string> aliases, string name, params string[] options)
    {
        foreach (var option in options)
        {
            aliases[option] = name;
        }
    }

    private static bool TryParseArguments(
        ReadOnlySpan<string> args,
        Dictionary<string, string> optionAliases,
        Dictionary<string, string> flagAliases,
        out List<string> positional,
        out Dictionary<string, string> options,
        out HashSet<string> flags,
        out List<string> stepTexts)
    {
        positional = [];
        options = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        flags = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        stepTexts = [];

        for (var index = 0; index < args.Length; index++)
        {
            var argument = args[index];
            if (argument == "--")
            {
                return false;
            }

            var separator = argument.IndexOf('=');
            var optionName = separator > 0 ? argument[..separator] : argument;
            var inlineValue = separator > 0 ? argument[(separator + 1)..] : null;
            if (optionName is "--json")
            {
                if (inlineValue is not null)
                {
                    return false;
                }

                flags.Add("json");
                continue;
            }

            if (optionName is "--persistent" or "--no-persistent")
            {
                if (inlineValue is not null)
                {
                    return false;
                }

                flags.Add(optionName[2..]);
                continue;
            }

            if (optionAliases.TryGetValue(optionName, out var option))
            {
                var value = inlineValue;
                if (value is null)
                {
                    if (index + 1 >= args.Length)
                    {
                        return false;
                    }

                    value = args[++index];
                }

                if (option == "step")
                {
                    stepTexts.Add(value);
                }

                options[option] = value;
                continue;
            }

            if (flagAliases.TryGetValue(optionName, out var flag))
            {
                if (inlineValue is not null)
                {
                    return false;
                }

                flags.Add(flag);
                continue;
            }

            if (argument.StartsWith('-'))
            {
                return false;
            }

            positional.Add(argument);
        }

        return true;
    }

    private static byte[] SerializeArguments(Value[] values)
    {
        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartArray();
            foreach (var value in values)
            {
                value.Write(writer);
            }

            writer.WriteEndArray();
        }

        return buffer.WrittenSpan.ToArray();
    }

    private static Value Number(Dictionary<string, string> options, string key, int fallback)
        => TryNumber(options, key, out var value) ? Value.NumberValue(value) : Value.NumberValue(fallback);

    private static Value OptionalNumber(Dictionary<string, string> options, string key)
        => TryNumber(options, key, out var value) ? Value.NumberValue(value) : Value.Null;

    private static bool TryNumber(Dictionary<string, string> options, string key, out int value)
    {
        if (options.TryGetValue(key, out var raw))
        {
            return int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out value);
        }

        value = 0;
        return false;
    }

    private static string? ReadInputFile(string input)
    {
        try
        {
            return File.ReadAllText(Path.GetFullPath(input));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return null;
        }
    }

    private static string GetString(JsonElement element, string propertyName)
        => TryGetProperty(element, propertyName, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() ?? string.Empty
            : string.Empty;

    private static int GetInt(JsonElement element, string propertyName)
        => TryGetProperty(element, propertyName, out var value) && value.TryGetInt32(out var number) ? number : 0;

    private static bool GetBool(JsonElement element, string propertyName)
        => TryGetProperty(element, propertyName, out var value) && value.ValueKind == JsonValueKind.True;

    private static bool TryGetProperty(JsonElement element, string propertyName, out JsonElement value)
    {
        if (element.TryGetProperty(propertyName, out value))
        {
            return true;
        }

        foreach (var property in element.EnumerateObject())
        {
            if (property.Name.Equals(propertyName, StringComparison.OrdinalIgnoreCase))
            {
                value = property.Value;
                return true;
            }
        }

        value = default;
        return false;
    }
}
