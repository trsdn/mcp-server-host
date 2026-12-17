using System.IO.Pipes;
using System.Reflection;
using System.Text;
using System.Text.Json;
using HostMcp.ComInterop;
using HostMcp.Core.Services;
using HostMcp.Core.Terminal;

namespace HostMcp.CLI;

/// <summary>Hosts the opt-in local terminal session manager used by the CLI.</summary>
public static class PersistentSessionManager
{
    private static JsonSerializerOptions JsonOptions => DaemonWire.JsonOptions;

    private static readonly TimeSpan StartupTimeout = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan IdleTimeout = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan ClientReadTimeout = TimeSpan.FromSeconds(5);
    private const int MaximumRequestLength = 1_048_576;

    internal static (IHostTerminalService Service, IDisposable Lease) Connect(TerminalOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        var pipeName = GetPipeName(options);
        var startupMutexName = GetStartupMutexName(pipeName);
        using var startupMutex = new Mutex(initiallyOwned: false, startupMutexName);
        NamedPipeClientStream? client;

        if (IsDaemonRunning(pipeName))
        {
            client = TryConnectAsync(pipeName, StartupTimeout, CancellationToken.None).GetAwaiter().GetResult()
                ?? throw new IOException("The persistent terminal session manager did not become available.");
        }
        else
        {
            var acquiredStartup = false;
            try
            {
                acquiredStartup = startupMutex.WaitOne(StartupTimeout);
            }
            catch (AbandonedMutexException)
            {
                acquiredStartup = true;
            }

            if (!acquiredStartup)
            {
                throw new TimeoutException("Timed out while coordinating the persistent terminal session manager.");
            }

            try
            {
                if (!IsDaemonRunning(pipeName))
                {
                    DaemonLauncher.Start(options.Provider);
                }

                client = TryConnectAsync(pipeName, StartupTimeout, CancellationToken.None).GetAwaiter().GetResult()
                    ?? throw new IOException("The persistent terminal session manager did not become available.");
            }
            finally
            {
                startupMutex.ReleaseMutex();
            }
        }

        var proxy = DispatchProxy.Create<IHostTerminalService, RemoteTerminalService>();
        ((RemoteTerminalService)(object)proxy).Initialize(pipeName, client);
        return (proxy, (IDisposable)(object)proxy);
    }

    internal static async Task<bool> StopAsync(TerminalOptions options, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(options);
        var pipeName = GetPipeName(options);
        if (!IsDaemonRunning(pipeName))
        {
            return false;
        }

        var client = await TryConnectAsync(pipeName, StartupTimeout, cancellationToken).ConfigureAwait(false);
        if (client is null)
        {
            throw new IOException("The persistent terminal session manager did not respond to the stop request.");
        }

        await using (client)
        {
            var response = await SendAsync(client, new RemoteRequest("$stop", []), cancellationToken).ConfigureAwait(false);
            return response.Success;
        }
    }

    internal static async Task RunDaemonAsync(TerminalOptions options, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(options);
        var pipeName = GetPipeName(options);
        using var instanceEvent = new EventWaitHandle(
            initialState: false,
            EventResetMode.ManualReset,
            GetDaemonInstanceName(pipeName),
            out var createdNew);
        if (!createdNew)
        {
            return;
        }

        var (service, manager) = HostTerminalFactory.Create(options);
        using (manager)
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                await using var server = new NamedPipeServerStream(
                    pipeName,
                    PipeDirection.InOut,
                    maxNumberOfServerInstances: 1,
                    PipeTransmissionMode.Byte,
                    PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);

                using var idle = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                idle.CancelAfter(IdleTimeout);

                try
                {
                    if (!await WaitForClientAsync(server, idle.Token).ConfigureAwait(false))
                    {
                        continue;
                    }
                }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                {
                    break;
                }

                try
                {
                    using var requestTimeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                    requestTimeout.CancelAfter(ClientReadTimeout);
                    var request = await ReadRequestAsync(server, requestTimeout.Token).ConfigureAwait(false);
                    if (request is null)
                    {
                        continue;
                    }

                    var response = request.Method == "$stop"
                        ? new RemoteResponse(true, null, null)
                        : await DispatchAsync(service, request, cancellationToken).ConfigureAwait(false);

                    await WriteResponseAsync(server, response, cancellationToken).ConfigureAwait(false);
                    if (request.Method == "$stop")
                    {
                        break;
                    }
                }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                {
                    // A client that connects and then stalls only consumes this bounded read window.
                }
                catch (Exception ex) when (ex is IOException or InvalidDataException or JsonException or ObjectDisposedException)
                {
                    Console.Error.WriteLine($"[hostmcp] ignored invalid or disconnected local client: {ex.Message}");
                }
            }
        }
    }

    internal static async Task<bool> WaitForClientAsync(NamedPipeServerStream server, CancellationToken cancellationToken)
    {
        const int ErrorNoData = unchecked((int)0x800700E8);
        try
        {
            await server.WaitForConnectionAsync(cancellationToken).ConfigureAwait(false);
            return true;
        }
        catch (IOException ex) when (ex.HResult == ErrorNoData)
        {
            // A client can connect and close between CreateNamedPipe and ConnectNamedPipe.
            Console.Error.WriteLine($"[hostmcp] local client disconnected before accept: {ex.Message}");
            return false;
        }
    }

    internal static string GetPipeName(TerminalOptions options, string? instance = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        return DaemonIdentity.PipeName(
            options.Provider,
            options.ReadyTimeout,
            options.PollInterval,
            options.SettleDelay,
            options.WaitForTextTimeout,
            instance);
    }

    private static string GetDaemonInstanceName(string pipeName) => $"Local\\{pipeName}-daemon";

    private static string GetStartupMutexName(string pipeName) => $"Local\\{pipeName}-startup";

    private static bool IsDaemonRunning(string pipeName)
    {
        try
        {
            using var instanceEvent = EventWaitHandle.OpenExisting(GetDaemonInstanceName(pipeName));
            return true;
        }
        catch (WaitHandleCannotBeOpenedException)
        {
            return false;
        }
    }

    private static async Task<NamedPipeClientStream?> TryConnectAsync(
        string pipeName,
        TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        var client = new NamedPipeClientStream(
            ".",
            pipeName,
            PipeDirection.InOut,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        try
        {
            await client.ConnectAsync((int)timeout.TotalMilliseconds, cancellationToken).ConfigureAwait(false);
            return client;
        }
        catch (TimeoutException)
        {
            client.Dispose();
            return null;
        }
        catch (IOException)
        {
            client.Dispose();
            return null;
        }
        catch
        {
            client.Dispose();
            throw;
        }
    }

    private static async Task<RemoteResponse> SendAsync(
        Stream stream,
        RemoteRequest request,
        CancellationToken cancellationToken)
    {
        await using var writer = new StreamWriter(stream, Encoding.UTF8, leaveOpen: true) { AutoFlush = true };
        using var reader = new StreamReader(stream, Encoding.UTF8, leaveOpen: true);
        await writer.WriteLineAsync(JsonSerializer.Serialize(request, JsonOptions).AsMemory(), cancellationToken).ConfigureAwait(false);
        var line = await reader.ReadLineAsync(cancellationToken).ConfigureAwait(false)
            ?? throw new IOException("The persistent terminal session manager closed the pipe without a response.");
        return JsonSerializer.Deserialize<RemoteResponse>(line, JsonOptions)
            ?? throw new IOException("The persistent terminal session manager returned an invalid response.");
    }

    private static async Task<RemoteRequest?> ReadRequestAsync(Stream stream, CancellationToken cancellationToken)
    {
        using var reader = new StreamReader(stream, Encoding.UTF8, leaveOpen: true);
        var buffer = new char[1024];
        var line = new StringBuilder();
        while (true)
        {
            var count = await reader.ReadAsync(buffer.AsMemory(), cancellationToken).ConfigureAwait(false);
            if (count == 0)
            {
                return line.Length == 0 ? null : JsonSerializer.Deserialize<RemoteRequest>(line.ToString(), JsonOptions);
            }

            var newline = Array.IndexOf(buffer, '\n', 0, count);
            var charsToAppend = newline >= 0 ? newline : count;
            if (line.Length + charsToAppend > MaximumRequestLength)
            {
                throw new InvalidDataException("The local request exceeded the maximum allowed size.");
            }

            line.Append(buffer, 0, charsToAppend);
            if (newline >= 0)
            {
                if (line.Length > 0 && line[^1] == '\r')
                {
                    line.Length--;
                }

                return JsonSerializer.Deserialize<RemoteRequest>(line.ToString(), JsonOptions);
            }
        }
    }

    private static async Task WriteResponseAsync(Stream stream, RemoteResponse response, CancellationToken cancellationToken)
    {
        await using var writer = new StreamWriter(stream, Encoding.UTF8, leaveOpen: true) { AutoFlush = true };
        await writer.WriteLineAsync(JsonSerializer.Serialize(response, JsonOptions).AsMemory(), cancellationToken).ConfigureAwait(false);
    }

    private static async Task<RemoteResponse> DispatchAsync(
        IHostTerminalService service,
        RemoteRequest request,
        CancellationToken cancellationToken)
    {
        try
        {
            var method = typeof(IHostTerminalService).GetMethods()
                .SingleOrDefault(candidate => candidate.Name == request.Method)
                ?? throw new InvalidOperationException($"Unknown terminal operation '{request.Method}'.");
            var parameters = method.GetParameters();
            var arguments = new object?[parameters.Length];
            var valueIndex = 0;
            for (var index = 0; index < parameters.Length; index++)
            {
                if (parameters[index].ParameterType == typeof(CancellationToken))
                {
                    arguments[index] = cancellationToken;
                    continue;
                }

                if (valueIndex >= request.Arguments.Length)
                {
                    arguments[index] = parameters[index].DefaultValue;
                    continue;
                }

                arguments[index] = request.Arguments[valueIndex++].Deserialize(parameters[index].ParameterType, JsonOptions);
            }

            var pending = (Task?)method.Invoke(service, arguments)
                ?? throw new InvalidOperationException("The terminal operation returned no task.");
            await pending.ConfigureAwait(false);
            var result = pending.GetType().GetProperty("Result")?.GetValue(pending);
            var resultType = method.ReturnType.GetGenericArguments()[0];
            return new RemoteResponse(true, JsonSerializer.SerializeToElement(result, resultType, JsonOptions), null);
        }
        catch (TargetInvocationException ex) when (ex.InnerException is not null)
        {
            return new RemoteResponse(false, null, ex.InnerException.Message);
        }
        catch (Exception ex)
        {
            return new RemoteResponse(false, null, ex.Message);
        }
    }

    /// <summary>Dispatches terminal service calls to the local named-pipe daemon.</summary>
    public class RemoteTerminalService : DispatchProxy, IDisposable
    {
        private string _pipeName = string.Empty;
        private NamedPipeClientStream? _initialClient;

        internal void Initialize(string pipeName, NamedPipeClientStream initialClient)
        {
            _pipeName = pipeName;
            _initialClient = initialClient;
        }

        /// <inheritdoc />
        public void Dispose()
        {
            Interlocked.Exchange(ref _initialClient, null)?.Dispose();
            GC.SuppressFinalize(this);
        }

        /// <inheritdoc />
        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            ArgumentNullException.ThrowIfNull(targetMethod);
            var resultType = targetMethod.ReturnType.GetGenericArguments().Single();
            var cancellationToken = args?.OfType<CancellationToken>().FirstOrDefault() ?? CancellationToken.None;
            var parameters = targetMethod.GetParameters();
            var values = (args ?? [])
                .Select((value, index) => (value, parameter: parameters[index]))
                .Where(item => item.parameter.ParameterType != typeof(CancellationToken))
                .Select(item => JsonSerializer.SerializeToElement(item.value, item.parameter.ParameterType, JsonOptions))
                .ToArray();

            return typeof(RemoteTerminalService)
                .GetMethod(nameof(InvokeRemoteAsync), BindingFlags.Instance | BindingFlags.NonPublic)!
                .MakeGenericMethod(resultType)
                .Invoke(this, [targetMethod.Name, values, cancellationToken]);
        }

        private async Task<T> InvokeRemoteAsync<T>(string method, JsonElement[] arguments, CancellationToken cancellationToken)
        {
            var client = Interlocked.Exchange(ref _initialClient, null)
                ?? await TryConnectAsync(_pipeName, StartupTimeout, cancellationToken).ConfigureAwait(false)
                ?? throw new IOException("The persistent terminal session manager is not available.");
            await using (client)
            {
                var response = await SendAsync(client, new RemoteRequest(method, arguments), cancellationToken).ConfigureAwait(false);
                if (!response.Success)
                {
                    throw new TerminalException(response.Error ?? "The terminal operation failed in the session manager.");
                }

                return response.Result is { } result
                    ? result.Deserialize<T>(JsonOptions)!
                    : throw new IOException("The persistent terminal session manager returned no result.");
            }
        }
    }

}
