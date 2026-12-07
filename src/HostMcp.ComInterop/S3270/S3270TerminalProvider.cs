using HostMcp.Core.Terminal;

namespace HostMcp.ComInterop.S3270;

/// <summary>
/// Terminal provider backed by the open-source Windows <c>ws3270.exe</c> (x3270) 3270 emulator.
/// </summary>
public sealed class S3270TerminalProvider : ITerminalProvider
{
    /// <summary>Environment variable pointing to <c>ws3270.exe</c>.</summary>
    public const string ExecutableVariable = "HOSTMCP_WS3270_PATH";

    /// <summary>Optional default TN3270 host (e.g. <c>mainframe.example.com:992</c>).</summary>
    public const string DefaultHostVariable = "HOSTMCP_HOST";

    private readonly string? _explicitExecutablePath;

    /// <summary>Creates a new <see cref="S3270TerminalProvider"/>.</summary>
    /// <param name="executablePath">Optional explicit path to <c>ws3270.exe</c>.</param>
    public S3270TerminalProvider(string? executablePath = null)
        => _explicitExecutablePath = executablePath;

    /// <inheritdoc />
    public string Name => "ws3270";

    /// <inheritdoc />
    public string Description => "x3270 / ws3270 headless 3270 terminal emulator (supports TN3270E and IND$FILE).";

    /// <inheritdoc />
    public int Priority => 30;

    /// <inheritdoc />
    public Task<ProviderAvailability> IsAvailableAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var path = ResolveExecutablePath();
        return Task.FromResult(path is not null
            ? new ProviderAvailability(true, $"Found ws3270 at '{path}'.")
            : ProviderAvailability.Unavailable(
                "ws3270.exe was not found. Install wc3270/ws3270 or set HOSTMCP_WS3270_PATH."));
    }

    /// <inheritdoc />
    public Task<IReadOnlyList<TerminalSessionInfo>> ListSessionsAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var defaultHost = Environment.GetEnvironmentVariable(DefaultHostVariable);
        var description = string.IsNullOrWhiteSpace(defaultHost)
            ? "On-demand ws3270 session (set HOSTMCP_HOST or pass host:port as session name)."
            : $"ws3270 session targeting {defaultHost}.";

        IReadOnlyList<TerminalSessionInfo> sessions =
        [
            new TerminalSessionInfo("A", Name, false, 24, 80, description)
        ];
        return Task.FromResult(sessions);
    }

    /// <inheritdoc />
    public async Task<ITerminalSession> ConnectAsync(string sessionName, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionName);

        var executable = ResolveExecutablePath()
            ?? throw new TerminalException("ws3270.exe is not installed. Set HOSTMCP_WS3270_PATH or install wc3270.");

        var hostTarget = sessionName.Contains(':', StringComparison.Ordinal)
            ? sessionName
            : Environment.GetEnvironmentVariable(DefaultHostVariable);

        return await S3270TerminalSession.StartAsync(executable, sessionName, hostTarget, cancellationToken)
            .ConfigureAwait(false);
    }

    /// <summary>Locates <c>ws3270.exe</c> via explicit path, environment variable, default install folder, or PATH.</summary>
    /// <returns>The full path to <c>ws3270.exe</c>, or <c>null</c>.</returns>
    public string? ResolveExecutablePath()
    {
        if (!string.IsNullOrWhiteSpace(_explicitExecutablePath) && File.Exists(_explicitExecutablePath))
        {
            return Path.GetFullPath(_explicitExecutablePath);
        }

        var envPath = Environment.GetEnvironmentVariable(ExecutableVariable);
        if (!string.IsNullOrWhiteSpace(envPath) && File.Exists(envPath))
        {
            return Path.GetFullPath(envPath);
        }

        var localPrograms = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Programs",
            "wc3270",
            "ws3270.exe");
        if (File.Exists(localPrograms))
        {
            return localPrograms;
        }

        var pathEnv = Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
        foreach (var dir in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            var candidate = Path.Combine(dir.Trim(), "ws3270.exe");
            if (File.Exists(candidate))
            {
                return candidate;
            }
        }

        return null;
    }
}
