using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using HostMcp.Core.Models;
using HostMcp.Core.Terminal;
using LocalDecisions;

namespace HostMcp.Core.Services;

/// <summary>
/// Default <see cref="IHostTerminalService"/> implementation.
/// </summary>
/// <remarks>
/// Synchronization is applied here, not in the tools: every method that can change host state
/// funnels through <see cref="ReadySynchronizer"/>, so the "send an AID key, then read the screen
/// too early" failure mode cannot be reintroduced by adding a new tool.
/// </remarks>
public sealed class HostTerminalService : IHostTerminalService
{
    private const int DefaultTransferTimeoutSeconds = 300;
    private static readonly string[] DecisionActions =
    [
        "get_screen",
        "read_field",
        "write_field",
        "get_text",
        "set_text",
        "send_keys",
        "wait_for_ready",
        "wait_for_text",
        "search_text",
        "get_cursor",
        "set_cursor",
    ];

    private static readonly Dictionary<string, string> DecisionActionDescriptions = new(StringComparer.Ordinal)
    {
        ["get_screen"] = "read the whole screen",
        ["read_field"] = "read the value of one input field (what it currently shows)",
        ["write_field"] = "type, enter or fill in a value in an input field (the normal way to type)",
        ["get_text"] = "read text at a screen position",
        ["set_text"] = "type at an exact row and column, only when no input field applies",
        ["send_keys"] = "press keys such as Enter, PF keys or Clear",
        ["wait_for_ready"] = "wait until the host accepts input",
        ["wait_for_text"] = "wait until a text appears",
        ["search_text"] = "find where a text appears on screen",
        ["get_cursor"] = "read the cursor position",
        ["set_cursor"] = "move the cursor to a field or position",
    };

    private const string KeyboardTarget = "keyboard";
    private const string KeyboardTargetLabel =
        "the keyboard itself (for key presses such as Enter, PF keys or Clear that act on the whole screen, not one field)";

    private const int MaxVerifyStateBytes = 8 * 1024;

    private static readonly string[] RunStepActions = ["write_field", "read_field", "set_cursor", "send_keys"];

    private static readonly Dictionary<string, string> RunStepActionDescriptions = new(StringComparer.Ordinal)
    {
        ["write_field"] = "type, enter or fill in a value in an input field (the normal way to type)",
        ["read_field"] = "read the value of one input field (what it currently shows)",
        ["set_cursor"] = "move the cursor to a field",
        ["send_keys"] = "press keys such as Enter, PF keys or Clear",
    };

    private readonly TerminalSessionManager _manager;
    private readonly ReadySynchronizer _sync;
    private readonly TerminalOptions _options;

    /// <summary>Initializes a new instance of the <see cref="HostTerminalService"/> class.</summary>
    /// <param name="manager">Session manager.</param>
    /// <param name="options">Configuration.</param>
    /// <param name="synchronizer">Optional synchronizer override (used by tests).</param>
    public HostTerminalService(TerminalSessionManager manager, TerminalOptions options, ReadySynchronizer? synchronizer = null)
    {
        ArgumentNullException.ThrowIfNull(manager);
        ArgumentNullException.ThrowIfNull(options);
        options.Validate();

        _manager = manager;
        _options = options;
        _sync = synchronizer ?? new ReadySynchronizer(options);
    }

    /// <summary>JSON options used for batch step parsing and result rendering.</summary>
    public static JsonSerializerOptions JsonOptions { get; } = new()
    {
        PropertyNameCaseInsensitive = true,
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
    };

    /// <inheritdoc />
    public async Task<ListSessionsResult> ListSessionsAsync(string? provider = null, CancellationToken cancellationToken = default)
    {
        var resolved = await _manager.ResolveProviderAsync(provider, cancellationToken).ConfigureAwait(false);
        var sessions = await resolved.ListSessionsAsync(cancellationToken).ConfigureAwait(false);
        return new ListSessionsResult(resolved.Name, sessions);
    }

    /// <inheritdoc />
    public async Task<ConnectResult> ConnectSessionAsync(string session, string? provider = null, CancellationToken cancellationToken = default)
    {
        var connected = await _manager.ConnectAsync(session, provider, cancellationToken).ConfigureAwait(false);
        return new ConnectResult(connected.SessionName, connected.ProviderName, connected.Rows, connected.Columns);
    }

    /// <inheritdoc />
    public Task<ToolResult> DisconnectSessionAsync(string session, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(session);
        cancellationToken.ThrowIfCancellationRequested();

        return Task.FromResult(_manager.Disconnect(session)
            ? ToolResult.Ok
            : new ToolResult(false, string.Create(CultureInfo.InvariantCulture, $"Session '{session}' was not open.")));
    }

    /// <inheritdoc />
    public async Task<ScreenResult> GetScreenAsync(string session, CancellationToken cancellationToken = default)
    {
        var terminal = await _manager.GetOrConnectAsync(session, cancellationToken).ConfigureAwait(false);
        var screen = await terminal.GetScreenAsync(cancellationToken).ConfigureAwait(false);
        return ScreenResult.From(terminal.SessionName, screen);
    }

    /// <inheritdoc />
    public async Task<FieldResult> ReadFieldAsync(
        string session,
        int? fieldIndex = null,
        int? row = null,
        int? column = null,
        CancellationToken cancellationToken = default)
    {
        var terminal = await _manager.GetOrConnectAsync(session, cancellationToken).ConfigureAwait(false);
        var screen = await terminal.GetScreenAsync(cancellationToken).ConfigureAwait(false);
        var field = ResolveField(screen, fieldIndex, row, column);
        return new FieldResult(terminal.SessionName, FieldDto.From(field));
    }

    /// <inheritdoc />
    public async Task<FieldResult> WriteFieldAsync(
        string session,
        string text,
        int? fieldIndex = null,
        int? row = null,
        int? column = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(text);

        var terminal = await _manager.GetOrConnectAsync(session, cancellationToken).ConfigureAwait(false);
        await _sync.WaitForReadyAsync(terminal, cancellationToken: cancellationToken).ConfigureAwait(false);

        var screen = await terminal.GetScreenAsync(cancellationToken).ConfigureAwait(false);
        var field = ResolveField(screen, fieldIndex, row, column);

        if (field.IsProtected)
        {
            throw new TerminalException(string.Create(
                CultureInfo.InvariantCulture,
                $"Field {field.Index} at row {field.Row}, column {field.Column} is protected and cannot be written."));
        }

        var value = text.Length > field.Length ? text[..field.Length] : text.PadRight(field.Length);
        await terminal.SetTextAsync(field.Row, field.Column, value, cancellationToken).ConfigureAwait(false);

        var after = await terminal.GetScreenAsync(cancellationToken).ConfigureAwait(false);
        var updated = after.Fields.FirstOrDefault(f => f.Index == field.Index) ?? field with { Text = value };
        return new FieldResult(terminal.SessionName, FieldDto.From(updated));
    }

    /// <inheritdoc />
    public async Task<TextResult> GetTextAsync(string session, int row, int column, int length, CancellationToken cancellationToken = default)
    {
        var terminal = await _manager.GetOrConnectAsync(session, cancellationToken).ConfigureAwait(false);
        var text = await terminal.GetTextAsync(row, column, length, cancellationToken).ConfigureAwait(false);
        return new TextResult(terminal.SessionName, row, column, text);
    }

    /// <inheritdoc />
    public async Task<TextResult> SetTextAsync(string session, int row, int column, string text, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(text);

        var terminal = await _manager.GetOrConnectAsync(session, cancellationToken).ConfigureAwait(false);
        await _sync.WaitForReadyAsync(terminal, cancellationToken: cancellationToken).ConfigureAwait(false);
        await terminal.SetTextAsync(row, column, text, cancellationToken).ConfigureAwait(false);
        return new TextResult(terminal.SessionName, row, column, text);
    }

    /// <inheritdoc />
    public async Task<ScreenResult> SendKeysAsync(
        string session,
        string keys,
        bool waitForReady = true,
        int? timeoutSeconds = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(keys);

        var terminal = await _manager.GetOrConnectAsync(session, cancellationToken).ConfigureAwait(false);
        var parsed = MnemonicParser.Parse(keys);

        // Never type into a locked keyboard: the host discards those keystrokes silently.
        await _sync.WaitForReadyAsync(terminal, ToTimeout(timeoutSeconds), cancellationToken).ConfigureAwait(false);
        await terminal.SendKeysAsync(parsed, cancellationToken).ConfigureAwait(false);

        if (waitForReady)
        {
            await _sync.WaitForReadyAsync(terminal, ToTimeout(timeoutSeconds), cancellationToken).ConfigureAwait(false);
        }

        var screen = await terminal.GetScreenAsync(cancellationToken).ConfigureAwait(false);
        return ScreenResult.From(terminal.SessionName, screen);
    }

    /// <inheritdoc />
    public async Task<WaitResult> WaitForReadyAsync(string session, int? timeoutSeconds = null, CancellationToken cancellationToken = default)
    {
        var terminal = await _manager.GetOrConnectAsync(session, cancellationToken).ConfigureAwait(false);
        var stopwatch = Stopwatch.StartNew();
        var oia = await _sync.WaitForReadyAsync(terminal, ToTimeout(timeoutSeconds), cancellationToken).ConfigureAwait(false);
        return new WaitResult(terminal.SessionName, stopwatch.ElapsedMilliseconds, OiaDto.From(oia));
    }

    /// <inheritdoc />
    public async Task<ScreenResult> WaitForTextAsync(
        string session,
        string text,
        int? row = null,
        int? column = null,
        bool ignoreCase = false,
        int? timeoutSeconds = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(text);

        var terminal = await _manager.GetOrConnectAsync(session, cancellationToken).ConfigureAwait(false);
        var comparison = ignoreCase ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        var exact = row.HasValue && column.HasValue;

        var description = exact
            ? string.Create(CultureInfo.InvariantCulture, $"'{text}' at row {row}, column {column}")
            : string.Create(CultureInfo.InvariantCulture, $"'{text}' anywhere on the screen");

        var screen = await _sync.WaitForScreenAsync(
            terminal,
            s => exact
                ? IsTextAt(s, row!.Value, column!.Value, text, comparison)
                : s.Buffer.Contains(text, comparison),
            description,
            timeoutSeconds.HasValue ? TimeSpan.FromSeconds(timeoutSeconds.Value) : _options.WaitForTextTimeout,
            cancellationToken).ConfigureAwait(false);

        return ScreenResult.From(terminal.SessionName, screen);
    }

    /// <inheritdoc />
    public async Task<SearchResult> SearchTextAsync(string session, string text, bool ignoreCase = false, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(text);

        var terminal = await _manager.GetOrConnectAsync(session, cancellationToken).ConfigureAwait(false);
        var screen = await terminal.GetScreenAsync(cancellationToken).ConfigureAwait(false);
        var match = screen.Find(text, ignoreCase);

        return match is null
            ? new SearchResult(terminal.SessionName, false)
            : new SearchResult(terminal.SessionName, true, match.Row, match.Column);
    }

    /// <inheritdoc />
    public async Task<CursorResult> GetCursorAsync(string session, CancellationToken cancellationToken = default)
    {
        var terminal = await _manager.GetOrConnectAsync(session, cancellationToken).ConfigureAwait(false);
        var cursor = await terminal.GetCursorAsync(cancellationToken).ConfigureAwait(false);
        return new CursorResult(terminal.SessionName, cursor.Row, cursor.Column);
    }

    /// <inheritdoc />
    public async Task<CursorResult> SetCursorAsync(string session, int row, int column, CancellationToken cancellationToken = default)
    {
        var terminal = await _manager.GetOrConnectAsync(session, cancellationToken).ConfigureAwait(false);
        await _sync.WaitForReadyAsync(terminal, cancellationToken: cancellationToken).ConfigureAwait(false);
        await terminal.SetCursorAsync(row, column, cancellationToken).ConfigureAwait(false);
        return new CursorResult(terminal.SessionName, row, column);
    }

    /// <inheritdoc />
    public async Task<TransferResult> TransferFileAsync(
        string session,
        string direction,
        string localPath,
        string hostFile,
        string? options = null,
        int? timeoutSeconds = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(direction);
        ArgumentException.ThrowIfNullOrWhiteSpace(localPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(hostFile);

        var parsedDirection = direction.ToLowerInvariant() switch
        {
            "send" or "put" or "upload" => FileTransferDirection.Send,
            "receive" or "get" or "download" => FileTransferDirection.Receive,
            _ => throw new ArgumentException(
                string.Create(CultureInfo.InvariantCulture, $"Unknown transfer direction '{direction}'. Use 'send' or 'receive'."),
                nameof(direction)),
        };

        if (!Path.IsPathFullyQualified(localPath))
        {
            throw new ArgumentException(
                string.Create(CultureInfo.InvariantCulture, $"'{localPath}' is not an absolute Windows path."),
                nameof(localPath));
        }

        var terminal = await _manager.GetOrConnectAsync(session, cancellationToken).ConfigureAwait(false);
        await _sync.WaitForReadyAsync(terminal, cancellationToken: cancellationToken).ConfigureAwait(false);

        var request = new FileTransferRequest(
            parsedDirection,
            localPath,
            hostFile,
            options,
            TimeSpan.FromSeconds(timeoutSeconds ?? DefaultTransferTimeoutSeconds));

        var result = await terminal.TransferFileAsync(request, cancellationToken).ConfigureAwait(false);
        return new TransferResult(
            terminal.SessionName,
            result.BytesTransferred,
            result.Message,
            result.Success,
            result.Success ? null : result.Message ?? "File transfer failed.");
    }

    /// <inheritdoc />
    public async Task<BatchResult> BatchAsync(string steps, bool stopOnError = true, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(steps);

        List<Dictionary<string, JsonElement>>? parsed;
        try
        {
            parsed = JsonSerializer.Deserialize<List<Dictionary<string, JsonElement>>>(steps, JsonOptions);
        }
        catch (JsonException ex)
        {
            throw new ArgumentException($"'steps' is not a valid JSON array of step objects: {ex.Message}", nameof(steps), ex);
        }

        if (parsed is null || parsed.Count == 0)
        {
            throw new ArgumentException("'steps' must be a non-empty JSON array of step objects.", nameof(steps));
        }

        var results = new List<BatchStepResult>(parsed.Count);
        var overallSuccess = true;
        string? firstError = null;

        for (var i = 0; i < parsed.Count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var step = parsed[i];
            var tool = GetString(step, "tool") ?? string.Empty;

            try
            {
                var result = await ExecuteStepAsync(tool, step, cancellationToken).ConfigureAwait(false);
                results.Add(new BatchStepResult(i, tool, result.Success, result, result.ErrorMessage));

                if (!result.Success)
                {
                    overallSuccess = false;
                    firstError ??= result.ErrorMessage;
                    if (stopOnError)
                    {
                        break;
                    }
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                overallSuccess = false;
                firstError ??= string.Create(CultureInfo.InvariantCulture, $"Step {i} ({tool}) failed: {ex.Message}");
                results.Add(new BatchStepResult(i, tool, false, null, ex.Message));
                if (stopOnError)
                {
                    break;
                }
            }
        }

        return new BatchResult(results, results.Count, overallSuccess, firstError);
    }

    /// <inheritdoc />
    public async Task<object> HostChooseAsync(
        string session,
        string goal,
        string? targetLabelsJson = null,
        bool allowCloud = false,
        string[]? steps = null,
        CancellationToken cancellationToken = default,
        bool autoLabels = false,
        string? model = null,
        string? account = null,
        string? escalate = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(session);
        ArgumentException.ThrowIfNullOrWhiteSpace(goal);

        var total = Stopwatch.StartNew();
        using var overrides = LocalDecision.Override(model, account, escalate);
        LocalDecision.EnsureEnabled(allowCloud, prefetch: true);
        if (steps is not null)
        {
            ValidateDecisionPlanSteps(steps);
        }

        var phase = Stopwatch.StartNew();
        var terminal = await _manager.GetOrConnectAsync(session, cancellationToken).ConfigureAwait(false);
        var screen = await terminal.GetScreenAsync(cancellationToken).ConfigureAwait(false);
        var targets = CreateDecisionTargets(screen, targetLabelsJson, autoLabels);
        var collectMs = phase.ElapsedMilliseconds;

        phase.Restart();
        if (steps is not null)
        {
            var plan = await LocalDecision.ChoosePlanAsync(
                goal,
                "terminal field",
                targets,
                DecisionActions,
                steps,
                allowCloud,
                actionDescriptions: DecisionActionDescriptions,
                cancellationToken: cancellationToken).ConfigureAwait(false);
            return HostChoosePlanResult.From(plan, DecisionTimings(collectMs, phase.ElapsedMilliseconds, total.ElapsedMilliseconds));
        }

        var decision = await LocalDecision.ChooseAsync(
            goal,
            "terminal field",
            targets,
            DecisionActions,
            allowCloud,
            actionDescriptions: DecisionActionDescriptions,
            cancellationToken: cancellationToken).ConfigureAwait(false);
        return HostChooseResult.From(decision, DecisionTimings(collectMs, phase.ElapsedMilliseconds, total.ElapsedMilliseconds));
    }

    /// <inheritdoc />
    public async Task<RunResult> HostRunStepsAsync(
        string session,
        string goal,
        string? steps = null,
        bool allowCloud = false,
        double threshold = 0.75,
        bool autoLabels = false,
        string? model = null,
        string? account = null,
        string? escalate = null,
        string? allowed = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(session);
        ArgumentException.ThrowIfNullOrWhiteSpace(goal);

        using var overrides = LocalDecision.Override(model, account, escalate);
        LocalDecision.EnsureEnabled(allowCloud, prefetch: true);
        if (allowed is not null)
        {
            if (steps is not null || autoLabels)
                throw new ArgumentException("Use allowed instead of steps and auto-labels.");

            var connection = await _manager.GetOrConnectAsync(session, cancellationToken).ConfigureAwait(false);
            var original = await connection.GetScreenAsync(cancellationToken).ConfigureAwait(false);
            var expected = original.Buffer.ToCharArray();
            return await LocalDecision.RunAllowedAsync(goal, allowed, operation => ValidateAllowedField(operation, original), async (operation, token) =>
            {
                try
                {
                    var index = operation.Args.GetProperty("fieldIndex").GetInt32();
                    var field = original.Fields.Single(f => f.Index == index);
                    if (operation.Action != "read_field")
                        await _sync.WaitForReadyAsync(connection, cancellationToken: token).ConfigureAwait(false);

                    // Check after waiting. Re-resolving the index in WriteFieldAsync could target a different screen.
                    var current = await connection.GetScreenAsync(token).ConfigureAwait(false);
                    var target = current.Fields.SingleOrDefault(f => f.Index == index);
                    if (target is null || target with { Text = field.Text } != field ||
                        current.Rows != original.Rows || current.Columns != original.Columns ||
                        !current.Buffer.AsSpan().SequenceEqual(expected))
                        throw new StaleTargetException("The approved screen or field changed.");

                    if (operation.Action == "read_field")
                        return new HostRunStepActionResult(index, Text: target.TrimmedText);
                    if (operation.Action == "set_cursor")
                    {
                        await connection.SetCursorAsync(field.Row, field.Column, token).ConfigureAwait(false);
                        return new HostRunStepActionResult(index, field.Row, field.Column);
                    }

                    var text = operation.Args.GetProperty("text").GetString()!.PadRight(field.Length);
                    var offset = CoordinateMapper.ToOffset(field.Row, field.Column, original.Rows, original.Columns);
                    text.CopyTo(0, expected, offset, text.Length);
                    await connection.SetTextAsync(field.Row, field.Column, text, token).ConfigureAwait(false);
                    return new HostRunStepActionResult(index);
                }
                catch (TerminalException ex)
                {
                    throw new InvalidOperationException(ex.Message, ex);
                }
            }, allowCloud, threshold, cancellationToken).ConfigureAwait(false);
        }

        ArgumentNullException.ThrowIfNull(steps);
        var runSteps = ParseRunStepInputs(steps);

        var terminal = await _manager.GetOrConnectAsync(session, cancellationToken).ConfigureAwait(false);
        ScreenModel? observed = null;

        async Task<RunObservation> ObserveAsync(CancellationToken token)
        {
            observed = await terminal.GetScreenAsync(token).ConfigureAwait(false);
            var targets = CreateDecisionTargets(observed, null, autoLabels);
            if (targets.Count < 50)
            {
                targets.Add(KeyboardTarget, KeyboardTargetLabel);
            }

            return new RunObservation(targets, RunStepActions, ScreenSignature(observed));
        }

        Task<object?> ActAsync(RunStepInput step, string target, string action, CancellationToken token)
            => ExecuteRunStepAsync(session, observed!, step, target, action, token);

        return await LocalDecision.RunAsync(
            goal,
            "terminal field",
            runSteps,
            ObserveAsync,
            ActAsync,
            allowCloud,
            threshold,
            RunStepActionDescriptions,
            cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<HostVerifyResult> HostVerifyAsync(
        string session,
        string expectation,
        bool allowCloud = false,
        double threshold = 0.75,
        string? model = null,
        string? account = null,
        string? escalate = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(session);
        ArgumentException.ThrowIfNullOrWhiteSpace(expectation);

        var total = Stopwatch.StartNew();
        using var overrides = LocalDecision.Override(model, account, escalate);
        LocalDecision.EnsureEnabled(allowCloud, prefetch: true);

        var phase = Stopwatch.StartNew();
        var terminal = await _manager.GetOrConnectAsync(session, cancellationToken).ConfigureAwait(false);
        var screen = await terminal.GetScreenAsync(cancellationToken).ConfigureAwait(false);
        var observedState = CreateVerifyState(screen);
        var collectMs = phase.ElapsedMilliseconds;

        phase.Restart();
        var result = await LocalDecision.VerifyAsync(
            expectation,
            "screen",
            observedState,
            allowCloud,
            threshold,
            cancellationToken).ConfigureAwait(false);
        return HostVerifyResult.From(result, DecisionTimings(collectMs, phase.ElapsedMilliseconds, total.ElapsedMilliseconds));
    }

    /// <inheritdoc />
    public async Task<HostRunResult> HostRunAsync(
            string session,
            string goal,
            string steps,
            string values,
            string? targetLabelsJson = null,
            bool allowCloud = false,
            bool autoLabels = false,
            CancellationToken cancellationToken = default,
            string? model = null,
            string? account = null,
            string? escalate = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(session);
        ArgumentException.ThrowIfNullOrWhiteSpace(goal);
        using var overrides = LocalDecision.Override(model, account, escalate);
        LocalDecision.EnsureEnabled(allowCloud, prefetch: true);

        var parsedSteps = ParseRunSteps(steps);
        var valueSlots = ParseRunValues(values);
        foreach (var runStep in parsedSteps.Where(step => step.ValueSlot is not null))
        {
            if (!valueSlots.ContainsKey(runStep.ValueSlot!))
            {
                throw new ArgumentException($"No value was supplied for slot '{runStep.ValueSlot}'.", nameof(values));
            }
        }

        var terminal = await _manager.GetOrConnectAsync(session, cancellationToken).ConfigureAwait(false);
        var screen = await terminal.GetScreenAsync(cancellationToken).ConfigureAwait(false);
        var resultSteps = new List<HostRunStepResult>(parsedSteps.Count);
        var totalDecisionMs = 0L;
        var totalInputTokens = 0;
        var totalOutputTokens = 0;
        var index = 0;
        var succeeded = true;

        while (index < parsedSteps.Count)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var segmentEnd = index;
            while (segmentEnd < parsedSteps.Count)
            {
                var candidate = parsedSteps[segmentEnd];
                if (candidate.Keys is not null && MnemonicParser.Parse(candidate.Keys).Any(key => key.IsAidKey))
                {
                    segmentEnd++;
                    break;
                }

                segmentEnd++;
            }

            var fieldIndexes = Enumerable.Range(index, segmentEnd - index)
                .Where(stepIndex => parsedSteps[stepIndex].Keys is null)
                .ToArray();
            var executeFrom = index;
            while (executeFrom < segmentEnd &&
                parsedSteps[executeFrom].Keys is { } leadingKeys &&
                !MnemonicParser.Parse(leadingKeys).Any(key => key.IsAidKey))
            {
                var leadingStep = parsedSteps[executeFrom];
                var execution = Stopwatch.StartNew();
                try
                {
                    _ = await SendKeysAsync(
                        session,
                        leadingKeys,
                        waitForReady: false,
                        cancellationToken: cancellationToken).ConfigureAwait(false);
                    execution.Stop();
                    resultSteps.Add(new HostRunStepResult(
                        executeFrom + 1,
                        leadingStep.Text,
                        "executed",
                        "send_keys",
                        null,
                        null,
                        0,
                        0,
                        0,
                        execution.ElapsedMilliseconds));
                    executeFrom++;
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    execution.Stop();
                    resultSteps.Add(new HostRunStepResult(
                        executeFrom + 1,
                        leadingStep.Text,
                        "failed",
                        "send_keys",
                        null,
                        null,
                        0,
                        0,
                        0,
                        execution.ElapsedMilliseconds,
                        ex.Message));
                    AppendNotRunSteps(resultSteps, parsedSteps, executeFrom);
                    succeeded = false;
                    break;
                }
            }

            if (!succeeded)
            {
                break;
            }

            if (executeFrom > index && fieldIndexes.Length > 0)
            {
                screen = await terminal.GetScreenAsync(cancellationToken).ConfigureAwait(false);
            }

            PlanResult? plan = null;
            var decisionWall = Stopwatch.StartNew();
            if (fieldIndexes.Length > 0)
            {
                try
                {
                    var targets = CreateDecisionTargets(screen, targetLabelsJson, autoLabels);
                    plan = await LocalDecision.ChoosePlanAsync(
                        goal,
                        "terminal field",
                        targets,
                        ["write_field", "read_field", "set_cursor"],
                        fieldIndexes.Select(stepIndex => parsedSteps[stepIndex].Text).ToArray(),
                        allowCloud,
                        actionDescriptions: new Dictionary<string, string>(StringComparer.Ordinal)
                        {
                            ["write_field"] = "type the value stored in this step's local slot into a field",
                            ["read_field"] = "read the value of one input field (what it currently shows)",
                            ["set_cursor"] = "move the cursor to a field",
                        },
                        cancellationToken: cancellationToken).ConfigureAwait(false);
                    decisionWall.Stop();
                    totalDecisionMs += plan.DecisionMs;
                    totalInputTokens += plan.InputTokens;
                    totalOutputTokens += plan.OutputTokens;
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    decisionWall.Stop();
                    totalDecisionMs += decisionWall.ElapsedMilliseconds;
                    var failedStepIndex = fieldIndexes[0];
                    resultSteps.Add(new HostRunStepResult(
                        failedStepIndex + 1,
                        parsedSteps[failedStepIndex].Text,
                        "failed",
                        null,
                        null,
                        null,
                        decisionWall.ElapsedMilliseconds,
                        0,
                        0,
                        0,
                        ex.Message));
                    AppendNotRunSteps(resultSteps, parsedSteps, failedStepIndex);
                    return CreateHostRunResult(false, resultSteps, screen, totalDecisionMs, totalInputTokens, totalOutputTokens);
                }
            }

            var fieldResultIndex = 0;
            for (var stepIndex = executeFrom; stepIndex < segmentEnd; stepIndex++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var step = parsedSteps[stepIndex];
                if (step.Keys is not null)
                {
                    var execution = Stopwatch.StartNew();
                    try
                    {
                        var aid = MnemonicParser.Parse(step.Keys).Any(key => key.IsAidKey);
                        _ = await SendKeysAsync(session, step.Keys, waitForReady: aid, cancellationToken: cancellationToken)
                            .ConfigureAwait(false);
                        execution.Stop();
                        resultSteps.Add(new HostRunStepResult(
                            stepIndex + 1,
                            step.Text,
                            "executed",
                            "send_keys",
                            null,
                            null,
                            0,
                            0,
                            0,
                            execution.ElapsedMilliseconds));
                        if (aid)
                        {
                            screen = await terminal.GetScreenAsync(cancellationToken).ConfigureAwait(false);
                        }
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        execution.Stop();
                        resultSteps.Add(new HostRunStepResult(
                            stepIndex + 1,
                            step.Text,
                            "failed",
                            "send_keys",
                            null,
                            null,
                            0,
                            0,
                            0,
                            execution.ElapsedMilliseconds,
                            ex.Message));
                        AppendNotRunSteps(resultSteps, parsedSteps, stepIndex);
                        succeeded = false;
                        break;
                    }

                    continue;
                }

                var decision = plan!.Steps[fieldResultIndex++];
                var decisionMs = fieldResultIndex == 1 ? plan.DecisionMs : 0;
                var inputTokens = fieldResultIndex == 1 ? plan.InputTokens : 0;
                var outputTokens = fieldResultIndex == 1 ? plan.OutputTokens : 0;
                if (decision.Outcome != "selected" ||
                    !int.TryParse(decision.Target, NumberStyles.None, CultureInfo.InvariantCulture, out var fieldIndex))
                {
                    resultSteps.Add(new HostRunStepResult(
                        stepIndex + 1,
                        step.Text,
                        "abstained",
                        decision.Action,
                        null,
                        decision.Model,
                        decisionMs,
                        inputTokens,
                        outputTokens,
                        0));
                    AppendNotRunSteps(resultSteps, parsedSteps, stepIndex);
                    succeeded = false;
                    break;
                }

                var executionTimer = Stopwatch.StartNew();
                try
                {
                    var field = screen.Fields.FirstOrDefault(candidate => candidate.Index == fieldIndex)
                        ?? throw new InvalidOperationException($"Selected field {fieldIndex} is no longer visible.");
                    switch (decision.Action)
                    {
                        case "write_field":
                            _ = await WriteFieldAsync(
                                session,
                                valueSlots[step.ValueSlot!],
                                fieldIndex: fieldIndex,
                                cancellationToken: cancellationToken)
                                .ConfigureAwait(false);
                            break;
                        case "read_field":
                            _ = await ReadFieldAsync(session, fieldIndex: fieldIndex, cancellationToken: cancellationToken)
                                .ConfigureAwait(false);
                            break;
                        case "set_cursor":
                            _ = await SetCursorAsync(session, field.Row, field.Column, cancellationToken).ConfigureAwait(false);
                            break;
                        default:
                            throw new InvalidOperationException($"Unsupported selected action '{decision.Action}'.");
                    }

                    executionTimer.Stop();
                    resultSteps.Add(new HostRunStepResult(
                        stepIndex + 1,
                        step.Text,
                        "executed",
                        decision.Action,
                        fieldIndex,
                        decision.Model,
                        decisionMs,
                        inputTokens,
                        outputTokens,
                        executionTimer.ElapsedMilliseconds));
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    executionTimer.Stop();
                    resultSteps.Add(new HostRunStepResult(
                        stepIndex + 1,
                        step.Text,
                        "failed",
                        decision.Action,
                        fieldIndex,
                        decision.Model,
                        decisionMs,
                        inputTokens,
                        outputTokens,
                        executionTimer.ElapsedMilliseconds,
                        ex.Message));
                    AppendNotRunSteps(resultSteps, parsedSteps, stepIndex);
                    succeeded = false;
                    break;
                }
            }

            if (!succeeded)
            {
                break;
            }

            index = segmentEnd;
        }

        var finalScreen = await terminal.GetScreenAsync(cancellationToken).ConfigureAwait(false);
        return CreateHostRunResult(succeeded, resultSteps, finalScreen, totalDecisionMs, totalInputTokens, totalOutputTokens);
    }

    private static HostRunResult CreateHostRunResult(
        bool success,
        IReadOnlyList<HostRunStepResult> steps,
        ScreenModel screen,
        long decisionMs,
        int inputTokens,
        int outputTokens)
        => new(success, steps, new HostRunScreenSummary(
            screen.Rows,
            screen.Columns,
            screen.Cursor.Row,
            screen.Cursor.Column,
            screen.Oia.InputInhibited,
            [.. screen.Fields.Select(field => new HostRunFieldSummary(
                    field.Index,
                    field.Row,
                    field.Column,
                    field.Length,
                    field.IsProtected,
                    field.IsHidden,
                    field.IsNumeric))]),
            decisionMs,
            inputTokens,
            outputTokens);

    private static void AppendNotRunSteps(
        List<HostRunStepResult> results,
        List<HostRunStep> steps,
        int completedIndex)
    {
        for (var index = completedIndex + 1; index < steps.Count; index++)
        {
            results.Add(new HostRunStepResult(
                index + 1,
                steps[index].Text,
                "not_run",
                null,
                null,
                null,
                0,
                0,
                0,
                0));
        }
    }

    private static List<HostRunStep> ParseRunSteps(string json)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(json);
        try
        {
            using var document = JsonDocument.Parse(json);
            if (document.RootElement.ValueKind != JsonValueKind.Array ||
                document.RootElement.GetArrayLength() is < 1 or > LocalDecision.MaxPlanSteps)
            {
                throw new ArgumentException($"'steps' must be a JSON array with 1-{LocalDecision.MaxPlanSteps} items.", nameof(json));
            }

            var result = new List<HostRunStep>();
            foreach (var item in document.RootElement.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object)
                {
                    throw new ArgumentException("Each run step must be an object.", nameof(json));
                }

                var text = GetJsonString(item, "text");
                var valueSlot = GetJsonString(item, "value");
                var keys = GetJsonString(item, "keys");
                if (string.IsNullOrWhiteSpace(text) || text.Length > 200 ||
                    (valueSlot is null) == (keys is null) ||
                    (valueSlot is not null && (string.IsNullOrWhiteSpace(valueSlot) || valueSlot.Length > 100)) ||
                    (keys is not null && string.IsNullOrWhiteSpace(keys)))
                {
                    throw new ArgumentException(
                        "Each run step needs 1-200 characters of text and exactly one non-empty 'value' slot name or 'keys' mnemonic.",
                        nameof(json));
                }

                if (keys is not null)
                {
                    var parsedKeys = MnemonicParser.Parse(keys);
                    if (parsedKeys.Count != 1 || parsedKeys[0].Kind != KeystrokeKind.Mnemonic)
                    {
                        throw new ArgumentException("Run key steps must contain exactly one bracketed mnemonic and no literal text.", nameof(json));
                    }
                }

                result.Add(new HostRunStep(text, valueSlot, keys));
            }

            return result;
        }
        catch (JsonException ex)
        {
            throw new ArgumentException("'steps' must be valid JSON.", nameof(json), ex);
        }
    }

    private static Dictionary<string, string> ParseRunValues(string json)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(json);
        try
        {
            var parsed = JsonSerializer.Deserialize<Dictionary<string, string?>>(json);
            if (parsed is null || parsed.Any(pair => string.IsNullOrWhiteSpace(pair.Key) || pair.Value is null))
            {
                throw new ArgumentException("'values' must be a JSON object mapping slot names to strings.", nameof(json));
            }

            return parsed.ToDictionary(pair => pair.Key, pair => pair.Value!, StringComparer.Ordinal);
        }
        catch (JsonException ex)
        {
            throw new ArgumentException("'values' must be valid JSON object data.", nameof(json), ex);
        }
    }

    private static string? GetJsonString(JsonElement element, string propertyName)
    {
        foreach (var property in element.EnumerateObject())
        {
            if (property.Name.Equals(propertyName, StringComparison.OrdinalIgnoreCase))
            {
                return property.Value.ValueKind == JsonValueKind.String ? property.Value.GetString() : null;
            }
        }

        return null;
    }

    private static void ValidateDecisionPlanSteps(string[] steps)
    {
        if (steps.Length is < 1 or > LocalDecision.MaxPlanSteps ||
            steps.Any(step => string.IsNullOrWhiteSpace(step) || step.Length > 200))
        {
            throw new ArgumentException(
                $"Use 1-{LocalDecision.MaxPlanSteps} plan steps of 1-200 characters.",
                nameof(steps));
        }
    }

    private static Dictionary<string, long> DecisionTimings(long collectMs, long decideMs, long totalMs) =>
        new(StringComparer.Ordinal)
        {
            ["collect"] = collectMs,
            ["decide"] = decideMs,
            ["total"] = totalMs,
        };

    /// <summary>Parses run steps: plain strings or objects with <c>text</c> and optional <c>args</c> (<c>text</c>, <c>keys</c>).</summary>
    internal static List<RunStepInput> ParseRunStepInputs(string json)
    {
        const string Shape =
            "'steps' must be a JSON array of 1-20 steps; each step is a string or {\"text\":\"...\",\"args\":{\"text\":\"...\",\"keys\":\"[enter]\"}}.";
        if (string.IsNullOrWhiteSpace(json))
        {
            throw new ArgumentException(Shape, nameof(json));
        }

        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(json);
        }
        catch (JsonException ex)
        {
            throw new ArgumentException(Shape, nameof(json), ex);
        }

        using (document)
        {
            if (document.RootElement.ValueKind != JsonValueKind.Array)
            {
                throw new ArgumentException(Shape, nameof(json));
            }

            var steps = new List<RunStepInput>();
            foreach (var item in document.RootElement.EnumerateArray())
            {
                var number = steps.Count + 1;
                if (item.ValueKind == JsonValueKind.String)
                {
                    steps.Add(new RunStepInput(item.GetString()!));
                    continue;
                }

                if (item.ValueKind != JsonValueKind.Object)
                {
                    throw new ArgumentException(Shape, nameof(json));
                }

                string? text = null;
                JsonElement? args = null;
                foreach (var property in item.EnumerateObject())
                {
                    if (string.Equals(property.Name, "text", StringComparison.OrdinalIgnoreCase) &&
                        property.Value.ValueKind == JsonValueKind.String)
                    {
                        text = property.Value.GetString();
                    }
                    else if (string.Equals(property.Name, "args", StringComparison.OrdinalIgnoreCase))
                    {
                        ValidateRunStepArgs(property.Value, number);
                        args = property.Value.Clone();
                    }
                    else
                    {
                        throw new ArgumentException(
                            string.Create(CultureInfo.InvariantCulture, $"Step {number}: unsupported property '{property.Name}'; use 'text' and 'args'."),
                            nameof(json));
                    }
                }

                if (text is null)
                {
                    throw new ArgumentException(
                        string.Create(CultureInfo.InvariantCulture, $"Step {number} needs a 'text' string."),
                        nameof(json));
                }

                steps.Add(new RunStepInput(text, args));
            }

            if (steps.Count is < 1 or > LocalDecision.MaxRunSteps ||
                steps.Any(step => string.IsNullOrWhiteSpace(step.Text) || step.Text.Length > 200))
            {
                throw new ArgumentException(
                    $"Use 1-{LocalDecision.MaxRunSteps} run steps of 1-200 characters.",
                    nameof(json));
            }

            return steps;
        }
    }

    private static void ValidateAllowedField(AllowedAction operation, ScreenModel screen)
    {
        switch (operation.Action)
        {
            case "read_field":
            case "set_cursor":
                operation.RequireArguments("fieldIndex");
                break;
            case "write_field":
                operation.RequireArguments("fieldIndex", "text");
                if (operation.Args.GetProperty("text").ValueKind != JsonValueKind.String)
                    throw new ArgumentException("write_field requires a text string.");
                break;
            default:
                throw new ArgumentException("Allowed field actions are read_field, set_cursor and write_field.");
        }

        var field = operation.Args.GetProperty("fieldIndex");
        if (field.ValueKind != JsonValueKind.Number || !field.TryGetInt32(out var index) || index < 0)
            throw new ArgumentException("fieldIndex must be a non-negative integer.");
        var target = screen.Fields.SingleOrDefault(f => f.Index == index && !f.IsHidden)
            ?? throw new ArgumentException("The approved field must be visible on this screen.");
        if (operation.Action == "write_field" &&
            (target.IsProtected || operation.Args.GetProperty("text").GetString()!.Length > target.Length))
            throw new ArgumentException("An approved write must fit an editable field.");
    }

    private static void ValidateRunStepArgs(JsonElement args, int number)
    {
        if (args.ValueKind != JsonValueKind.Object)
        {
            throw new ArgumentException(
                string.Create(CultureInfo.InvariantCulture, $"Step {number}: 'args' must be an object with optional 'text' and 'keys' strings."),
                nameof(args));
        }

        foreach (var property in args.EnumerateObject())
        {
            var isText = string.Equals(property.Name, "text", StringComparison.OrdinalIgnoreCase);
            var isKeys = string.Equals(property.Name, "keys", StringComparison.OrdinalIgnoreCase);
            if (!isText && !isKeys)
            {
                throw new ArgumentException(
                    string.Create(CultureInfo.InvariantCulture, $"Step {number}: unsupported argument '{property.Name}'; use 'text' or 'keys'."),
                    nameof(args));
            }

            if (property.Value.ValueKind != JsonValueKind.String)
            {
                throw new ArgumentException(
                    string.Create(CultureInfo.InvariantCulture, $"Step {number}: argument '{property.Name}' must be a string."),
                    nameof(args));
            }

            if (isKeys)
            {
                try
                {
                    _ = MnemonicParser.Parse(property.Value.GetString()!);
                }
                catch (FormatException ex)
                {
                    // The parser message echoes the input, which may contain typed values.
                    throw new ArgumentException(
                        string.Create(CultureInfo.InvariantCulture, $"Step {number}: 'keys' contains an unknown or unterminated [mnemonic]."),
                        nameof(args),
                        ex);
                }
            }
        }
    }

    private static string? GetRunStepArg(RunStepInput step, string name)
    {
        if (step.Args is not { ValueKind: JsonValueKind.Object } args)
        {
            return null;
        }

        foreach (var property in args.EnumerateObject())
        {
            if (string.Equals(property.Name, name, StringComparison.OrdinalIgnoreCase) &&
                property.Value.ValueKind == JsonValueKind.String)
            {
                return property.Value.GetString();
            }
        }

        return null;
    }

    private async Task<object?> ExecuteRunStepAsync(
        string session,
        ScreenModel observed,
        RunStepInput step,
        string target,
        string action,
        CancellationToken cancellationToken)
    {
        ScreenField? field = null;
        if (!string.Equals(target, KeyboardTarget, StringComparison.Ordinal))
        {
            if (!int.TryParse(target, NumberStyles.None, CultureInfo.InvariantCulture, out var index) ||
                observed.Fields.FirstOrDefault(f => f.Index == index && !f.IsHidden) is not { } chosen)
            {
                throw new StaleTargetException(string.Create(CultureInfo.InvariantCulture, $"Field {target} is not on the screen."));
            }

            var terminal = await _manager.GetOrConnectAsync(session, cancellationToken).ConfigureAwait(false);
            var current = await terminal.GetScreenAsync(cancellationToken).ConfigureAwait(false);
            if (!current.Fields.Any(f => f.Index == chosen.Index && f.Row == chosen.Row && f.Column == chosen.Column &&
                f.Length == chosen.Length && !f.IsHidden))
            {
                throw new StaleTargetException(string.Create(CultureInfo.InvariantCulture, $"Field {target} is no longer on the screen."));
            }

            field = chosen;
        }

        if (action == "send_keys")
        {
            var keys = GetRunStepArg(step, "keys")
                ?? throw new InvalidOperationException("send_keys needs args.keys for this step.");
            if (field is not null)
            {
                _ = await SetCursorAsync(session, field.Row, field.Column, cancellationToken).ConfigureAwait(false);
            }

            var screen = await SendKeysAsync(session, keys, waitForReady: true, cancellationToken: cancellationToken).ConfigureAwait(false);
            return new HostRunStepActionResult(field?.Index, screen.CursorRow, screen.CursorColumn, screen.Oia.InputInhibited);
        }

        if (!RunStepActions.Contains(action, StringComparer.Ordinal))
        {
            throw new InvalidOperationException(string.Create(CultureInfo.InvariantCulture, $"Unsupported run action '{action}'."));
        }

        if (field is null)
        {
            throw new InvalidOperationException(string.Create(CultureInfo.InvariantCulture, $"{action} needs a field, not the keyboard."));
        }

        if (action == "write_field")
        {
            var text = GetRunStepArg(step, "text")
                ?? throw new InvalidOperationException("write_field needs args.text for this step.");
            _ = await WriteFieldAsync(session, text, field.Index, cancellationToken: cancellationToken).ConfigureAwait(false);
            return new HostRunStepActionResult(field.Index);
        }

        if (action == "read_field")
        {
            var read = await ReadFieldAsync(session, field.Index, cancellationToken: cancellationToken).ConfigureAwait(false);
            return new HostRunStepActionResult(field.Index, Text: read.Field?.Text);
        }

        var cursor = await SetCursorAsync(session, field.Row, field.Column, cancellationToken).ConfigureAwait(false);
        return new HostRunStepActionResult(field.Index, cursor.Row, cursor.Column);
    }

    internal static string ScreenSignature(ScreenModel screen)
    {
        ArgumentNullException.ThrowIfNull(screen);
        var state = string.Create(
            CultureInfo.InvariantCulture,
            $"{screen.Rows}|{screen.Columns}|{screen.Cursor.Row}|{screen.Cursor.Column}|{screen.Buffer}");
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(state)));
    }

    /// <summary>Builds the compact screen summary sent to verify: fields, cursor and text with hidden fields blanked, at most 8 KB.</summary>
    internal static string CreateVerifyState(ScreenModel screen)
    {
        ArgumentNullException.ThrowIfNull(screen);
        var buffer = screen.Buffer.ToCharArray();
        for (var i = 0; i < buffer.Length; i++)
        {
            if (char.IsControl(buffer[i]))
            {
                buffer[i] = ' ';
            }
        }

        foreach (var hidden in screen.Fields.Where(f => f.IsHidden))
        {
            var start = ((hidden.Row - 1) * screen.Columns) + hidden.Column - 1;
            for (var i = 0; i < hidden.Length && buffer.Length > 0; i++)
            {
                buffer[(start + i) % buffer.Length] = ' ';
            }
        }

        var lines = new List<string>(screen.Rows);
        for (var row = 0; row < screen.Rows && (row + 1) * screen.Columns <= buffer.Length; row++)
        {
            lines.Add(new string(buffer, row * screen.Columns, screen.Columns).TrimEnd());
        }

        while (lines.Count > 0 && lines[^1].Length == 0)
        {
            lines.RemoveAt(lines.Count - 1);
        }

        var text = string.Join('\n', lines);
        var fields = screen.Fields.Where(f => !f.IsHidden).Take(50).ToList();
        var truncated = false;
        while (true)
        {
            var json = WriteVerifyState(screen, fields, text, truncated);
            var overflow = Encoding.UTF8.GetByteCount(json) - MaxVerifyStateBytes;
            if (overflow <= 0)
            {
                return json;
            }

            truncated = true;
            if (text.Length > 0)
            {
                text = text[..Math.Max(0, text.Length - overflow - 32)];
            }
            else if (fields.Count > 0)
            {
                fields.RemoveRange(Math.Max(0, fields.Count - 5), Math.Min(5, fields.Count));
            }
            else
            {
                return json;
            }
        }
    }

    private static string WriteVerifyState(ScreenModel screen, IReadOnlyList<ScreenField> fields, string text, bool truncated)
    {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream))
        {
            writer.WriteStartObject();
            writer.WriteNumber("rows", screen.Rows);
            writer.WriteNumber("columns", screen.Columns);
            writer.WriteStartObject("cursor");
            writer.WriteNumber("row", screen.Cursor.Row);
            writer.WriteNumber("column", screen.Cursor.Column);
            writer.WriteEndObject();
            writer.WriteBoolean("keyboard_locked", screen.Oia.InputInhibited);
            writer.WriteStartArray("fields");
            foreach (var field in fields)
            {
                writer.WriteStartObject();
                writer.WriteNumber("id", field.Index);
                writer.WriteNumber("row", field.Row);
                writer.WriteNumber("column", field.Column);
                writer.WriteNumber("length", field.Length);
                writer.WriteBoolean("input", !field.IsProtected);
                if (!field.IsProtected && AutoLabel(screen, field) is { } label)
                {
                    writer.WriteString("label", label);
                }

                writer.WriteEndObject();
            }

            writer.WriteEndArray();
            writer.WriteString("text", text);
            if (truncated)
            {
                writer.WriteBoolean("truncated", true);
            }

            writer.WriteEndObject();
        }

        return Encoding.UTF8.GetString(stream.ToArray());
    }

    internal static Dictionary<string, string> CreateDecisionTargets(
        IReadOnlyList<ScreenField> fields,
        string? targetLabelsJson)
    {
        var visibleFields = fields.Where(field => !field.IsHidden).ToList();
        var customLabels = ParseTargetLabels(targetLabelsJson, visibleFields);
        var targets = new Dictionary<string, string>(StringComparer.Ordinal);

        if (customLabels.Count > 0)
        {
            foreach (var (id, label) in customLabels)
            {
                targets.Add(id, label);
            }

            return targets;
        }

        if (visibleFields.Count > 50)
        {
            throw new ArgumentException(
                "The decision helper supports at most 50 targets; provide target_labels_json with a smaller visible-field subset or disable auto_labels.",
                nameof(targetLabelsJson));
        }

        foreach (var field in visibleFields)
        {
            var id = field.Index.ToString(CultureInfo.InvariantCulture);
            if (customLabels.TryGetValue(id, out var customLabel))
            {
                targets.Add(id, customLabel);
                continue;
            }

            targets.Add(
                id,
                FieldMetadataLabel(field));
        }

        return targets;
    }

    internal static Dictionary<string, string> CreateDecisionTargets(
        ScreenModel screen,
        string? targetLabelsJson,
        bool autoLabels)
    {
        ArgumentNullException.ThrowIfNull(screen);
        var visibleFields = screen.Fields.Where(field => !field.IsHidden).ToList();
        var customLabels = ParseTargetLabels(targetLabelsJson, visibleFields);
        var targets = new Dictionary<string, string>(StringComparer.Ordinal);

        if (customLabels.Count > 0 && !autoLabels)
        {
            return customLabels;
        }

        if (visibleFields.Count > 50)
        {
            throw new ArgumentException(
                "The decision helper supports at most 50 targets; provide target_labels_json with a smaller visible-field subset or disable auto_labels.",
                nameof(targetLabelsJson));
        }

        foreach (var field in visibleFields)
        {
            var id = field.Index.ToString(CultureInfo.InvariantCulture);
            if (customLabels.TryGetValue(id, out var customLabel))
            {
                targets.Add(id, customLabel);
                continue;
            }

            var label = autoLabels && !field.IsProtected ? AutoLabel(screen, field) : null;
            targets.Add(id, label ?? FieldMetadataLabel(field));
        }

        return targets;
    }

    private static string FieldMetadataLabel(ScreenField field)
    {
        var id = field.Index.ToString(CultureInfo.InvariantCulture);
        return string.Create(
            CultureInfo.InvariantCulture,
            $"Field {id} at row {field.Row}, column {field.Column}, length {field.Length}, {(field.IsProtected ? "protected" : "unprotected")}, {(field.IsNumeric ? "numeric" : "text")}");
    }

    private static string? AutoLabel(ScreenModel screen, ScreenField field)
    {
        var label = NormalizeAutoLabel(GetProtectedPrefix(screen, field, field.Row));
        if (label.Length == 0 && field.Row > 1)
        {
            label = NormalizeAutoLabel(GetProtectedPrefix(screen, field, field.Row - 1));
        }

        return label.Length == 0 ? null : label;
    }

    private static string GetProtectedPrefix(ScreenModel screen, ScreenField target, int sourceRow)
    {
        var rowStart = (sourceRow - 1) * screen.Columns;
        var cutoff = rowStart + target.Column - 1;
        var rowEnd = rowStart + screen.Columns;
        var start = rowStart;

        foreach (var field in screen.Fields.Where(field => !field.IsProtected || field.IsHidden))
        {
            var fieldStart = ((field.Row - 1) * screen.Columns) + field.Column - 1;
            var fieldEnd = fieldStart + field.Length;
            if (fieldStart < cutoff && fieldEnd > rowStart)
            {
                if (fieldEnd > cutoff)
                {
                    return string.Empty;
                }

                start = Math.Max(start, fieldEnd);
            }
        }

        if (cutoff <= start || cutoff > rowEnd)
        {
            return string.Empty;
        }

        return screen.Buffer[start..cutoff];
    }

    private static string NormalizeAutoLabel(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return string.Empty;
        }

        var trimmed = text.Trim().Trim('.', '_', '=', '>', ':', ' ').Trim();
        return trimmed.Length > 40 ? trimmed[..40].Trim() : trimmed;
    }

    private static Dictionary<string, string> ParseTargetLabels(
        string? targetLabelsJson,
        IReadOnlyList<ScreenField> visibleFields)
    {
        if (string.IsNullOrWhiteSpace(targetLabelsJson))
        {
            return new Dictionary<string, string>(StringComparer.Ordinal);
        }

        Dictionary<string, string?>? parsed;
        try
        {
            parsed = JsonSerializer.Deserialize<Dictionary<string, string?>>(targetLabelsJson);
        }
        catch (JsonException ex)
        {
            throw new ArgumentException("'target_labels_json' must be a JSON object mapping field indexes to labels.", nameof(targetLabelsJson), ex);
        }

        if (parsed is null)
        {
            throw new ArgumentException("'target_labels_json' must be a JSON object mapping field indexes to labels.", nameof(targetLabelsJson));
        }

        if (parsed.Count > 50)
        {
            throw new ArgumentException("At most 50 target labels can be supplied.", nameof(targetLabelsJson));
        }

        var validIds = visibleFields
            .Select(field => field.Index.ToString(CultureInfo.InvariantCulture))
            .ToHashSet(StringComparer.Ordinal);
        var labels = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (id, label) in parsed)
        {
            if (!validIds.Contains(id))
            {
                throw new ArgumentException(
                    $"Target label key '{id}' does not identify a visible field in the current session.",
                    nameof(targetLabelsJson));
            }

            if (string.IsNullOrWhiteSpace(label) || label.Length > 160 || label.Any(char.IsControl))
            {
                throw new ArgumentException(
                    "Target labels must be non-empty, at most 160 characters, single-line, and contain no control characters.",
                    nameof(targetLabelsJson));
            }

            labels.Add(id, label);
        }

        return labels;
    }

    private async Task<ToolResult> ExecuteStepAsync(string tool, Dictionary<string, JsonElement> step, CancellationToken cancellationToken)
    {
        var session = GetString(step, "session") ?? string.Empty;

        return tool.ToLowerInvariant() switch
        {
            "list_sessions" => await ListSessionsAsync(GetString(step, "provider"), cancellationToken).ConfigureAwait(false),
            "connect_session" => await ConnectSessionAsync(session, GetString(step, "provider"), cancellationToken).ConfigureAwait(false),
            "disconnect_session" => await DisconnectSessionAsync(session, cancellationToken).ConfigureAwait(false),
            "get_screen" => await GetScreenAsync(session, cancellationToken).ConfigureAwait(false),
            "read_field" => await ReadFieldAsync(session, GetInt(step, "field_index"), GetInt(step, "row"), GetInt(step, "column"), cancellationToken).ConfigureAwait(false),
            "write_field" => await WriteFieldAsync(session, GetString(step, "text") ?? string.Empty, GetInt(step, "field_index"), GetInt(step, "row"), GetInt(step, "column"), cancellationToken).ConfigureAwait(false),
            "get_text" => await GetTextAsync(session, GetInt(step, "row") ?? 1, GetInt(step, "column") ?? 1, GetInt(step, "length") ?? 0, cancellationToken).ConfigureAwait(false),
            "set_text" => await SetTextAsync(session, GetInt(step, "row") ?? 1, GetInt(step, "column") ?? 1, GetString(step, "text") ?? string.Empty, cancellationToken).ConfigureAwait(false),
            "send_keys" => await SendKeysAsync(session, GetString(step, "keys") ?? string.Empty, GetBool(step, "wait_for_ready") ?? true, GetInt(step, "timeout_seconds"), cancellationToken).ConfigureAwait(false),
            "wait_for_ready" => await WaitForReadyAsync(session, GetInt(step, "timeout_seconds"), cancellationToken).ConfigureAwait(false),
            "wait_for_text" => await WaitForTextAsync(session, GetString(step, "text") ?? string.Empty, GetInt(step, "row"), GetInt(step, "column"), GetBool(step, "ignore_case") ?? false, GetInt(step, "timeout_seconds"), cancellationToken).ConfigureAwait(false),
            "search_text" => await SearchTextAsync(session, GetString(step, "text") ?? string.Empty, GetBool(step, "ignore_case") ?? false, cancellationToken).ConfigureAwait(false),
            "get_cursor" => await GetCursorAsync(session, cancellationToken).ConfigureAwait(false),
            "set_cursor" => await SetCursorAsync(session, GetInt(step, "row") ?? 1, GetInt(step, "column") ?? 1, cancellationToken).ConfigureAwait(false),
            "transfer_file" => await TransferFileAsync(session, GetString(step, "direction") ?? string.Empty, GetString(step, "local_path") ?? string.Empty, GetString(step, "host_file") ?? string.Empty, GetString(step, "options"), GetInt(step, "timeout_seconds"), cancellationToken).ConfigureAwait(false),
            "batch" => throw new ArgumentException("Nested batch steps are not supported.", nameof(step)),
            _ => throw new ArgumentException(
                string.Create(CultureInfo.InvariantCulture, $"Unknown tool '{tool}' in batch step. Every step needs a 'tool' property naming a host terminal tool."),
                nameof(step)),
        };
    }

    private static bool IsTextAt(ScreenModel screen, int row, int column, string text, StringComparison comparison)
    {
        var offset = CoordinateMapper.ToOffset(row, column, screen.Rows, screen.Columns);
        if (offset + text.Length > screen.Buffer.Length)
        {
            return false;
        }

        return screen.Buffer.AsSpan(offset, text.Length).Equals(text.AsSpan(), comparison);
    }

    private static ScreenField ResolveField(ScreenModel screen, int? fieldIndex, int? row, int? column)
    {
        if (fieldIndex.HasValue)
        {
            return screen.Fields.FirstOrDefault(f => f.Index == fieldIndex.Value)
                ?? throw new TerminalException(string.Create(
                    CultureInfo.InvariantCulture,
                    $"No field with index {fieldIndex.Value}. The screen exposes {screen.Fields.Count} fields."));
        }

        if (row.HasValue && column.HasValue)
        {
            return screen.FieldAt(row.Value, column.Value)
                ?? throw new TerminalException(string.Create(
                    CultureInfo.InvariantCulture,
                    $"No field covers row {row.Value}, column {column.Value}."));
        }

        throw new ArgumentException("Specify either 'fieldIndex' or both 'row' and 'column'.", nameof(fieldIndex));
    }

    private TimeSpan ToTimeout(int? timeoutSeconds)
        => timeoutSeconds.HasValue ? TimeSpan.FromSeconds(timeoutSeconds.Value) : _options.ReadyTimeout;

    private static string? GetString(Dictionary<string, JsonElement> step, string key)
        => step.TryGetValue(key, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static int? GetInt(Dictionary<string, JsonElement> step, string key)
        => step.TryGetValue(key, out var value) && value.ValueKind == JsonValueKind.Number ? value.GetInt32() : null;

    private static bool? GetBool(Dictionary<string, JsonElement> step, string key)
        => step.TryGetValue(key, out var value) && value.ValueKind is JsonValueKind.True or JsonValueKind.False ? value.GetBoolean() : null;
}
