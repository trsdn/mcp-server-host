using System.Diagnostics;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;

namespace HostMcp.CLI.Native;

internal static class Program
{
    private static string ConfigurationPath =>
        Environment.GetEnvironmentVariable("HOSTMCP_FAST_CONFIG") is { Length: > 0 } path
            ? Path.GetFullPath(path)
            : Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "hostmcp",
                "native-client.txt");

    public static async Task<int> Main(string[] args)
        => await TryForwardAsync(args, Console.In, Console.Out, Console.Error).ConfigureAwait(false)
            ?? await RunManagedAsync(ReadManagedCliPath(), args).ConfigureAwait(false);

    private static async Task<NamedPipeClientStream?> TryConnectAsync(string? providerOverride)
    {
        try
        {
            var pipeName = DaemonIdentity.PipeNameFromEnvironment(providerOverride);
            var pipe = new NamedPipeClientStream(
                ".",
                pipeName,
                PipeDirection.InOut,
                PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
            try
            {
                await pipe.ConnectAsync(150).ConfigureAwait(false);
                return pipe;
            }
            catch (Exception ex) when (ex is TimeoutException or IOException or UnauthorizedAccessException)
            {
                await pipe.DisposeAsync().ConfigureAwait(false);
                return null;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException
            or System.ComponentModel.Win32Exception or System.Security.SecurityException)
        {
            return null;
        }
    }

    internal static async Task<int?> TryForwardAsync(string[] args, TextReader input, TextWriter output, TextWriter error)
    {
        if (!NativeCommandRouter.TryRoute(args, out var route) || route is null)
        {
            return null;
        }

        await using var pipe = await TryConnectAsync(route.ProviderOverride).ConfigureAwait(false);
        if (pipe is null)
        {
            return null;
        }

        // Only a null result permits managed fallback. Never retry after consuming stdin or dispatching.
        try
        {
            var arguments = route.StdinBatchStopOnError is bool stopOnError
                ? NativeCommandRouter.SerializeBatchArguments(await input.ReadToEndAsync().ConfigureAwait(false), stopOnError)
                : route.ArgumentsJson;
            var request = DaemonWire.CreateRequestLine(route.Method, arguments);
            await pipe.WriteAsync(request).ConfigureAwait(false);
            await pipe.FlushAsync().ConfigureAwait(false);
            using var reader = new StreamReader(pipe, Encoding.UTF8, leaveOpen: true);
            var line = await reader.ReadLineAsync().ConfigureAwait(false);
            if (line is null)
            {
                error.WriteLine("The persistent terminal session manager closed the pipe without a response; the command was not retried.");
                return 1;
            }

            using var response = JsonDocument.Parse(line);
            var root = response.RootElement;
            if (!TryGetProperty(root, "success", out var responseSuccess) ||
                responseSuccess.ValueKind != JsonValueKind.True)
            {
                var message = TryGetProperty(root, "error", out var responseError) && responseError.ValueKind == JsonValueKind.String
                    ? responseError.GetString()
                    : "The persistent terminal session manager returned an unsuccessful response.";
                if (route.Command == "batch")
                {
                    return JsonOutput.WriteBatchError(output, message);
                }

                error.WriteLine(message);
                return 1;
            }

            if (!TryGetProperty(root, "result", out var result) || result.ValueKind != JsonValueKind.Object)
            {
                error.WriteLine("The persistent terminal session manager returned an invalid result.");
                return 1;
            }

            return NativeCommandRouter.RenderResult(route, result, output, error);
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException or InvalidOperationException)
        {
            error.WriteLine($"The persistent terminal operation failed without retry: {ex.Message}");
            return 1;
        }
    }

    private static async Task<int> RunManagedAsync(string managedCli, string[] args)
    {
        var startInfo = new ProcessStartInfo(managedCli)
        {
            UseShellExecute = false,
            WorkingDirectory = Environment.CurrentDirectory,
        };
        foreach (var argument in args)
        {
            startInfo.ArgumentList.Add(argument);
        }

        try
        {
            using var process = Process.Start(startInfo);
            if (process is null)
            {
                Console.Error.WriteLine($"hostmcp-fast could not start the managed CLI '{managedCli}'.");
                return 1;
            }

            await process.WaitForExitAsync().ConfigureAwait(false);
            return process.ExitCode;
        }
        catch (System.ComponentModel.Win32Exception ex)
        {
            Console.Error.WriteLine($"hostmcp-fast could not start {managedCli}: {ex.Message}");
            return 1;
        }
    }

    private static string ReadManagedCliPath()
    {
        try
        {
            var lines = File.ReadAllLines(ConfigurationPath, Encoding.UTF8);
            if (lines.Length > 0 && !string.IsNullOrWhiteSpace(lines[0]))
            {
                var configuredPath = lines[0].Trim();
                return Path.IsPathFullyQualified(configuredPath)
                    ? configuredPath
                    : Path.GetFullPath(configuredPath);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
        }

        return "hostmcp";
    }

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
