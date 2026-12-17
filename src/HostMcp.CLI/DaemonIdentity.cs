using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;

namespace HostMcp.CLI;

internal static class DaemonIdentity
{
    public const string ProviderVariable = "HOSTMCP_PROVIDER";
    public const string ReadyTimeoutVariable = "HOSTMCP_READY_TIMEOUT_SECONDS";
    public const string PollIntervalVariable = "HOSTMCP_POLL_INTERVAL_MS";
    public const string RowsVariable = "HOSTMCP_ROWS";
    public const string ColumnsVariable = "HOSTMCP_COLUMNS";
    public const string InstanceVariable = "HOSTMCP_SESSION_MANAGER_INSTANCE";

    public static string PipeNameFromEnvironment(string? providerOverride = null)
    {
        var provider = !string.IsNullOrWhiteSpace(providerOverride)
            ? providerOverride
            : Environment.GetEnvironmentVariable(ProviderVariable);
        provider = string.IsNullOrWhiteSpace(provider) ? "auto" : provider.Trim();

        var readySeconds = ReadPositiveInt(ReadyTimeoutVariable, 30);
        var pollMilliseconds = ReadPositiveInt(PollIntervalVariable, 100);
        return PipeName(
            provider,
            TimeSpan.FromSeconds(readySeconds),
            TimeSpan.FromMilliseconds(pollMilliseconds),
            TimeSpan.FromMilliseconds(50),
            TimeSpan.FromSeconds(readySeconds));
    }

    public static string PipeName(
        string provider,
        TimeSpan readyTimeout,
        TimeSpan pollInterval,
        TimeSpan settleDelay,
        TimeSpan waitForTextTimeout,
        string? instance = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(provider);
        using var windowsIdentity = WindowsIdentity.GetCurrent();
        using var process = Process.GetCurrentProcess();
        var identity = Encoding.UTF8.GetBytes(string.Join('\0',
            windowsIdentity.User?.Value ?? Environment.UserName,
            process.SessionId.ToString(CultureInfo.InvariantCulture),
            provider.Trim().ToLowerInvariant(),
            readyTimeout.Ticks.ToString(CultureInfo.InvariantCulture),
            pollInterval.Ticks.ToString(CultureInfo.InvariantCulture),
            settleDelay.Ticks.ToString(CultureInfo.InvariantCulture),
            waitForTextTimeout.Ticks.ToString(CultureInfo.InvariantCulture),
            Environment.GetEnvironmentVariable(RowsVariable),
            Environment.GetEnvironmentVariable(ColumnsVariable),
            instance ?? Environment.GetEnvironmentVariable(InstanceVariable)));
        var digest = Convert.ToHexString(SHA256.HashData(identity))[..24];
        return $"HostMcp-{digest}";
    }

    private static int ReadPositiveInt(string name, int fallback)
        => int.TryParse(Environment.GetEnvironmentVariable(name), NumberStyles.Integer, CultureInfo.InvariantCulture, out var value)
            && value > 0
                ? value
                : fallback;
}
