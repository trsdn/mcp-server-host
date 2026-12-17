using System.ComponentModel;
using System.Globalization;
using System.Reflection;
using System.Text.Json;
using HostMcp.ComInterop;
using HostMcp.Core.Services;
using HostMcp.Core.Terminal;
using LocalDecisions;
using Spectre.Console;
using Spectre.Console.Cli;

namespace HostMcp.CLI;

/// <summary>
/// Entry point of the HostMcp command line tool.
/// </summary>
public static class Program
{
    /// <summary>Runs the CLI.</summary>
    /// <param name="args">Command line arguments.</param>
    /// <returns>The process exit code.</returns>
    public static int Main(string[] args)
    {
        var app = new CommandApp();
        app.Configure(config =>
        {
            config.SetApplicationName("hostmcp");
            config.SetApplicationVersion(GetVersion());
            config.AddCommand<ProvidersCommand>("providers")
                .WithDescription("Probes the terminal providers and reports which one auto-detection would pick.");
            config.AddCommand<SessionsCommand>("sessions")
                .WithAlias("list-sessions")
                .WithDescription("Lists the terminal sessions the detected emulator exposes.");
            config.AddCommand<ConnectCommand>("connect")
                .WithAlias("connect-session")
                .WithDescription("Connects to a terminal session by short name.");
            config.AddCommand<DisconnectCommand>("disconnect")
                .WithAlias("disconnect-session")
                .WithDescription("Releases a connected terminal session without logging off the host.");
            config.AddCommand<ScreenCommand>("screen")
                .WithAlias("get-screen")
                .WithDescription("Reads and prints the current screen of a session.");
            config.AddCommand<ReadFieldCommand>("read-field")
                .WithDescription("Reads one field by 0-based index or 1-based row/column.");
            config.AddCommand<WriteFieldCommand>("write-field")
                .WithDescription("Writes text into one unprotected field.");
            config.AddCommand<GetTextCommand>("get-text")
                .WithDescription("Reads a fixed number of characters from a 1-based row/column coordinate.");
            config.AddCommand<SetTextCommand>("set-text")
                .WithDescription("Writes text at a 1-based row/column coordinate.");
            config.AddCommand<SendCommand>("send")
                .WithAlias("send-keys")
                .WithDescription("Sends a keystroke sequence and prints the resulting screen.");
            config.AddCommand<WaitReadyCommand>("wait-ready")
                .WithAlias("wait-for-ready")
                .WithDescription("Waits until the OIA keyboard lock clears.");
            config.AddCommand<WaitTextCommand>("wait-text")
                .WithAlias("wait-for-text")
                .WithDescription("Waits until a text appears on the screen.");
            config.AddCommand<SearchTextCommand>("search-text")
                .WithDescription("Searches the current screen for text without waiting.");
            config.AddCommand<GetCursorCommand>("get-cursor")
                .WithDescription("Returns the 1-based cursor position of the session.");
            config.AddCommand<SetCursorCommand>("set-cursor")
                .WithDescription("Moves the cursor to a 1-based row/column coordinate.");
            config.AddCommand<TransferFileCommand>("transfer-file")
                .WithDescription("Transfers a file between workstation and host via IND$FILE.");
            config.AddCommand<BatchCommand>("batch")
                .WithDescription("Executes several host terminal steps sequentially from JSON.");
            config.AddCommand<ChooseCommand>("choose")
                .WithDescription("Proposes a terminal field/command or multi-step plan for a goal; never executes it.");
            config.AddCommand<ChooseCommand.RunCommand>("run")
                .WithDescription("Executes a caller-authored multi-screen plan, stopping at the first abstained or failed step.");
            config.AddCommand<RunStepsCommand>("run-steps")
                .WithDescription("Runs 1-20 steps one at a time, deciding each against the current screen (changes the host screen).");
            config.AddCommand<VerifyCommand>("verify")
                .WithDescription("Asks the decision model whether an expectation holds for the current screen.");
            config.AddCommand<DecisionCommand>("decision")
                .WithDescription("Shows or updates local decision configuration.");
            config.AddCommand<DaemonCommand>("daemon")
                .WithDescription("Runs or stops the opt-in persistent local terminal session manager.");
        });

        return app.Run(NormalizeStdinArguments(StripQuietFlags(args)));
    }

    /// <summary>
    /// Attaches stdin values to their options before <c>--</c>, because Spectre.Console.Cli parses a
    /// bare <c>-</c> as an option without a name.
    /// </summary>
    /// <param name="args">Command line arguments.</param>
    /// <returns>The arguments with stdin values attached to their option.</returns>
    internal static string[] NormalizeStdinArguments(string[] args)
    {
        ArgumentNullException.ThrowIfNull(args);
        var result = new List<string>(args.Length);
        var batch = args.Length > 0 && args[0].Equals("batch", StringComparison.OrdinalIgnoreCase);
        for (var i = 0; i < args.Length; i++)
        {
            if (args[i] == "--")
            {
                result.AddRange(args[i..]);
                break;
            }

            var stepsJson = args[i].Equals("--steps-json", StringComparison.OrdinalIgnoreCase);
            var batchInput = batch && (args[i] == "-i" || args[i].Equals("--input", StringComparison.OrdinalIgnoreCase));
            if ((stepsJson || batchInput) && i + 1 < args.Length && args[i + 1] == "-")
            {
                result.Add(stepsJson ? "--steps-json=-" : "--input=-");
                i++;
                continue;
            }

            result.Add(args[i]);
        }

        return [.. result];
    }

    /// <summary>Removes the global <c>-q</c>/<c>--quiet</c> flags (accepted for parity with the fast client) before <c>--</c>.</summary>
    /// <param name="args">Command line arguments.</param>
    /// <returns>The arguments without quiet flags.</returns>
    internal static string[] StripQuietFlags(string[] args)
    {
        ArgumentNullException.ThrowIfNull(args);
        var separator = Array.IndexOf(args, "--");
        return args
            .Where((arg, index) => (separator >= 0 && index >= separator) || (arg != "-q" && arg != "--quiet"))
            .ToArray();
    }

    private static string GetVersion()
    {
        var assembly = typeof(Program).Assembly;
        var informational = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        return informational?.Split('+')[0] ?? assembly.GetName().Version?.ToString(3) ?? "0.1.0";
    }
}

/// <summary>Settings shared by all commands.</summary>
public class HostSettings : CommandSettings
{
    /// <summary>Gets or sets the provider override.</summary>
    [CommandOption("-p|--provider <PROVIDER>")]
    [Description("Provider override: auto (default), pcomm, ehllapi or fake.")]
    public string? Provider { get; set; }

    /// <summary>Gets or sets a value indicating whether raw JSON is printed instead of a table.</summary>
    [CommandOption("--json")]
    [Description("Print the raw tool JSON result.")]
    public bool Json { get; set; }

    /// <summary>Gets or sets a value indicating whether to reuse the persistent local session manager.</summary>
    [CommandOption("--persistent")]
    [Description("Reuse a per-user local terminal session manager across CLI invocations.")]
    public bool Persistent { get; set; }

    /// <summary>Gets or sets a value indicating whether to disable persistent session-manager reuse.</summary>
    [CommandOption("--no-persistent")]
    [Description("Use an in-process session manager even when persistent CLI mode is enabled by environment.")]
    public bool NoPersistent { get; set; }
}

/// <summary>Settings for commands that address a session.</summary>
public class SessionSettings : HostSettings
{
    /// <summary>Gets or sets the emulator short session name.</summary>
    [CommandArgument(0, "<SESSION>")]
    [Description("Emulator short session name, for example 'A'.")]
    public string Session { get; set; } = "A";
}

/// <summary>Settings for decision commands that accept per-call decision overrides.</summary>
public class DecisionSessionSettings : SessionSettings
{
    /// <summary>Gets or sets the per-call decision model or preset.</summary>
    [CommandOption("--model <MODEL>")]
    [Description("Decision model for this call only: ms11, luna or a model ID. Overrides the saved configuration.")]
    public string? Model { get; set; }

    /// <summary>Gets or sets the per-call GitHub account.</summary>
    [CommandOption("--account <LOGIN>")]
    [Description("GitHub login whose gh token is used for this call only (auth gh).")]
    public string? Account { get; set; }

    /// <summary>Gets or sets the per-call escalation.</summary>
    [CommandOption("--escalate <MODEL|none>")]
    [Description("Escalation for this call only: auto, luna, ms11, none or a model ID.")]
    public string? Escalate { get; set; }
}

/// <summary>Shared helpers for CLI commands.</summary>
public static class CommandSupport
{
    /// <summary>Creates the terminal service using the CLI provider override.</summary>
    /// <param name="settings">Command settings.</param>
    /// <returns>The service and its session manager.</returns>
    public static (IHostTerminalService Service, IDisposable Manager) Create(HostSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);

        var options = HostTerminalFactory.CreateOptions();
        if (!string.IsNullOrWhiteSpace(settings.Provider))
        {
            options.Provider = settings.Provider;
        }

        var persistentByEnvironment = string.Equals(
            Environment.GetEnvironmentVariable("HOSTMCP_PERSISTENT_CLI"),
            "1",
            StringComparison.OrdinalIgnoreCase);
        if (!settings.NoPersistent && (settings.Persistent || persistentByEnvironment))
        {
            return PersistentSessionManager.Connect(options);
        }

        return HostTerminalFactory.Create(options);
    }

    /// <summary>Prints a result as JSON.</summary>
    /// <param name="value">Value to print.</param>
    public static void WriteJson(object value)
        => Console.WriteLine(JsonSerializer.Serialize(value, ToolInvoker.JsonOptions));

    /// <summary>Prints a decision result as compact JSON without null properties, exactly like the fast client.</summary>
    /// <param name="value">Value to print.</param>
    public static void WriteDecisionJson(object value)
        => Console.WriteLine(JsonOutput.WithoutNulls(JsonSerializer.Serialize(value, ToolInvoker.JsonOptions)));

    /// <summary>Prints an error message and returns the failure exit code.</summary>
    /// <param name="message">Message to print.</param>
    /// <returns>Exit code 1.</returns>
    public static int Fail(string? message)
    {
        AnsiConsole.MarkupLineInterpolated($"[red]{message ?? "unknown error"}[/]");
        return 1;
    }

}

/// <summary>Starts or stops the persistent local session manager.</summary>
public sealed class DaemonCommand : AsyncCommand<DaemonCommand.Settings>
{
    /// <summary>Settings for the daemon command.</summary>
    public sealed class Settings : HostSettings
    {
        /// <summary>Gets or sets a value indicating whether to stop the daemon.</summary>
        [CommandOption("--stop")]
        [Description("Stops the matching per-user session manager daemon, if running.")]
        public bool Stop { get; set; }
    }

    /// <inheritdoc />
    public override async Task<int> ExecuteAsync(CommandContext context, Settings settings, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(settings);
        var options = HostTerminalFactory.CreateOptions();
        if (!string.IsNullOrWhiteSpace(settings.Provider))
        {
            options.Provider = settings.Provider;
        }

        if (settings.Stop)
        {
            var stopped = await PersistentSessionManager.StopAsync(options, cancellationToken).ConfigureAwait(false);
            Console.WriteLine(stopped ? "Persistent session manager stopped." : "No persistent session manager was running.");
            return 0;
        }

        await PersistentSessionManager.RunDaemonAsync(options, cancellationToken).ConfigureAwait(false);
        return 0;
    }
}

/// <summary>Shows or updates the local decision configuration.</summary>
public sealed class DecisionCommand : Command<DecisionCommand.Settings>
{
    /// <summary>Settings for decision configuration.</summary>
    public sealed class Settings : CommandSettings
    {
        /// <summary>Gets or sets the decision subcommand.</summary>
        [CommandArgument(0, "<ACTION>")]
        [Description("One of status, enable, disable, reset, or set.")]
        public string Action { get; set; } = string.Empty;

        /// <summary>Gets or sets the decision endpoint.</summary>
        [CommandOption("--endpoint <ENDPOINT>")]
        [Description("Decision endpoint URL. Use HTTPS or loopback HTTP.")]
        public string? Endpoint { get; set; }

        /// <summary>Gets or sets the endpoint format.</summary>
        [CommandOption("--format <FORMAT>")]
        [Description("Decision response format: systemone or decisions.")]
        public string? Format { get; set; }

        /// <summary>Gets or sets the model identifier.</summary>
        [CommandOption("--model <MODEL>")]
        [Description("Decision model identifier.")]
        public string? Model { get; set; }

        /// <summary>Gets or sets the authentication mode.</summary>
        [CommandOption("--auth <AUTH>")]
        [Description("Authentication mode: gh, none, or env:VARIABLE.")]
        public string? Auth { get; set; }

        /// <summary>Gets or sets the escalation model.</summary>
        [CommandOption("--escalate <MODEL|none>")]
        [Description("Escalation: auto, luna, ms11, none or a model ID.")]
        public string? Escalate { get; set; }

        /// <summary>Gets or sets the preset applied before the other options.</summary>
        [CommandOption("--preset <PRESET>")]
        [Description("Preset endpoint, format and model: ms11 (System One) or luna (/v1/decisions).")]
        public string? Preset { get; set; }

        /// <summary>Gets or sets the GitHub account used for gh authentication.</summary>
        [CommandOption("--account <LOGIN>")]
        [Description("GitHub login whose gh token is used with --auth gh.")]
        public string? Account { get; set; }
    }

    /// <summary>Usage printed by <c>decision set</c> without options.</summary>
    internal const string SetUsage =
        "Usage: hostmcp decision set [--preset ms11|luna] [--endpoint <URL>] [--format systemone|decisions] [--model <MODEL>] [--auth gh|none|env:VAR] [--account <LOGIN>] [--escalate auto|luna|ms11|none|<MODEL>]";

    /// <inheritdoc />
    public override int Execute(CommandContext context, Settings settings, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(settings);
        var action = settings.Action.ToLowerInvariant();
        var hasOptions = settings.Endpoint is not null || settings.Format is not null ||
            settings.Model is not null || settings.Auth is not null || settings.Escalate is not null ||
            settings.Preset is not null || settings.Account is not null;
        if (action == "set" && !hasOptions)
        {
            Console.Error.WriteLine(SetUsage);
            Console.Error.WriteLine("Nothing to set; the configuration was not changed.");
            return 1;
        }

        object result = action switch
        {
            "status" when !hasOptions => LocalDecision.Status(),
            "enable" when !hasOptions => LocalDecision.SetEnabled(true),
            "disable" when !hasOptions => LocalDecision.SetEnabled(false),
            "reset" when !hasOptions => LocalDecision.Reset(),
            "set" => LocalDecision.Configure(
                settings.Endpoint,
                settings.Format,
                settings.Model,
                settings.Auth,
                settings.Escalate,
                settings.Account,
                settings.Preset),
            "status" or "enable" or "disable" or "reset" =>
                throw new ArgumentException($"The decision '{action}' action does not accept configuration options."),
            _ => throw new ArgumentException("Use decision status|enable|disable|reset|set."),
        };
        CommandSupport.WriteJson(result);
        return 0;
    }
}

/// <summary>Probes the registered providers.</summary>
public sealed class ProvidersCommand : AsyncCommand<HostSettings>
{
    /// <inheritdoc />
    public override async Task<int> ExecuteAsync(CommandContext context, HostSettings settings, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(settings);

        var options = HostTerminalFactory.CreateOptions();
        if (!string.IsNullOrWhiteSpace(settings.Provider))
        {
            options.Provider = settings.Provider;
        }

        var (_, manager) = HostTerminalFactory.Create(options);
        using (manager)
        {
            var items = new List<object>();
            var table = new Table().AddColumn("Provider").AddColumn("Priority").AddColumn("Available").AddColumn("Detail");

            foreach (var provider in manager.Providers)
            {
                var availability = await provider.IsAvailableAsync(cancellationToken).ConfigureAwait(false);
                items.Add(new
                {
                    name = provider.Name,
                    priority = provider.Priority,
                    available = availability.IsAvailable,
                    detail = availability.Reason ?? provider.Description
                });

                table.AddRow(
                    provider.Name,
                    provider.Priority.ToString(CultureInfo.InvariantCulture),
                    availability.IsAvailable ? "yes" : "no",
                    Markup.Escape(availability.Reason ?? provider.Description));
            }

            if (settings.Json)
            {
                CommandSupport.WriteJson(new { success = true, providers = items });
                return 0;
            }

            AnsiConsole.Write(table);
            return 0;
        }
    }
}

/// <summary>Lists sessions.</summary>
public sealed class SessionsCommand : AsyncCommand<HostSettings>
{
    /// <inheritdoc />
    public override async Task<int> ExecuteAsync(CommandContext context, HostSettings settings, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(settings);

        var (service, manager) = CommandSupport.Create(settings);
        using (manager)
        {
            var result = await service.ListSessionsAsync(settings.Provider, cancellationToken).ConfigureAwait(false);

            if (settings.Json)
            {
                CommandSupport.WriteJson(result);
                return result.Success ? 0 : 1;
            }

            if (!result.Success)
            {
                return CommandSupport.Fail(result.ErrorMessage);
            }

            var table = new Table().AddColumn("Session").AddColumn("Provider").AddColumn("Connected").AddColumn("Detail");
            foreach (var session in result.Sessions)
            {
                table.AddRow(
                    session.Name,
                    session.ProviderName,
                    session.Connected ? "yes" : "no",
                    Markup.Escape(session.Description ?? string.Empty));
            }

            AnsiConsole.Write(table);
            return 0;
        }
    }
}

/// <summary>Prints the current screen.</summary>
public sealed class ScreenCommand : AsyncCommand<SessionSettings>
{
    /// <inheritdoc />
    public override async Task<int> ExecuteAsync(CommandContext context, SessionSettings settings, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(settings);

        var (service, manager) = CommandSupport.Create(settings);
        using (manager)
        {
            var result = await service.GetScreenAsync(settings.Session, cancellationToken).ConfigureAwait(false);
            return Render(result, settings.Json);
        }
    }

    internal static int Render(ScreenResult result, bool json)
    {
        if (json)
        {
            CommandSupport.WriteJson(result);
            return result.Success ? 0 : 1;
        }

        if (!result.Success)
        {
            return CommandSupport.Fail(result.ErrorMessage);
        }

        AnsiConsole.Write(new Panel(Markup.Escape(result.Text))
            .Header(string.Create(
                CultureInfo.InvariantCulture,
                $"session {result.Session} - {result.Rows}x{result.Columns} - cursor {result.CursorRow},{result.CursorColumn} - {(result.Oia.InputInhibited ? "INHIBITED" : "READY")}")));

        return 0;
    }
}

/// <summary>Sends keystrokes.</summary>
public sealed class SendCommand : AsyncCommand<SendCommand.Settings>
{
    /// <summary>Settings for the send command.</summary>
    public sealed class Settings : SessionSettings
    {
        /// <summary>Gets or sets the keystroke sequence.</summary>
        [CommandArgument(1, "<KEYS>")]
        [Description("Keystroke sequence, for example 'USER01[[tab]]SECRET[[enter]]'.")]
        public string Keys { get; set; } = string.Empty;

        /// <summary>Gets or sets the readiness wait timeout in seconds.</summary>
        [CommandOption("-t|--timeout <SECONDS>")]
        [Description("Readiness timeout in seconds.")]
        public int? TimeoutSeconds { get; set; }

        /// <summary>Gets or sets a value indicating whether to skip waiting for host readiness.</summary>
        [CommandOption("--no-wait")]
        [Description("Do not wait for the OIA keyboard lock to clear before returning.")]
        public bool NoWait { get; set; }
    }

    /// <inheritdoc />
    public override async Task<int> ExecuteAsync(CommandContext context, Settings settings, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(settings);

        var (service, manager) = CommandSupport.Create(settings);
        using (manager)
        {
            var result = await service
                .SendKeysAsync(settings.Session, settings.Keys, waitForReady: !settings.NoWait, settings.TimeoutSeconds, cancellationToken)
                .ConfigureAwait(false);

            return ScreenCommand.Render(result, settings.Json);
        }
    }
}

/// <summary>Connects to a terminal session.</summary>
public sealed class ConnectCommand : AsyncCommand<SessionSettings>
{
    /// <inheritdoc />
    public override async Task<int> ExecuteAsync(CommandContext context, SessionSettings settings, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(settings);

        var (service, manager) = CommandSupport.Create(settings);
        using (manager)
        {
            var result = await service.ConnectSessionAsync(settings.Session, settings.Provider, cancellationToken).ConfigureAwait(false);
            if (settings.Json)
            {
                CommandSupport.WriteJson(result);
                return result.Success ? 0 : 1;
            }

            if (!result.Success)
            {
                return CommandSupport.Fail(result.ErrorMessage);
            }

            AnsiConsole.MarkupLineInterpolated($"Connected to session [green]{result.Session}[/] via [cyan]{result.Provider}[/] ({result.Rows}x{result.Columns}).");
            return 0;
        }
    }
}

/// <summary>Disconnects from a terminal session.</summary>
public sealed class DisconnectCommand : AsyncCommand<SessionSettings>
{
    /// <inheritdoc />
    public override async Task<int> ExecuteAsync(CommandContext context, SessionSettings settings, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(settings);

        var (service, manager) = CommandSupport.Create(settings);
        using (manager)
        {
            var result = await service.DisconnectSessionAsync(settings.Session, cancellationToken).ConfigureAwait(false);
            if (settings.Json)
            {
                CommandSupport.WriteJson(result);
                return result.Success ? 0 : 1;
            }

            if (!result.Success)
            {
                return CommandSupport.Fail(result.ErrorMessage);
            }

            AnsiConsole.MarkupLineInterpolated($"Disconnected session [green]{settings.Session}[/].");
            return 0;
        }
    }
}

/// <summary>Reads a single field.</summary>
public sealed class ReadFieldCommand : AsyncCommand<ReadFieldCommand.Settings>
{
    /// <summary>Settings for read-field.</summary>
    public sealed class Settings : SessionSettings
    {
        /// <summary>Gets or sets the zero-based field index.</summary>
        [CommandOption("-i|--field-index <INDEX>")]
        [Description("Zero-based field index from get-screen.")]
        public int? FieldIndex { get; set; }

        /// <summary>Gets or sets the 1-based row.</summary>
        [CommandOption("-r|--row <ROW>")]
        [Description("1-based row inside the target field.")]
        public int? Row { get; set; }

        /// <summary>Gets or sets the 1-based column.</summary>
        [CommandOption("-c|--column <COLUMN>")]
        [Description("1-based column inside the target field.")]
        public int? Column { get; set; }
    }

    /// <inheritdoc />
    public override async Task<int> ExecuteAsync(CommandContext context, Settings settings, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(settings);

        var (service, manager) = CommandSupport.Create(settings);
        using (manager)
        {
            var result = await service
                .ReadFieldAsync(settings.Session, settings.FieldIndex, settings.Row, settings.Column, cancellationToken)
                .ConfigureAwait(false);
            return RenderField(result, settings.Json);
        }
    }

    internal static int RenderField(FieldResult result, bool json)
    {
        if (json)
        {
            CommandSupport.WriteJson(result);
            return result.Success ? 0 : 1;
        }

        if (!result.Success || result.Field is null)
        {
            return CommandSupport.Fail(result.ErrorMessage);
        }

        var f = result.Field;
        AnsiConsole.MarkupLineInterpolated(
            $"field #{f.Index} ({f.Row},{f.Column} len {f.Length} prot={f.Protected} num={f.Numeric} hid={f.Hidden}): {f.Text}");
        return 0;
    }
}

/// <summary>Writes text into a field.</summary>
public sealed class WriteFieldCommand : AsyncCommand<WriteFieldCommand.Settings>
{
    /// <summary>Settings for write-field.</summary>
    public sealed class Settings : SessionSettings
    {
        /// <summary>Gets or sets the text to write.</summary>
        [CommandArgument(1, "<TEXT>")]
        [Description("Text to write into the field.")]
        public string Text { get; set; } = string.Empty;

        /// <summary>Gets or sets the zero-based field index.</summary>
        [CommandOption("-i|--field-index <INDEX>")]
        [Description("Zero-based field index from get-screen.")]
        public int? FieldIndex { get; set; }

        /// <summary>Gets or sets the 1-based row.</summary>
        [CommandOption("-r|--row <ROW>")]
        [Description("1-based row inside the target field.")]
        public int? Row { get; set; }

        /// <summary>Gets or sets the 1-based column.</summary>
        [CommandOption("-c|--column <COLUMN>")]
        [Description("1-based column inside the target field.")]
        public int? Column { get; set; }
    }

    /// <inheritdoc />
    public override async Task<int> ExecuteAsync(CommandContext context, Settings settings, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(settings);

        var (service, manager) = CommandSupport.Create(settings);
        using (manager)
        {
            var result = await service
                .WriteFieldAsync(settings.Session, settings.Text, settings.FieldIndex, settings.Row, settings.Column, cancellationToken)
                .ConfigureAwait(false);
            return ReadFieldCommand.RenderField(result, settings.Json);
        }
    }
}

/// <summary>Reads text at a coordinate.</summary>
public sealed class GetTextCommand : AsyncCommand<GetTextCommand.Settings>
{
    /// <summary>Settings for get-text.</summary>
    public sealed class Settings : SessionSettings
    {
        /// <summary>Gets or sets the 1-based row.</summary>
        [CommandOption("-r|--row <ROW>")]
        [Description("1-based row.")]
        public int Row { get; set; } = 1;

        /// <summary>Gets or sets the 1-based column.</summary>
        [CommandOption("-c|--column <COLUMN>")]
        [Description("1-based column.")]
        public int Column { get; set; } = 1;

        /// <summary>Gets or sets the length to read.</summary>
        [CommandOption("-l|--length <LENGTH>")]
        [Description("Number of characters to read.")]
        public int Length { get; set; } = 80;
    }

    /// <inheritdoc />
    public override async Task<int> ExecuteAsync(CommandContext context, Settings settings, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(settings);

        var (service, manager) = CommandSupport.Create(settings);
        using (manager)
        {
            var result = await service
                .GetTextAsync(settings.Session, settings.Row, settings.Column, settings.Length, cancellationToken)
                .ConfigureAwait(false);
            return RenderText(result, settings.Json);
        }
    }

    internal static int RenderText(TextResult result, bool json)
    {
        if (json)
        {
            CommandSupport.WriteJson(result);
            return result.Success ? 0 : 1;
        }

        if (!result.Success)
        {
            return CommandSupport.Fail(result.ErrorMessage);
        }

        Console.WriteLine(result.Text);
        return 0;
    }
}

/// <summary>Writes text at a coordinate.</summary>
public sealed class SetTextCommand : AsyncCommand<SetTextCommand.Settings>
{
    /// <summary>Settings for set-text.</summary>
    public sealed class Settings : SessionSettings
    {
        /// <summary>Gets or sets the text to write.</summary>
        [CommandArgument(1, "<TEXT>")]
        [Description("Text to write.")]
        public string Text { get; set; } = string.Empty;

        /// <summary>Gets or sets the 1-based row.</summary>
        [CommandOption("-r|--row <ROW>")]
        [Description("1-based row.")]
        public int Row { get; set; } = 1;

        /// <summary>Gets or sets the 1-based column.</summary>
        [CommandOption("-c|--column <COLUMN>")]
        [Description("1-based column.")]
        public int Column { get; set; } = 1;
    }

    /// <inheritdoc />
    public override async Task<int> ExecuteAsync(CommandContext context, Settings settings, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(settings);

        var (service, manager) = CommandSupport.Create(settings);
        using (manager)
        {
            var result = await service
                .SetTextAsync(settings.Session, settings.Row, settings.Column, settings.Text, cancellationToken)
                .ConfigureAwait(false);
            return GetTextCommand.RenderText(result, settings.Json);
        }
    }
}

/// <summary>Waits until the keyboard unlocks.</summary>
public sealed class WaitReadyCommand : AsyncCommand<WaitReadyCommand.Settings>
{
    /// <summary>Settings for wait-ready.</summary>
    public sealed class Settings : SessionSettings
    {
        /// <summary>Gets or sets the timeout in seconds.</summary>
        [CommandOption("-t|--timeout <SECONDS>")]
        [Description("Timeout in seconds.")]
        public int? TimeoutSeconds { get; set; }
    }

    /// <inheritdoc />
    public override async Task<int> ExecuteAsync(CommandContext context, Settings settings, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(settings);

        var (service, manager) = CommandSupport.Create(settings);
        using (manager)
        {
            var result = await service.WaitForReadyAsync(settings.Session, settings.TimeoutSeconds, cancellationToken).ConfigureAwait(false);
            if (settings.Json)
            {
                CommandSupport.WriteJson(result);
                return result.Success ? 0 : 1;
            }

            if (!result.Success)
            {
                return CommandSupport.Fail(result.ErrorMessage);
            }

            AnsiConsole.MarkupLineInterpolated($"Session [green]{result.Session}[/] ready after {result.ElapsedMilliseconds} ms.");
            return 0;
        }
    }
}

/// <summary>Waits until a text appears on the screen.</summary>
public sealed class WaitTextCommand : AsyncCommand<WaitTextCommand.Settings>
{
    /// <summary>Settings for wait-text.</summary>
    public sealed class Settings : SessionSettings
    {
        /// <summary>Gets or sets the text to wait for.</summary>
        [CommandArgument(1, "<TEXT>")]
        [Description("Text to wait for.")]
        public string Text { get; set; } = string.Empty;

        /// <summary>Gets or sets the optional 1-based row.</summary>
        [CommandOption("-r|--row <ROW>")]
        [Description("Optional 1-based row.")]
        public int? Row { get; set; }

        /// <summary>Gets or sets the optional 1-based column.</summary>
        [CommandOption("-c|--column <COLUMN>")]
        [Description("Optional 1-based column.")]
        public int? Column { get; set; }

        /// <summary>Gets or sets a value indicating whether to compare case-insensitively.</summary>
        [CommandOption("-i|--ignore-case")]
        [Description("Compare case-insensitively.")]
        public bool IgnoreCase { get; set; }

        /// <summary>Gets or sets the timeout in seconds.</summary>
        [CommandOption("-t|--timeout <SECONDS>")]
        [Description("Timeout in seconds.")]
        public int? TimeoutSeconds { get; set; }
    }

    /// <inheritdoc />
    public override async Task<int> ExecuteAsync(CommandContext context, Settings settings, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(settings);

        var (service, manager) = CommandSupport.Create(settings);
        using (manager)
        {
            var result = await service
                .WaitForTextAsync(settings.Session, settings.Text, settings.Row, settings.Column, settings.IgnoreCase, settings.TimeoutSeconds, cancellationToken)
                .ConfigureAwait(false);
            return ScreenCommand.Render(result, settings.Json);
        }
    }
}

/// <summary>Searches the presentation space for text.</summary>
public sealed class SearchTextCommand : AsyncCommand<SearchTextCommand.Settings>
{
    /// <summary>Settings for search-text.</summary>
    public sealed class Settings : SessionSettings
    {
        /// <summary>Gets or sets the text to search for.</summary>
        [CommandArgument(1, "<TEXT>")]
        [Description("Text to search for.")]
        public string Text { get; set; } = string.Empty;

        /// <summary>Gets or sets a value indicating whether to compare case-insensitively.</summary>
        [CommandOption("-i|--ignore-case")]
        [Description("Compare case-insensitively.")]
        public bool IgnoreCase { get; set; }
    }

    /// <inheritdoc />
    public override async Task<int> ExecuteAsync(CommandContext context, Settings settings, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(settings);

        var (service, manager) = CommandSupport.Create(settings);
        using (manager)
        {
            var result = await service
                .SearchTextAsync(settings.Session, settings.Text, settings.IgnoreCase, cancellationToken)
                .ConfigureAwait(false);

            if (settings.Json)
            {
                CommandSupport.WriteJson(result);
                return result.Success ? 0 : 1;
            }

            if (!result.Success)
            {
                return CommandSupport.Fail(result.ErrorMessage);
            }

            Console.WriteLine(result.Found ? $"Found at ({result.Row},{result.Column})." : "Not found.");
            return 0;
        }
    }
}

/// <summary>Reads the cursor position.</summary>
public sealed class GetCursorCommand : AsyncCommand<SessionSettings>
{
    /// <inheritdoc />
    public override async Task<int> ExecuteAsync(CommandContext context, SessionSettings settings, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(settings);

        var (service, manager) = CommandSupport.Create(settings);
        using (manager)
        {
            var result = await service.GetCursorAsync(settings.Session, cancellationToken).ConfigureAwait(false);
            return RenderCursor(result, settings.Json);
        }
    }

    internal static int RenderCursor(CursorResult result, bool json)
    {
        if (json)
        {
            CommandSupport.WriteJson(result);
            return result.Success ? 0 : 1;
        }

        if (!result.Success)
        {
            return CommandSupport.Fail(result.ErrorMessage);
        }

        Console.WriteLine($"{result.Row},{result.Column}");
        return 0;
    }
}

/// <summary>Moves the cursor.</summary>
public sealed class SetCursorCommand : AsyncCommand<SetCursorCommand.Settings>
{
    /// <summary>Settings for set-cursor.</summary>
    public sealed class Settings : SessionSettings
    {
        /// <summary>Gets or sets the 1-based row.</summary>
        [CommandOption("-r|--row <ROW>")]
        [Description("1-based row.")]
        public int Row { get; set; } = 1;

        /// <summary>Gets or sets the 1-based column.</summary>
        [CommandOption("-c|--column <COLUMN>")]
        [Description("1-based column.")]
        public int Column { get; set; } = 1;
    }

    /// <inheritdoc />
    public override async Task<int> ExecuteAsync(CommandContext context, Settings settings, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(settings);

        var (service, manager) = CommandSupport.Create(settings);
        using (manager)
        {
            var result = await service.SetCursorAsync(settings.Session, settings.Row, settings.Column, cancellationToken).ConfigureAwait(false);
            return GetCursorCommand.RenderCursor(result, settings.Json);
        }
    }
}

/// <summary>Transfers a file via IND$FILE.</summary>
public sealed class TransferFileCommand : AsyncCommand<TransferFileCommand.Settings>
{
    /// <summary>Settings for transfer-file.</summary>
    public sealed class Settings : SessionSettings
    {
        /// <summary>Gets or sets the transfer direction.</summary>
        [CommandOption("-d|--direction <DIRECTION>")]
        [Description("Transfer direction: 'send' or 'receive'.")]
        public string Direction { get; set; } = "send";

        /// <summary>Gets or sets the workstation path.</summary>
        [CommandOption("-l|--local-path <PATH>")]
        [Description("Absolute workstation file path.")]
        public string LocalPath { get; set; } = string.Empty;

        /// <summary>Gets or sets the host dataset name.</summary>
        [CommandOption("--host-file <DATASET>")]
        [Description("Host dataset or member name.")]
        public string HostFile { get; set; } = string.Empty;

        /// <summary>Gets or sets emulator transfer options.</summary>
        [CommandOption("-o|--options <OPTIONS>")]
        [Description("Emulator-specific transfer options.")]
        public string? Options { get; set; }

        /// <summary>Gets or sets the timeout in seconds.</summary>
        [CommandOption("-t|--timeout <SECONDS>")]
        [Description("Transfer timeout in seconds.")]
        public int? TimeoutSeconds { get; set; }
    }

    /// <inheritdoc />
    public override async Task<int> ExecuteAsync(CommandContext context, Settings settings, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(settings);

        var (service, manager) = CommandSupport.Create(settings);
        using (manager)
        {
            var result = await service
                .TransferFileAsync(settings.Session, settings.Direction, settings.LocalPath, settings.HostFile, settings.Options, settings.TimeoutSeconds, cancellationToken)
                .ConfigureAwait(false);

            if (settings.Json)
            {
                CommandSupport.WriteJson(result);
                return result.Success ? 0 : 1;
            }

            if (!result.Success)
            {
                return CommandSupport.Fail(result.ErrorMessage);
            }

            Console.WriteLine(result.Message ?? $"Transferred {result.BytesTransferred} bytes.");
            return 0;
        }
    }
}

/// <summary>Executes several steps sequentially from JSON.</summary>
public sealed class BatchCommand : AsyncCommand<BatchCommand.Settings>
{
    /// <summary>Settings for batch.</summary>
    public sealed class Settings : HostSettings
    {
        /// <summary>Gets or sets inline JSON steps.</summary>
        [CommandArgument(0, "[STEPS_JSON]")]
        [Description("JSON array of step objects, or omit to read from --input / stdin.")]
        public string? StepsJson { get; set; }

        /// <summary>Gets or sets the JSON input file.</summary>
        [CommandOption("-i|--input <FILE>")]
        [Description("Path to a JSON file containing the step array, or - for stdin.")]
        public string? InputFile { get; set; }

        /// <summary>Gets or sets a value indicating whether execution continues after errors.</summary>
        [CommandOption("--continue-on-error")]
        [Description("Continue executing remaining steps when a step fails.")]
        public bool ContinueOnError { get; set; }
    }

    /// <inheritdoc />
    public override async Task<int> ExecuteAsync(CommandContext context, Settings settings, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(settings);

        string steps;
        if (!string.IsNullOrWhiteSpace(settings.StepsJson))
        {
            steps = settings.StepsJson;
        }
        else if (!string.IsNullOrWhiteSpace(settings.InputFile) && settings.InputFile != "-")
        {
            steps = await File.ReadAllTextAsync(Path.GetFullPath(settings.InputFile), cancellationToken).ConfigureAwait(false);
        }
        else
        {
            steps = await Console.In.ReadToEndAsync(cancellationToken).ConfigureAwait(false);
        }

        var (service, manager) = CommandSupport.Create(settings);
        using (manager)
        {
            BatchResult result;
            try
            {
                result = await service
                    .BatchAsync(steps, stopOnError: !settings.ContinueOnError, cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is ArgumentException or TerminalException)
            {
                return JsonOutput.WriteBatchError(Console.Out, ex.Message);
            }

            CommandSupport.WriteJson(result);
            return result.Success ? 0 : 1;
        }
    }
}

/// <summary>Proposes a field and supported host command without executing it.</summary>
public sealed class ChooseCommand : AsyncCommand<ChooseCommand.Settings>
{
    /// <summary>Settings for choose.</summary>
    public sealed class Settings : DecisionSessionSettings
    {
        /// <summary>Gets or sets the user's goal.</summary>
        [CommandOption("--goal <GOAL>")]
        [Description("Goal to make a field/action proposal for. Do not include credentials or other secrets.")]
        public string Goal { get; set; } = string.Empty;

        /// <summary>Gets or sets optional JSON field-index to label mappings.</summary>
        [CommandOption("--target-labels <JSON>")]
        [Description("Optional JSON object mapping visible field indexes to non-sensitive labels.")]
        public string? TargetLabelsJson { get; set; }

        /// <summary>Gets or sets a value indicating whether to permit a configured cloud decision endpoint.</summary>
        [CommandOption("--allow-cloud")]
        [Description("Explicitly permit a configured cloud decision endpoint. Default false.")]
        public bool AllowCloud { get; set; }

        /// <summary>Gets or sets the optional JSON array of plan steps.</summary>
        [CommandOption("--steps <JSON>")]
        [Description("Optional JSON array of 1-10 field descriptions (1-200 characters each). Describe which field each step refers to; never include values to type.")]
        public string? StepsJson { get; set; }

        /// <summary>Gets or sets whether to derive target labels from protected screen text.</summary>
        [CommandOption("--auto-labels")]
        [Description("Derive labels locally from protected screen text. These prompt labels are sent to the model. Default false.")]
        public bool AutoLabels { get; set; }
    }

    /// <inheritdoc />
    public override async Task<int> ExecuteAsync(CommandContext context, Settings settings, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(settings);
        var steps = ParsePlanSteps(settings.StepsJson);

        var (service, manager) = CommandSupport.Create(settings);
        using (manager)
        {
            var result = await service
                .HostChooseAsync(
                    settings.Session,
                    settings.Goal,
                    settings.TargetLabelsJson,
                    settings.AllowCloud,
                    steps,
                    cancellationToken,
                    settings.AutoLabels,
                    settings.Model,
                    settings.Account,
                    settings.Escalate)
                .ConfigureAwait(false);

            if (settings.Json)
            {
                CommandSupport.WriteDecisionJson(result);
                return 0;
            }

            if (result is JsonElement element)
            {
                // The persistent session manager returns the untyped result as JSON.
                result = element.TryGetProperty("steps", out _)
                    ? element.Deserialize<HostChoosePlanResult>(ToolInvoker.JsonOptions)!
                    : element.Deserialize<HostChooseResult>(ToolInvoker.JsonOptions)!;
            }

            if (result is HostChoosePlanResult plan)
            {
                Console.WriteLine($"Outcome: {plan.Outcome}");
                foreach (var step in plan.Steps)
                {
                    Console.WriteLine($"Step {step.Step}: {step.Text}");
                    Console.WriteLine($"  Outcome: {step.Outcome}");
                    Console.WriteLine($"  Target: {step.Target ?? "(none)"}");
                    Console.WriteLine($"  Action: {step.Action ?? "(none)"}");
                    Console.WriteLine($"  Target confidence: {step.TargetConfidence?.ToString(CultureInfo.InvariantCulture) ?? "(none)"}");
                    Console.WriteLine($"  Action confidence: {step.ActionConfidence?.ToString(CultureInfo.InvariantCulture) ?? "(none)"}");
                    Console.WriteLine($"  Model: {step.Model ?? plan.Model}");
                }

                Console.WriteLine($"Model: {plan.Model}");
                Console.WriteLine($"Decision time: {plan.DecisionMs.ToString(CultureInfo.InvariantCulture)} ms");
                Console.WriteLine($"Escalations: {plan.Escalations.ToString(CultureInfo.InvariantCulture)}");
                Console.WriteLine($"Input tokens: {plan.InputTokens.ToString(CultureInfo.InvariantCulture)}");
                Console.WriteLine($"Output tokens: {plan.OutputTokens.ToString(CultureInfo.InvariantCulture)}");
                Console.WriteLine($"Timings: {FormatTimings(plan.TimingsMs)}");
            }
            else if (result is HostChooseResult decision)
            {
                Console.WriteLine($"Outcome: {decision.Outcome}");
                Console.WriteLine($"Target: {decision.Target ?? "(none)"}");
                Console.WriteLine($"Action: {decision.Action ?? "(none)"}");
                Console.WriteLine($"Target confidence: {decision.TargetConfidence?.ToString(CultureInfo.InvariantCulture) ?? "(none)"}");
                Console.WriteLine($"Action confidence: {decision.ActionConfidence?.ToString(CultureInfo.InvariantCulture) ?? "(none)"}");
                Console.WriteLine($"Model: {decision.Model}");
                Console.WriteLine($"Decision time: {decision.DecisionMs.ToString(CultureInfo.InvariantCulture)} ms");
                Console.WriteLine($"Escalated: {decision.Escalated}");
                Console.WriteLine($"Input tokens: {decision.InputTokens.ToString(CultureInfo.InvariantCulture)}");
                Console.WriteLine($"Output tokens: {decision.OutputTokens.ToString(CultureInfo.InvariantCulture)}");
                Console.WriteLine($"Timings: {FormatTimings(decision.TimingsMs)}");
            }
            else
            {
                throw new InvalidOperationException("The choose command returned an unsupported result type.");
            }

            Console.WriteLine("Proposal only; no host command was executed.");
            return 0;
        }
    }

    private static string FormatTimings(IReadOnlyDictionary<string, long> timingsMs)
        => string.Join(", ", timingsMs.Select(pair => string.Create(CultureInfo.InvariantCulture, $"{pair.Key} {pair.Value} ms")));

    /// <summary>Executes a caller-authored multi-screen plan.</summary>
    public sealed class RunCommand : AsyncCommand<RunCommand.Settings>
    {
        /// <summary>Settings for run.</summary>
        public sealed class Settings : DecisionSessionSettings
        {
            /// <summary>Gets or sets the user's goal.</summary>
            [CommandOption("--goal <GOAL>")]
            [Description("Goal for the plan. Do not include credentials or secrets.")]
            public string Goal { get; set; } = string.Empty;

            /// <summary>Gets or sets the JSON plan.</summary>
            [CommandOption("--steps <JSON>")]
            [Description("JSON array of field steps {\"text\":\"description\",\"value\":\"slot\"} and key steps {\"text\":\"description\",\"keys\":\"[[enter]]\"}.")]
            public string Steps { get; set; } = string.Empty;

            /// <summary>Gets or sets the JSON value slots.</summary>
            [CommandOption("--values <JSON>")]
            [Description("JSON object mapping slot names to actual text. Values are used locally and never sent to the model.")]
            public string Values { get; set; } = string.Empty;

            /// <summary>Gets or sets optional target labels.</summary>
            [CommandOption("--target-labels <JSON>")]
            [Description("Optional JSON object mapping visible field indexes to non-sensitive labels.")]
            public string? TargetLabelsJson { get; set; }

            /// <summary>Gets or sets whether to derive labels from protected screen text.</summary>
            [CommandOption("--auto-labels")]
            [Description("Derive labels locally from protected screen text. These prompt labels are sent to the model. Default false.")]
            public bool AutoLabels { get; set; }

            /// <summary>Gets or sets whether a configured cloud decision endpoint is permitted.</summary>
            [CommandOption("--allow-cloud")]
            [Description("Explicitly permit a configured cloud decision endpoint. Default false.")]
            public bool AllowCloud { get; set; }
        }

        /// <inheritdoc />
        public override async Task<int> ExecuteAsync(CommandContext context, Settings settings, CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(settings);
            var (service, manager) = CommandSupport.Create(settings);
            using (manager)
            {
                var result = await service.HostRunAsync(
                    settings.Session,
                    settings.Goal,
                    settings.Steps,
                    settings.Values,
                    settings.TargetLabelsJson,
                    settings.AllowCloud,
                    settings.AutoLabels,
                    cancellationToken,
                    settings.Model,
                    settings.Account,
                    settings.Escalate).ConfigureAwait(false);

                if (settings.Json)
                {
                    CommandSupport.WriteJson(result);
                    return result.Success ? 0 : 1;
                }

                Console.WriteLine($"Success: {result.Success}");
                foreach (var step in result.Steps)
                {
                    Console.WriteLine($"Step {step.Step}: {step.Text}");
                    Console.WriteLine($"  Outcome: {step.Outcome}");
                    Console.WriteLine($"  Action: {step.Action ?? "(none)"}");
                    Console.WriteLine($"  Field index: {step.FieldIndex?.ToString(CultureInfo.InvariantCulture) ?? "(none)"}");
                    Console.WriteLine($"  Model: {step.Model ?? "(none)"}");
                    Console.WriteLine($"  Decision time: {step.DecisionMs.ToString(CultureInfo.InvariantCulture)} ms");
                    Console.WriteLine($"  Tokens: {step.InputTokens.ToString(CultureInfo.InvariantCulture)} in / {step.OutputTokens.ToString(CultureInfo.InvariantCulture)} out");
                    Console.WriteLine($"  Execution time: {step.ExecutionMs.ToString(CultureInfo.InvariantCulture)} ms");
                    if (step.ErrorMessage is not null)
                    {
                        Console.WriteLine($"  Error: {step.ErrorMessage}");
                    }
                }

                Console.WriteLine($"Final screen: {result.FinalScreen.Rows}x{result.FinalScreen.Columns}, {result.FinalScreen.Fields.Count} fields; no field values included.");
                Console.WriteLine($"Decision time: {result.DecisionMs.ToString(CultureInfo.InvariantCulture)} ms");
                Console.WriteLine($"Tokens: {result.InputTokens.ToString(CultureInfo.InvariantCulture)} in / {result.OutputTokens.ToString(CultureInfo.InvariantCulture)} out");
                return result.Success ? 0 : 1;
            }
        }
    }

    private static string[]? ParsePlanSteps(string? json)
    {
        if (json is null)
        {
            return null;
        }

        try
        {
            using var document = JsonDocument.Parse(json);
            if (document.RootElement.ValueKind != JsonValueKind.Array)
            {
                throw new ArgumentException("--steps must be a JSON array of strings.", nameof(json));
            }

            var steps = new List<string>();
            foreach (var item in document.RootElement.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.String)
                {
                    throw new ArgumentException("--steps must be a JSON array of strings.", nameof(json));
                }

                steps.Add(item.GetString()!);
            }

            return steps.ToArray();
        }
        catch (JsonException ex)
        {
            throw new ArgumentException("--steps must be a valid JSON array of strings.", nameof(json), ex);
        }
    }
}

/// <summary>Runs steps one at a time, deciding each against the current screen.</summary>
public sealed class RunStepsCommand : AsyncCommand<RunStepsCommand.Settings>
{
    /// <summary>Settings for run-steps.</summary>
    public sealed class Settings : DecisionSessionSettings
    {
        /// <summary>Gets or sets the user's goal.</summary>
        [CommandOption("--goal <GOAL>")]
        [Description("Goal for the run. Do not include credentials or other secrets.")]
        public string Goal { get; set; } = string.Empty;

        /// <summary>Gets or sets the step texts.</summary>
        [CommandOption("--step <TEXT>")]
        [Description("A step (1-200 characters), sent to the model. Repeat for several steps; they run before --steps-json steps.")]
        public string[]? Steps { get; set; }

        /// <summary>Gets or sets the steps JSON file, or - for standard input.</summary>
        [CommandOption("--steps-json <FILE>")]
        [Description("File (or - for stdin) with a JSON array of steps: strings or {\"text\":\"...\",\"args\":{\"text\":\"value to type\",\"keys\":\"[[enter]]\"}}. Args stay local.")]
        public string? StepsJson { get; set; }

        /// <summary>Gets or sets the caller-approved operations for a bounded run.</summary>
        [CommandOption("--allowed <JSON>")]
        [Description("Instead of steps: 1-20 approved {label,action,args} operations (read_field, set_cursor, write_field). Only labels, actions and goal go to the model.")]
        public string? Allowed { get; set; }

        /// <summary>Gets or sets a value indicating whether to permit a configured cloud decision endpoint.</summary>
        [CommandOption("--allow-cloud")]
        [Description("Explicitly permit a configured cloud decision endpoint. Default false.")]
        public bool AllowCloud { get; set; }

        /// <summary>Gets or sets the confidence threshold.</summary>
        [CommandOption("--threshold <THRESHOLD>")]
        [Description("Confidence threshold 0.5-1. Default 0.75.")]
        public double Threshold { get; set; } = 0.75;

        /// <summary>Gets or sets whether to derive target labels from protected screen text.</summary>
        [CommandOption("--auto-labels")]
        [Description("Derive labels locally from protected screen text. These prompt labels are sent to the model. Default false.")]
        public bool AutoLabels { get; set; }
    }

    /// <inheritdoc />
    public override async Task<int> ExecuteAsync(CommandContext context, Settings settings, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(settings);
        if (settings.Allowed is not null && (settings.Steps is { Length: > 0 } || settings.StepsJson is not null || settings.AutoLabels))
            throw new ArgumentException("Use --allowed instead of --step, --steps-json and --auto-labels.");
        var stepsJson = settings.StepsJson switch
        {
            null => null,
            "-" => await Console.In.ReadToEndAsync(cancellationToken).ConfigureAwait(false),
            var path => await File.ReadAllTextAsync(Path.GetFullPath(path), cancellationToken).ConfigureAwait(false),
        };
        var stepTexts = settings.Steps ?? [];
        if (stepTexts.Length == 0 && stepsJson is null && settings.Allowed is null)
        {
            throw new ArgumentException("Pass at least one --step or --steps-json.");
        }

        var steps = settings.Allowed is null ? JsonOutput.CombineSteps(stepTexts, stepsJson) : null;
        var (service, manager) = CommandSupport.Create(settings);
        using (manager)
        {
            var result = await service.HostRunStepsAsync(
                settings.Session,
                settings.Goal,
                steps,
                settings.AllowCloud,
                settings.Threshold,
                settings.AutoLabels,
                settings.Model,
                settings.Account,
                settings.Escalate,
                settings.Allowed,
                cancellationToken).ConfigureAwait(false);

            CommandSupport.WriteDecisionJson(result);
            return result.Outcome == "completed" ? 0 : 1;
        }
    }
}

/// <summary>Asks the decision model whether an expectation holds for the current screen.</summary>
public sealed class VerifyCommand : AsyncCommand<VerifyCommand.Settings>
{
    /// <summary>Settings for verify.</summary>
    public sealed class Settings : DecisionSessionSettings
    {
        /// <summary>Gets or sets the expectation.</summary>
        [CommandOption("--expect <TEXT>")]
        [Description("What should be true about the current screen (at most 500 characters). The visible screen text is sent to the model.")]
        public string Expect { get; set; } = string.Empty;

        /// <summary>Gets or sets a value indicating whether to permit a configured cloud decision endpoint.</summary>
        [CommandOption("--allow-cloud")]
        [Description("Explicitly permit a configured cloud decision endpoint. Default false.")]
        public bool AllowCloud { get; set; }

        /// <summary>Gets or sets the probability threshold.</summary>
        [CommandOption("--threshold <THRESHOLD>")]
        [Description("Probability threshold 0.5-1 for verified or not-verified. Default 0.75.")]
        public double Threshold { get; set; } = 0.75;
    }

    /// <inheritdoc />
    public override async Task<int> ExecuteAsync(CommandContext context, Settings settings, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(settings);
        var (service, manager) = CommandSupport.Create(settings);
        using (manager)
        {
            var result = await service.HostVerifyAsync(
                settings.Session,
                settings.Expect,
                settings.AllowCloud,
                settings.Threshold,
                settings.Model,
                settings.Account,
                settings.Escalate,
                cancellationToken).ConfigureAwait(false);

            CommandSupport.WriteDecisionJson(result);
            return 0;
        }
    }
}
