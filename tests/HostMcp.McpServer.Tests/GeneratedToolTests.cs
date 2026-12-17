using System.ComponentModel;
using System.Reflection;
using System.Text;
using System.Text.Json;
using HostMcp.ComInterop;
using HostMcp.Core.Services;
using LocalDecisions;
using ModelContextProtocol.Server;
using Xunit;

namespace HostMcp.McpServer.Tests;

/// <summary>
/// Verifies that the source generator produced exactly the documented MCP tool surface. These
/// tests are the guard against the tool list silently drifting from
/// <see cref="IHostTerminalService"/>.
/// </summary>
public class GeneratedToolTests
{
    private static readonly string[] ExpectedTools =
    [
        "list_sessions",
        "connect_session",
        "disconnect_session",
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
        "transfer_file",
        "batch",
        "host_choose",
        "host_run",
        "host_run_steps",
        "host_verify",
    ];

    private static IReadOnlyList<MethodInfo> ToolMethods()
        => [.. typeof(Program).Assembly
            .GetTypes()
            .Where(t => t.GetCustomAttribute<McpServerToolTypeAttribute>() is not null)
            .SelectMany(t => t.GetMethods(BindingFlags.Public | BindingFlags.Static))
            .Where(m => m.GetCustomAttribute<McpServerToolAttribute>() is not null)];

    [Fact]
    public void Generator_EmittedAToolTypeForTheService()
    {
        var toolTypes = typeof(Program).Assembly
            .GetTypes()
            .Where(t => t.GetCustomAttribute<McpServerToolTypeAttribute>() is not null)
            .ToList();

        Assert.Single(toolTypes);
        Assert.Equal("HostTerminalTools", toolTypes[0].Name);
    }

    [Fact]
    public void Generator_EmittedExactlyTheDocumentedTools()
    {
        var names = ToolMethods()
            .Select(m => m.GetCustomAttribute<McpServerToolAttribute>()!.Name)
            .ToList();

        Assert.Equal(ExpectedTools.Order(), names.Order());
    }

    [Fact]
    public void ToolCount_MatchesTheServiceInterface()
    {
        var serviceMethods = typeof(IHostTerminalService).GetMethods().Length;

        Assert.Equal(serviceMethods, ToolMethods().Count);
    }

    [Fact]
    public void EveryTool_CarriesADescriptionForTheModel()
    {
        foreach (var method in ToolMethods())
        {
            var description = method.GetCustomAttribute<DescriptionAttribute>();

            Assert.NotNull(description);
            Assert.False(string.IsNullOrWhiteSpace(description!.Description));
        }
    }

    [Fact]
    public void EveryToolParameter_CarriesADescription()
    {
        foreach (var method in ToolMethods())
        {
            foreach (var parameter in method.GetParameters())
            {
                if (parameter.ParameterType == typeof(CancellationToken))
                {
                    continue;
                }

                var description = parameter.GetCustomAttribute<DescriptionAttribute>();
                Assert.True(
                    description is not null && !string.IsNullOrWhiteSpace(description.Description),
                    $"{method.Name}.{parameter.Name} has no [Description].");
            }
        }
    }

    [Fact]
    public void HostChoose_AcceptsOptionalStringArrayPlanSteps()
    {
        var hostChoose = Assert.Single(ToolMethods(), method =>
            method.GetCustomAttribute<McpServerToolAttribute>()!.Name == "host_choose");
        var steps = Assert.Single(hostChoose.GetParameters(), parameter => parameter.Name == "steps");

        Assert.Equal(typeof(string[]), steps.ParameterType);
        Assert.True(steps.IsOptional);
    }

    [Fact]
    public void HostChoose_ExposesAutoLabelsAsOptionalOptIn()
    {
        var hostChoose = Assert.Single(ToolMethods(), method =>
            method.GetCustomAttribute<McpServerToolAttribute>()!.Name == "host_choose");
        var autoLabels = Assert.Single(hostChoose.GetParameters(), parameter => parameter.Name == "autoLabels");

        Assert.Equal(typeof(bool), autoLabels.ParameterType);
        Assert.True(autoLabels.IsOptional);
    }

    [Fact]
    public void HostRun_ExposesPlanAndValueSlotsAsJsonStrings()
    {
        var hostRun = Assert.Single(ToolMethods(), method =>
            method.GetCustomAttribute<McpServerToolAttribute>()!.Name == "host_run");

        Assert.Equal(typeof(string), Assert.Single(hostRun.GetParameters(), parameter => parameter.Name == "steps").ParameterType);
        Assert.Equal(typeof(string), Assert.Single(hostRun.GetParameters(), parameter => parameter.Name == "values").ParameterType);
        Assert.True(Assert.Single(hostRun.GetParameters(), parameter => parameter.Name == "autoLabels").IsOptional);
    }

    [Fact]
    public void NativeCliRouter_EncodesServiceArgumentsAndRejectsLocalOnlyOrOptedOutCommands()
    {
        Assert.True(HostMcp.CLI.Native.NativeCommandRouter.TryRoute(
            ["get-cursor", "A", "--provider", "fake", "--json"],
            out var route));
        Assert.NotNull(route);
        Assert.Equal("GetCursorAsync", route!.Method);
        Assert.Equal("fake", route.ProviderOverride);
        using (var arguments = JsonDocument.Parse(route.ArgumentsJson))
        {
            Assert.Equal("A", arguments.RootElement[0].GetString());
        }

        Assert.False(HostMcp.CLI.Native.NativeCommandRouter.TryRoute(["decision", "status"], out _));
        Assert.False(HostMcp.CLI.Native.NativeCommandRouter.TryRoute(
            ["get-cursor", "A", "--no-persistent"],
            out _));
    }

    [Fact]
    public void HostRunSteps_IsTheOnlyToolExplicitlyMarkedDestructive()
    {
        var destructive = ToolMethods()
            .Where(method => method.GetCustomAttributesData()
                .Single(data => data.AttributeType == typeof(McpServerToolAttribute))
                .NamedArguments.Any(argument => argument.MemberName == "Destructive" && Equals(argument.TypedValue.Value, true)))
            .Select(method => method.GetCustomAttribute<McpServerToolAttribute>()!.Name);

        Assert.Equal(["host_run_steps"], destructive);
    }

    [Fact]
    public void NativeCliRouter_PreservesTheApprovedPairsWithoutMixingInSteps()
    {
        const string allowed = """[{"label":"Read heading","action":"read_field","args":{"fieldIndex":0}}]""";
        string[] args = ["run-steps", "A", "--goal", "Check", "--allowed", allowed];
        Assert.True(HostMcp.CLI.Native.NativeCommandRouter.TryRoute(args, out var run));
        using var arguments = JsonDocument.Parse(run!.ArgumentsJson);
        Assert.Equal(JsonValueKind.Null, arguments.RootElement[2].ValueKind);
        Assert.Equal(allowed, arguments.RootElement[9].GetString());
        Assert.False(HostMcp.CLI.Native.NativeCommandRouter.TryRoute([.. args, "--step", "Other"], out _));
    }

    [Fact]
    public void NativeCliRouter_RoutesDecisionCommandsWithTheSameServiceArguments()
    {
        Assert.True(HostMcp.CLI.Native.NativeCommandRouter.TryRoute(
            ["-q", "verify", "A", "--expect", "sign-on complete", "--threshold", "0.8", "--model", "luna", "--allow-cloud"],
            out var verify));
        Assert.Equal("HostVerifyAsync", verify!.Method);
        Assert.Equal(
            """["A","sign-on complete",true,0.8,"luna",null,null]""",
            Encoding.UTF8.GetString(verify.ArgumentsJson));

        Assert.True(HostMcp.CLI.Native.NativeCommandRouter.TryRoute(
            ["run-steps", "A", "--goal", "sign on", "--step", "user id field", "--step", "press enter",
                "--account", "me", "--escalate", "none", "--quiet"],
            out var run));
        Assert.Equal("HostRunStepsAsync", run!.Method);
        Assert.Equal(
            """["A","sign on","[\u0022user id field\u0022,\u0022press enter\u0022]",false,0.75,false,null,"me","none"]""",
            Encoding.UTF8.GetString(run.ArgumentsJson));
        using (var arguments = JsonDocument.Parse(run.ArgumentsJson))
        {
            Assert.Equal(2, JsonDocument.Parse(arguments.RootElement[2].GetString()!).RootElement.GetArrayLength());
        }

        Assert.True(HostMcp.CLI.Native.NativeCommandRouter.TryRoute(
            ["choose", "A", "--goal", "sign on", "--steps", """["user id","password"]""", "--model", "ms11", "--json"],
            out var choose));
        Assert.Equal("HostChooseAsync", choose!.Method);
        Assert.Equal(
            """["A","sign on",null,false,["user id","password"],false,"ms11",null,null]""",
            Encoding.UTF8.GetString(choose.ArgumentsJson));
    }

    [Theory]
    [InlineData("choose", "A", "--goal", "sign on")]
    [InlineData("choose", "A", "--goal", "sign on", "--steps", "{}", "--json")]
    [InlineData("run-steps", "A", "--goal", "sign on", "--steps-json", "-")]
    [InlineData("run-steps", "A", "--goal", "sign on")]
    [InlineData("run-steps", "A", "--goal", "sign on", "--step", "x", "--threshold", "high")]
    [InlineData("verify", "A", "--expect", "ok", "--threshold", "NaN")]
    [InlineData("verify", "A")]
    public void NativeCliRouter_FallsBackForInputItCannotEncode(params string[] args)
    {
        Assert.False(HostMcp.CLI.Native.NativeCommandRouter.TryRoute(args, out _));
    }

    [Fact]
    public void ManagedCli_AttachesStdinStepsJsonSoTheParserAcceptsIt()
    {
        Assert.Equal(
            ["run-steps", "A", "--steps-json=-", "--allow-cloud", "--", "--steps-json", "-"],
            HostMcp.CLI.Program.NormalizeStdinArguments(
                ["run-steps", "A", "--steps-json", "-", "--allow-cloud", "--", "--steps-json", "-"]));
        Assert.Equal(
            ["run-steps", "A", "--steps-json", "plan.json"],
            HostMcp.CLI.Program.NormalizeStdinArguments(["run-steps", "A", "--steps-json", "plan.json"]));
    }

    [Fact]
    public void NativeCliRouter_RendersDecisionResultsLikeTheManagedCli()
    {
        var verify = HostVerifyResult.From(
            new VerifyResult("uncertain", "sign-on complete", null, 0.75, "test-model", 12),
            new Dictionary<string, long> { ["collect"] = 1, ["decide"] = 12, ["total"] = 13 });
        var run = new RunResult(
            "failed",
            "sign on",
            [
                new RunStepResult(1, "user id field", "executed", "1", "USERID:", "write_field", 0.99, 0.98, "test-model")
                {
                    Result = new HostRunStepActionResult(1),
                    TimingsMs = new Dictionary<string, long> { ["observe"] = 1, ["decide"] = 2, ["act"] = 3 },
                },
                new RunStepResult(2, "press enter", "failed", "keyboard", "keyboard", "send_keys", 0.9, 0.9, "test-model")
                {
                    Error = "send_keys needs args.keys for this step.",
                },
            ],
            1)
        {
            TimingsMs = new Dictionary<string, long> { ["observe"] = 2, ["decide"] = 4, ["act"] = 3, ["total"] = 9 },
        };

        AssertNativeMatchesManaged(["verify", "A", "--expect", "sign-on complete"], verify, expectedExitCode: 0);
        AssertNativeMatchesManaged(["run-steps", "A", "--goal", "sign on", "--step", "x"], run, expectedExitCode: 1);
    }

    private static void AssertNativeMatchesManaged<T>(string[] command, T result, int expectedExitCode)
        where T : notnull
    {
        // The daemon writes snake_case JSON including nulls; the managed proxy reads it back into the declared type.
        var daemonOptions = new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
            PropertyNameCaseInsensitive = true,
        };
        var daemonJson = JsonSerializer.Serialize(result, daemonOptions);
        var withoutNulls = typeof(HostMcp.CLI.Program).Assembly
            .GetType("HostMcp.CLI.JsonOutput", throwOnError: true)!
            .GetMethod("WithoutNulls", [typeof(string)])!;
        var managed = (string)withoutNulls.Invoke(
            null,
            [JsonSerializer.Serialize(JsonSerializer.Deserialize<T>(daemonJson, daemonOptions), ToolInvoker.JsonOptions)])!;

        Assert.True(HostMcp.CLI.Native.NativeCommandRouter.TryRoute(command, out var route));
        using var document = JsonDocument.Parse(daemonJson);
        using var output = new StringWriter();
        using var error = new StringWriter();
        var exitCode = HostMcp.CLI.Native.NativeCommandRouter.RenderResult(route!, document.RootElement, output, error);

        Assert.Equal(expectedExitCode, exitCode);
        Assert.Equal(managed, output.ToString().TrimEnd());
        Assert.DoesNotContain("null", managed, StringComparison.Ordinal);
        Assert.Contains("\"timings_ms\"", managed, StringComparison.Ordinal);
    }

    [Fact]
    public void EveryTool_ReturnsSerializedJson()
    {
        foreach (var method in ToolMethods())
        {
            Assert.Equal(typeof(Task<string>), method.ReturnType);
        }
    }

    [Fact]
    public async Task Tool_ReturnsAStructuredError_WhenNoEmulatorIsAvailable()
    {
        var previous = ToolServices.IsConfigured ? ToolServices.HostTerminal : null;
        try
        {
            var options = HostTerminalFactory.CreateOptions();
            options.Provider = "pcomm";
            var (service, manager) = HostTerminalFactory.Create(options);

            using (manager)
            {
                ToolServices.Configure(service);

                var json = await ToolInvoker.InvokeAsync("list_sessions", () => service.ListSessionsAsync("pcomm"));

                // On a CI agent PCOMM is absent, so the tool must fail gracefully with an
                // explanatory payload instead of throwing across the protocol boundary.
                Assert.Contains("\"success\"", json, StringComparison.Ordinal);
            }
        }
        finally
        {
            if (previous is not null)
            {
                ToolServices.Configure(previous);
            }
            else
            {
                ToolServices.Reset();
            }
        }
    }

    [Fact]
    public void ToolInvoker_RendersErrorsAsSnakeCaseJson()
    {
        var json = ToolInvoker.Error("get_screen", "boom", "terminal");

        Assert.Contains("\"error_message\"", json, StringComparison.Ordinal);
        Assert.Contains("\"error_kind\":\"terminal\"", json, StringComparison.Ordinal);
        Assert.Contains("\"is_error\":true", json, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ToolInvoker_ConvertsMissingProviderIntoAnErrorPayload()
    {
        var json = await ToolInvoker.InvokeAsync<string>(
            "connect_session",
            () => throw new HostMcp.Core.Terminal.NoProviderAvailableException("no emulator"));

        Assert.Contains("\"error_kind\":\"no_provider\"", json, StringComparison.Ordinal);
        Assert.Contains("no emulator", json, StringComparison.Ordinal);
    }
}
