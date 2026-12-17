using System.Diagnostics;
using System.IO.Pipes;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Collections.Concurrent;
using HostMcp.Core.Services;
using Xunit;

[assembly: CollectionBehavior(DisableTestParallelization = true)]

namespace HostMcp.McpServer.Tests;

public sealed class ProcessBoundaryTests
{
    [Fact]
    public async Task CliRun_UsesValueSlotsLocallyAndNeverSendsValuesToDecisionEndpoint()
    {
        using var endpoint = FakeDecisionEndpoint.Start();
        var cliAssembly = typeof(HostMcp.CLI.Program).Assembly.Location;
        var instance = Guid.NewGuid().ToString("N");
        const string SlotValue = "CLI_RUN_SECRET_NOT_SENT";
        var environment = new Dictionary<string, string?>
        {
            ["HOSTMCP_PROVIDER"] = "fake",
            ["HOSTMCP_SESSION_MANAGER_INSTANCE"] = instance,
            ["HOSTMCP_DECISIONS"] = "on",
            ["HOSTMCP_DECISION_ENDPOINT"] = endpoint.Address.ToString(),
            ["HOSTMCP_DECISION_FORMAT"] = "decisions",
            ["HOSTMCP_DECISION_AUTH"] = "none",
            ["HOSTMCP_DECISION_MODEL"] = "test-model",
            ["HOSTMCP_DECISION_ESCALATE"] = "none",
        };

        try
        {
            var run = await RunDotnetAsync(
                cliAssembly,
                [
                    "run", "A",
                    "--goal", "fill the user id field",
                    "--steps", """[{"text":"user id field","value":"userId"}]""",
                    "--values", $$"""{"userId":"{{SlotValue}}"}""",
                    "--allow-cloud",
                    "--provider", "fake",
                    "--persistent",
                    "--json",
                ],
                environment);

            Assert.Equal(0, run.ExitCode);
            using (var json = JsonDocument.Parse(run.StandardOutput))
            {
                Assert.True(json.RootElement.GetProperty("success").GetBoolean());
                Assert.Equal("executed", json.RootElement.GetProperty("steps")[0].GetProperty("outcome").GetString());
                Assert.DoesNotContain(SlotValue, run.StandardOutput, StringComparison.Ordinal);
            }

            var read = await RunDotnetAsync(
                cliAssembly,
                ["get-text", "A", "--row", "8", "--column", "21", "--length", "8", "--provider", "fake", "--persistent", "--json"],
                environment);
            Assert.Equal(0, read.ExitCode);
            using (var field = JsonDocument.Parse(read.StandardOutput))
            {
                Assert.Equal("CLI_RUN_", field.RootElement.GetProperty("text").GetString());
            }

            Assert.Single(endpoint.RequestBodies);
            Assert.DoesNotContain(SlotValue, endpoint.RequestBodies.Single(), StringComparison.Ordinal);
        }
        finally
        {
            _ = await RunDotnetAsync(cliAssembly, ["daemon", "--stop", "--provider", "fake"], environment);
        }
    }

    [Fact]
    public async Task PersistentCli_PreservesFakeSessionStateAcrossInvocations()
    {
        var cliAssembly = typeof(HostMcp.CLI.Program).Assembly.Location;
        var options = new Dictionary<string, string?>
        {
            ["HOSTMCP_PROVIDER"] = "fake",
            ["HOSTMCP_PERSISTENT_CLI"] = null,
            ["HOSTMCP_SESSION_MANAGER_INSTANCE"] = Guid.NewGuid().ToString("N"),
        };

        try
        {
            var write = await RunDotnetAsync(
                cliAssembly,
                ["set-text", "A", "PERSIST", "--row", "1", "--column", "1", "--provider", "fake", "--persistent", "--json"],
                options);
            Assert.Equal(0, write.ExitCode);

            var read = await RunDotnetAsync(
                cliAssembly,
                ["get-text", "A", "--row", "1", "--column", "1", "--length", "7", "--provider", "fake", "--persistent", "--json"],
                options);
            Assert.Equal(0, read.ExitCode);
            using var json = JsonDocument.Parse(read.StandardOutput);
            Assert.Equal("PERSIST", json.RootElement.GetProperty("text").GetString());

            var optOut = await RunDotnetAsync(
                cliAssembly,
                ["get-text", "A", "--row", "1", "--column", "1", "--length", "7", "--provider", "fake", "--no-persistent", "--json"],
                new Dictionary<string, string?> { ["HOSTMCP_PROVIDER"] = "fake", ["HOSTMCP_PERSISTENT_CLI"] = "1" });
            Assert.Equal(0, optOut.ExitCode);
            using var isolatedJson = JsonDocument.Parse(optOut.StandardOutput);
            Assert.Equal(string.Empty, isolatedJson.RootElement.GetProperty("text").GetString()?.Trim());
        }
        finally
        {
            _ = await RunDotnetAsync(
                cliAssembly,
                ["daemon", "--stop", "--provider", "fake"],
                options);
        }
    }

    [Fact]
    public async Task NativeBatch_StdinMatchesManagedOutputAndExitCode()
    {
        const string Failure = """
            [
              {"tool":"get_cursor","session":"A"},
              {"tool":"unknown","session":"A"},
              {"tool":"get_cursor","session":"A"}
            ]
            """;
        var cliAssembly = typeof(HostMcp.CLI.Program).Assembly.Location;
        var instance = Guid.NewGuid().ToString("N");
        var environment = new Dictionary<string, string?>
        {
            ["HOSTMCP_PROVIDER"] = "fake",
            ["HOSTMCP_SESSION_MANAGER_INSTANCE"] = instance,
        };
        var previous = Environment.GetEnvironmentVariable("HOSTMCP_SESSION_MANAGER_INSTANCE");
        Environment.SetEnvironmentVariable("HOSTMCP_SESSION_MANAGER_INSTANCE", instance);
        try
        {
            await CheckAsync("""[{"tool":"get_cursor","session":"A"}]""", [], 0, 1);
            await CheckAsync(Failure, ["-i", "-"], 1, 2);
            await CheckAsync(Failure, ["--input", "-", "--continue-on-error", "--json"], 1, 3);
            await CheckAsync("", ["--input", "-"], -1, null);
            await CheckAsync("not json", [], -1, null);
        }
        finally
        {
            Environment.SetEnvironmentVariable("HOSTMCP_SESSION_MANAGER_INSTANCE", previous);
            _ = await RunDotnetAsync(cliAssembly, ["daemon", "--stop", "--provider", "fake"], environment);
        }

        async Task CheckAsync(string steps, string[] options, int expectedExit, int? expectedSteps)
        {
            string[] args = ["batch", "--provider", "fake", "--persistent", .. options];
            var managed = await RunDotnetAsync(cliAssembly, args, environment, steps);
            Assert.Equal(expectedExit, managed.ExitCode);
            Assert.Empty(managed.StandardError);
            if (expectedSteps.HasValue)
            {
                using var json = JsonDocument.Parse(managed.StandardOutput);
                Assert.Equal(expectedSteps.Value, json.RootElement.GetProperty("steps_executed").GetInt32());
                Assert.Equal(expectedExit == 0, json.RootElement.GetProperty("success").GetBoolean());
            }
            else
            {
                Assert.StartsWith("Error: ", managed.StandardOutput, StringComparison.Ordinal);
            }

            using var input = new StringReader(steps);
            using var output = new StringWriter();
            using var error = new StringWriter();
            var exit = await HostMcp.CLI.Native.Program.TryForwardAsync(args, input, output, error);
            Assert.Equal(managed.ExitCode, exit);
            Assert.Equal(managed.StandardOutput, output.ToString());
            Assert.Equal(managed.StandardError, error.ToString());
        }
    }

    [Fact]
    public async Task NativeBatch_FallsBackWithUntouchedStdinOnlyBeforeDispatch()
    {
        const string Steps = """[{"tool":"get_cursor","session":"A"}]""";
        string[] args = ["batch", "-i", "-", "--provider", "fake"];
        var instance = Guid.NewGuid().ToString("N");
        var previous = Environment.GetEnvironmentVariable("HOSTMCP_SESSION_MANAGER_INSTANCE");
        Environment.SetEnvironmentVariable("HOSTMCP_SESSION_MANAGER_INSTANCE", instance);
        try
        {
            using var input = new StringReader(Steps);
            using var output = new StringWriter();
            using var error = new StringWriter();
            Assert.Null(await HostMcp.CLI.Native.Program.TryForwardAsync(args, input, output, error));
            Assert.Equal(Steps, await input.ReadToEndAsync());

            var options = HostMcp.ComInterop.HostTerminalFactory.CreateOptions();
            options.Provider = "fake";
            var pipeName = HostMcp.CLI.PersistentSessionManager.GetPipeName(options, instance);
            await using var server = new NamedPipeServerStream(pipeName, PipeDirection.InOut, 1,
                PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
            using var retryInput = new StringReader(Steps);
            var sent = HostMcp.CLI.Native.Program.TryForwardAsync(args, retryInput, output, error);
            await server.WaitForConnectionAsync().WaitAsync(TimeSpan.FromSeconds(5));
            using var reader = new StreamReader(server, Encoding.UTF8, leaveOpen: true);
            var line = await reader.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(5));
            using var request = JsonDocument.Parse(line!);
            Assert.Equal("BatchAsync", request.RootElement.GetProperty("method").GetString());
            Assert.Equal(Steps, request.RootElement.GetProperty("arguments")[0].GetString());
            server.Disconnect();
            Assert.Equal(1, await sent.WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.Empty(output.ToString());
            Assert.NotEmpty(error.ToString());
        }
        finally
        {
            Environment.SetEnvironmentVariable("HOSTMCP_SESSION_MANAGER_INSTANCE", previous);
        }
    }

    [Theory]
    [InlineData("send")]
    [InlineData("run")]
    public async Task Cli_HelpRendersKeyMnemonicsLiterally(string command)
    {
        // Spectre.Console reads "[enter]" in a description as a style and aborts the help page.
        var cliAssembly = typeof(HostMcp.CLI.Program).Assembly.Location;
        var help = await RunDotnetAsync(cliAssembly, [command, "--help"], new Dictionary<string, string?>());

        Assert.Equal(0, help.ExitCode);
        Assert.Contains("[enter]", help.StandardOutput, StringComparison.Ordinal);
    }

    [Fact]
    public async Task McpServer_WritesOnlyProtocolFramesToStdout()
    {
        var serverAssembly = typeof(HostMcp.McpServer.Program).Assembly.Location;
        var startInfo = CreateDotnetStartInfo(serverAssembly, []);
        startInfo.RedirectStandardInput = true;
        startInfo.RedirectStandardOutput = true;
        startInfo.RedirectStandardError = true;
        startInfo.Environment["HOSTMCP_PROVIDER"] = "fake";
        startInfo.Environment["Logging__LogLevel__Default"] = "Trace";

        using var process = Process.Start(startInfo)
            ?? throw new InvalidOperationException("Unable to start the MCP server test process.");
        var diagnostics = process.StandardError.ReadToEndAsync();

        try
        {
            await process.StandardInput.WriteLineAsync(
                """{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-03-26","capabilities":{},"clientInfo":{"name":"stdout-test","version":"1"}}}""");
            var initialize = await process.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(10));
            AssertProtocolFrame(initialize);

            await process.StandardInput.WriteLineAsync("""{"jsonrpc":"2.0","method":"notifications/initialized"}""");
            await process.StandardInput.WriteLineAsync("""{"jsonrpc":"2.0","id":2,"method":"tools/list","params":{}}""");
            var tools = await process.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(10));
            AssertProtocolFrame(tools);
            Assert.Contains("\"tools\"", tools, StringComparison.Ordinal);
        }
        finally
        {
            process.StandardInput.Close();
            await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
        }

        _ = await diagnostics;
    }

    [Fact]
    public async Task Daemon_DropsClientThatDisconnectsBeforeAccept()
    {
        var name = $"hostmcp-test-{Guid.NewGuid():N}";
        await using var server = new NamedPipeServerStream(name, PipeDirection.InOut, 1,
            PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        await using (var client = await ConnectPipeAsync(name))
        {
            Assert.True(client.IsConnected);
        }

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        Assert.False(await HostMcp.CLI.PersistentSessionManager.WaitForClientAsync(server, timeout.Token));
    }

    [Fact]
    public async Task ForegroundDaemon_UsesSingleInstanceAndStopsWithSuccess()
    {
        var cliAssembly = typeof(HostMcp.CLI.Program).Assembly.Location;
        var instance = Guid.NewGuid().ToString("N");
        var environment = new Dictionary<string, string?>
        {
            ["HOSTMCP_PROVIDER"] = "fake",
            ["HOSTMCP_SESSION_MANAGER_INSTANCE"] = instance,
        };
        var daemonStart = CreateDotnetStartInfo(cliAssembly, ["daemon", "--provider", "fake"]);
        daemonStart.RedirectStandardOutput = true;
        daemonStart.RedirectStandardError = true;
        foreach (var (key, value) in environment)
        {
            daemonStart.Environment[key] = value;
        }

        using var daemon = Process.Start(daemonStart)
            ?? throw new InvalidOperationException("Unable to start the foreground daemon.");
        var daemonOutput = daemon.StandardOutput.ReadToEndAsync();
        var daemonDiagnostics = daemon.StandardError.ReadToEndAsync();

        try
        {
            var options = HostMcp.ComInterop.HostTerminalFactory.CreateOptions();
            options.Provider = "fake";
            var pipeName = HostMcp.CLI.PersistentSessionManager.GetPipeName(options, instance);
            await using (var ready = await ConnectPipeAsync(pipeName))
            {
                Assert.True(ready.IsConnected);
            }

            var previousInstance = Environment.GetEnvironmentVariable("HOSTMCP_SESSION_MANAGER_INSTANCE");
            Environment.SetEnvironmentVariable("HOSTMCP_SESSION_MANAGER_INSTANCE", instance);
            try
            {
                await HostMcp.CLI.PersistentSessionManager
                    .RunDaemonAsync(options, CancellationToken.None)
                    .WaitAsync(TimeSpan.FromSeconds(5));
            }
            finally
            {
                Environment.SetEnvironmentVariable("HOSTMCP_SESSION_MANAGER_INSTANCE", previousInstance);
            }

            var stop = await RunDotnetAsync(
                cliAssembly,
                ["daemon", "--stop", "--provider", "fake"],
                environment);
            Assert.Equal(0, stop.ExitCode);

            await daemon.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Equal(0, daemon.ExitCode);
        }
        finally
        {
            if (!daemon.HasExited)
            {
                _ = await RunDotnetAsync(
                    cliAssembly,
                    ["daemon", "--stop", "--provider", "fake"],
                    environment);
                await daemon.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
            }
        }

        _ = await daemonOutput;
        _ = await daemonDiagnostics;
    }

    [Fact]
    public async Task Daemon_SurvivesMalformedDisconnectedAndIdleClients()
    {
        var cliAssembly = typeof(HostMcp.CLI.Program).Assembly.Location;
        var instance = Guid.NewGuid().ToString("N");
        var environment = new Dictionary<string, string?>
        {
            ["HOSTMCP_PROVIDER"] = "fake",
            ["HOSTMCP_SESSION_MANAGER_INSTANCE"] = instance,
            ["HOSTMCP_READY_TIMEOUT_SECONDS"] = null,
            ["HOSTMCP_POLL_INTERVAL_MS"] = null,
            ["HOSTMCP_ROWS"] = null,
            ["HOSTMCP_COLUMNS"] = null,
        };
        var startInfo = CreateDotnetStartInfo(cliAssembly, ["daemon", "--provider", "fake"]);
        startInfo.RedirectStandardError = true;
        foreach (var (key, value) in environment)
        {
            if (value is null)
            {
                startInfo.Environment.Remove(key);
            }
            else
            {
                startInfo.Environment[key] = value;
            }
        }

        using var daemon = Process.Start(startInfo)
            ?? throw new InvalidOperationException("Unable to start the foreground daemon.");
        var diagnostics = daemon.StandardError.ReadToEndAsync();
        var pipeName = HostMcp.CLI.PersistentSessionManager.GetPipeName(new TerminalOptions { Provider = "fake" }, instance);

        try
        {
            await using (var malformed = await ConnectPipeAsync(pipeName))
            await using (var writer = new StreamWriter(malformed, new UTF8Encoding(false), leaveOpen: true))
            {
                await writer.WriteLineAsync("{not-json");
            }

            await using (var disconnected = await ConnectPipeAsync(pipeName))
            {
            }

            await using (var idle = await ConnectPipeAsync(pipeName))
            {
                await Task.Delay(TimeSpan.FromSeconds(6));
            }

            Assert.False(daemon.HasExited);
            var read = await RunDotnetAsync(
                cliAssembly,
                ["get-text", "A", "--row", "1", "--column", "1", "--length", "3", "--provider", "fake", "--persistent", "--json"],
                environment);
            Assert.Equal(0, read.ExitCode);
            using var json = JsonDocument.Parse(read.StandardOutput);
            Assert.Equal(string.Empty, json.RootElement.GetProperty("text").GetString()?.Trim());

            var stop = await RunDotnetAsync(
                cliAssembly,
                ["daemon", "--stop", "--provider", "fake"],
                environment);
            Assert.Equal(0, stop.ExitCode);
            await daemon.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Equal(0, daemon.ExitCode);
        }
        finally
        {
            if (!daemon.HasExited)
            {
                _ = await RunDotnetAsync(
                    cliAssembly,
                    ["daemon", "--stop", "--provider", "fake"],
                    environment);
                await daemon.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
            }
        }

        _ = await diagnostics;
    }

    [Fact]
    public async Task CliRunStepsAndVerify_DecideOnTheLiveScreenAndKeepStepArgsLocal()
    {
        using var endpoint = FakeDecisionEndpoint.Start();
        var cliAssembly = typeof(HostMcp.CLI.Program).Assembly.Location;
        var id = Guid.NewGuid().ToString("N");
        const string StepValue = "CLI_STEP_SECRET";
        var stepsFile = Path.Combine(AppContext.BaseDirectory, $"run-steps-{id}.json");
        File.WriteAllText(stepsFile, $$$"""[{"text":"user id field","args":{"text":"{{{StepValue}}}"}}]""");
        var environment = new Dictionary<string, string?>
        {
            ["HOSTMCP_PROVIDER"] = "fake",
            ["HOSTMCP_SESSION_MANAGER_INSTANCE"] = id,
            ["HOSTMCP_DECISIONS"] = "on",
            ["HOSTMCP_DECISION_CONFIG"] = Path.Combine(AppContext.BaseDirectory, $"decision-{id}.json"),
            ["HOSTMCP_DECISION_ENDPOINT"] = endpoint.Address.ToString(),
            ["HOSTMCP_DECISION_FORMAT"] = "decisions",
            ["HOSTMCP_DECISION_AUTH"] = "none",
            ["HOSTMCP_DECISION_MODEL"] = "test-model",
            ["HOSTMCP_DECISION_ESCALATE"] = "none",
        };

        try
        {
            var run = await RunDotnetAsync(
                cliAssembly,
                ["-q", "run-steps", "A", "--goal", "sign on", "--steps-json", stepsFile, "--allow-cloud", "--provider", "fake", "--persistent"],
                environment);

            Assert.True(run.ExitCode == 0, run.StandardError + run.StandardOutput);
            Assert.DoesNotContain(StepValue, run.StandardOutput, StringComparison.Ordinal);
            Assert.DoesNotContain("null", run.StandardOutput, StringComparison.Ordinal);
            using (var json = JsonDocument.Parse(run.StandardOutput))
            {
                Assert.Equal("completed", json.RootElement.GetProperty("outcome").GetString());
                var step = json.RootElement.GetProperty("steps")[0];
                Assert.Equal("0", step.GetProperty("target").GetString());
                Assert.Equal("write_field", step.GetProperty("action").GetString());
                Assert.True(json.RootElement.GetProperty("timings_ms").TryGetProperty("observe", out _));
            }

            var runRequest = Assert.Single(endpoint.RequestBodies);
            Assert.DoesNotContain(StepValue[..8], runRequest, StringComparison.Ordinal);

            var verify = await RunDotnetAsync(
                cliAssembly,
                ["verify", "A", "--expect", "the logon screen is shown", "--allow-cloud", "--provider", "fake", "--persistent"],
                environment);

            Assert.True(verify.ExitCode == 0, verify.StandardError + verify.StandardOutput);
            using (var json = JsonDocument.Parse(verify.StandardOutput))
            {
                // The fake endpoint never answers the verify question, so the core reports uncertain.
                Assert.Equal("uncertain", json.RootElement.GetProperty("outcome").GetString());
                Assert.False(json.RootElement.TryGetProperty("probability", out _));
            }

            Assert.Contains(endpoint.RequestBodies, body => body.Contains("SAMPLE LOGON SCREEN", StringComparison.Ordinal));
        }
        finally
        {
            _ = await RunDotnetAsync(cliAssembly, ["daemon", "--stop", "--provider", "fake"], environment);
            File.Delete(stepsFile);
        }
    }

    [Fact]
    public async Task CliRunSteps_ReadsStepsJsonFromStandardInput()
    {
        var cliAssembly = typeof(HostMcp.CLI.Program).Assembly.Location;
        var environment = new Dictionary<string, string?> { ["HOSTMCP_PROVIDER"] = "fake" };

        var run = await RunDotnetAsync(
            cliAssembly,
            ["-q", "run-steps", "A", "--goal", "sign on", "--steps-json", "-", "--provider", "fake"],
            environment,
            standardInput: "not json");

        var output = run.StandardError + run.StandardOutput;
        Assert.NotEqual(0, run.ExitCode);
        Assert.Contains("--steps-json must contain a JSON array of steps", output, StringComparison.Ordinal);
        Assert.DoesNotContain("Option does not have a name", output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task CliDecisionSet_RequiresAnOptionBeforeWritingTheConfig()
    {
        var cliAssembly = typeof(HostMcp.CLI.Program).Assembly.Location;
        var configPath = Path.Combine(AppContext.BaseDirectory, $"decision-set-{Guid.NewGuid():N}.json");
        var environment = new Dictionary<string, string?> { ["HOSTMCP_DECISION_CONFIG"] = configPath };

        try
        {
            var empty = await RunDotnetAsync(cliAssembly, ["decision", "set"], environment);
            Assert.NotEqual(0, empty.ExitCode);
            Assert.False(File.Exists(configPath));

            var help = await RunDotnetAsync(cliAssembly, ["decision", "set", "--help"], environment);
            Assert.Equal(0, help.ExitCode);
            Assert.False(File.Exists(configPath));

            var preset = await RunDotnetAsync(cliAssembly, ["decision", "set", "--preset", "luna", "--account", "octocat"], environment);
            Assert.True(preset.ExitCode == 0, preset.StandardError + preset.StandardOutput);
            using var status = JsonDocument.Parse(preset.StandardOutput);
            Assert.Equal("octocat", status.RootElement.GetProperty("account").GetString());
            Assert.Equal("gh", status.RootElement.GetProperty("auth").GetString());
            Assert.True(File.Exists(configPath));
        }
        finally
        {
            File.Delete(configPath);
        }
    }

    private static void AssertProtocolFrame(string? frame)
    {
        Assert.False(string.IsNullOrWhiteSpace(frame));
        using var document = JsonDocument.Parse(frame!);
        Assert.Equal("2.0", document.RootElement.GetProperty("jsonrpc").GetString());
    }

    private static async Task<(int ExitCode, string StandardOutput, string StandardError)> RunDotnetAsync(
        string assembly,
        IReadOnlyList<string> arguments,
        IReadOnlyDictionary<string, string?> environment,
        string? standardInput = null)
    {
        var startInfo = CreateDotnetStartInfo(assembly, arguments);
        startInfo.RedirectStandardOutput = true;
        startInfo.RedirectStandardError = true;
        startInfo.RedirectStandardInput = standardInput is not null;
        foreach (var (key, value) in environment)
        {
            if (value is null)
            {
                startInfo.Environment.Remove(key);
            }
            else
            {
                startInfo.Environment[key] = value;
            }
        }

        using var process = Process.Start(startInfo)
            ?? throw new InvalidOperationException($"Unable to start '{assembly}'.");
        if (standardInput is not null)
        {
            await process.StandardInput.WriteAsync(standardInput);
            process.StandardInput.Close();
        }

        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(60));
        await Task.WhenAll(stdout, stderr).WaitAsync(TimeSpan.FromSeconds(5));
        return (process.ExitCode, await stdout, await stderr);
    }

    private static ProcessStartInfo CreateDotnetStartInfo(string assembly, IReadOnlyList<string> arguments)
    {
        var startInfo = new ProcessStartInfo("dotnet")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
        };
        startInfo.ArgumentList.Add(assembly);
        foreach (var argument in arguments)
        {
            startInfo.ArgumentList.Add(argument);
        }

        return startInfo;
    }

    private static async Task<NamedPipeClientStream> ConnectPipeAsync(string pipeName)
    {
        var pipe = new NamedPipeClientStream(
            ".",
            pipeName,
            PipeDirection.InOut,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        await pipe.ConnectAsync(10_000).WaitAsync(TimeSpan.FromSeconds(10));
        return pipe;
    }

    private sealed class FakeDecisionEndpoint : IDisposable
    {
        private readonly HttpListener _listener;
        private readonly Task _serveTask;
        private readonly ConcurrentQueue<string> _requestBodies = new();

        private FakeDecisionEndpoint(HttpListener listener, Uri address)
        {
            _listener = listener;
            Address = address;
            _serveTask = Task.Run(ServeAsync);
        }

        public Uri Address { get; }

        public IReadOnlyCollection<string> RequestBodies => _requestBodies.ToArray();

        public static FakeDecisionEndpoint Start()
        {
            using var reservation = new TcpListener(IPAddress.Loopback, 0);
            reservation.Start();
            var port = ((IPEndPoint)reservation.LocalEndpoint).Port;
            reservation.Stop();

            var address = new Uri($"http://127.0.0.1:{port}/x");
            var listener = new HttpListener();
            listener.Prefixes.Add($"http://127.0.0.1:{port}/");
            listener.Start();
            return new FakeDecisionEndpoint(listener, address);
        }

        public void Dispose()
        {
            _listener.Close();
            try
            {
                _serveTask.GetAwaiter().GetResult();
            }
            catch (HttpListenerException)
            {
            }
            catch (ObjectDisposedException)
            {
            }
        }

        private async Task ServeAsync()
        {
            while (_listener.IsListening)
            {
                HttpListenerContext context;
                try
                {
                    context = await _listener.GetContextAsync();
                }
                // Dispose can close the listener between the IsListening check and GetContextAsync; that throws
                // InvalidOperationException, ArgumentException or ObjectDisposedException, not HttpListenerException.
                catch (Exception ex) when (ex is ObjectDisposedException || !_listener.IsListening)
                {
                    return;
                }

                using (var reader = new StreamReader(context.Request.InputStream, context.Request.ContentEncoding))
                {
                    _requestBodies.Enqueue(await reader.ReadToEndAsync());
                }

                var response = Encoding.UTF8.GetBytes(
                    """{"answers":{"q0":{"choice":"c0","confidence":0.99},"q1":{"choice":"c0","confidence":0.99}}}""");
                context.Response.ContentType = "application/json";
                context.Response.ContentLength64 = response.Length;
                await context.Response.OutputStream.WriteAsync(response);
                context.Response.Close();
            }
        }
    }
}
