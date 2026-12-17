using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using HostMcp.Core.Models;
using HostMcp.Core.Providers;
using HostMcp.Core.Services;
using HostMcp.Core.Terminal;
using Xunit;

namespace HostMcp.Core.Tests;

/// <summary>
/// End-to-end tests of the tool surface against the in-memory provider. They deliberately use no
/// emulator so they run identically on a developer machine and in CI.
/// </summary>
public class HostTerminalServiceTests
{
    private static (IHostTerminalService Service, TerminalSessionManager Manager, FakeTerminalProvider Provider) Create()
    {
        var provider = new FakeTerminalProvider("A", "B");
        var options = new TerminalOptions
        {
            Provider = "fake",
            PollInterval = TimeSpan.FromMilliseconds(1),
            SettleDelay = TimeSpan.Zero,
            ReadyTimeout = TimeSpan.FromSeconds(5),
            WaitForTextTimeout = TimeSpan.FromSeconds(5),
        };

        var manager = new TerminalSessionManager([provider], options);
        var sync = new ReadySynchronizer(options, new RecordingDelayProvider());
        return (new HostTerminalService(manager, options, sync), manager, provider);
    }

    private static void ArrangeSignOnScreen(FakeTerminalSession session)
    {
        session.Poke(1, 1, "SIGN ON");
        session.AddField(3, 1, 9, FieldAttributes.Protected, "USERID:");
        session.AddField(3, 11, 8);
        session.AddField(4, 1, 9, FieldAttributes.Protected, "PASSWORD:");
        session.AddField(4, 11, 8, FieldAttributes.Hidden);
    }

    [Fact]
    public async Task ListSessions_ReportsTheProviderSessions()
    {
        var (service, manager, _) = Create();
        using (manager)
        {
            var result = await service.ListSessionsAsync();

            Assert.True(result.Success);
            Assert.Equal("fake", result.Provider);
            Assert.Equal(["A", "B"], result.Sessions.Select(s => s.Name).Order());
        }
    }

    [Fact]
    public async Task ConnectSession_ReportsThePresentationSpaceSize()
    {
        var (service, manager, _) = Create();
        using (manager)
        {
            var result = await service.ConnectSessionAsync("A");

            Assert.True(result.Success);
            Assert.Equal(24, result.Rows);
            Assert.Equal(80, result.Columns);
        }
    }

    [Fact]
    public async Task DisconnectSession_ReportsFailure_WhenNothingWasOpen()
    {
        var (service, manager, _) = Create();
        using (manager)
        {
            var result = await service.DisconnectSessionAsync("A");

            Assert.False(result.Success);
        }
    }

    [Fact]
    public async Task GetScreen_ReturnsFieldsCursorAndOia()
    {
        var (service, manager, provider) = Create();
        using (manager)
        {
            ArrangeSignOnScreen(provider.Sessions["A"]);

            var screen = await service.GetScreenAsync("A");

            Assert.True(screen.Success);
            Assert.Equal(4, screen.Fields.Count);
            Assert.StartsWith("SIGN ON", screen.Text, StringComparison.Ordinal);
            Assert.Equal(1, screen.CursorRow);
            Assert.False(screen.Oia.InputInhibited);
        }
    }

    [Fact]
    public async Task GetScreen_MasksHiddenFieldContent()
    {
        var (service, manager, provider) = Create();
        using (manager)
        {
            var session = provider.Sessions["A"];
            session.AddField(1, 1, 8, FieldAttributes.Hidden, "SECRET");

            var screen = await service.GetScreenAsync("A");

            Assert.Equal(string.Empty, screen.Fields[0].Text);
            Assert.True(screen.Fields[0].Hidden);
        }
    }

    [Fact]
    public async Task ReadField_ResolvesByIndexAndByCoordinate()
    {
        var (service, manager, provider) = Create();
        using (manager)
        {
            ArrangeSignOnScreen(provider.Sessions["A"]);

            var byIndex = await service.ReadFieldAsync("A", fieldIndex: 0);
            var byCoordinate = await service.ReadFieldAsync("A", row: 3, column: 3);

            Assert.Equal("USERID:", byIndex.Field!.Text);
            Assert.Equal(byIndex.Field.Index, byCoordinate.Field!.Index);
        }
    }

    [Fact]
    public async Task ReadField_WithoutAnyAddress_Fails()
    {
        var (service, manager, provider) = Create();
        using (manager)
        {
            ArrangeSignOnScreen(provider.Sessions["A"]);

            await Assert.ThrowsAsync<ArgumentException>(() => service.ReadFieldAsync("A"));
        }
    }

    [Fact]
    public void HostChooseTargets_UseOnlyFieldMetadataOrCallerLabels()
    {
        var fields = new[]
        {
            new ScreenField(0, 1, 1, 8, FieldAttributes.Protected, "ACCOUNT "),
            new ScreenField(1, 2, 1, 12, FieldAttributes.None, "PRIVATE VALUE"),
            new ScreenField(2, 3, 1, 8, FieldAttributes.Hidden, "PASSWORD"),
        };

        var targets = HostTerminalService.CreateDecisionTargets(fields, """{"1":"account search"}""");
        var metadataTargets = HostTerminalService.CreateDecisionTargets(fields, null);

        Assert.Equal(["1"], targets.Keys);
        Assert.Equal("account search", targets["1"]);
        Assert.Equal(["0", "1"], metadataTargets.Keys.Order());
        Assert.Contains("row 1", metadataTargets["0"], StringComparison.Ordinal);
        var allLabels = string.Join(' ', targets.Values.Concat(metadataTargets.Values));
        Assert.DoesNotContain("ACCOUNT", allLabels, StringComparison.Ordinal);
        Assert.DoesNotContain("PRIVATE VALUE", allLabels, StringComparison.Ordinal);
        Assert.DoesNotContain("PASSWORD", allLabels, StringComparison.Ordinal);
    }

    [Fact]
    public void HostChooseTargets_RejectLabelsForHiddenOrUnknownFields()
    {
        var fields = new[]
        {
            new ScreenField(0, 1, 1, 8, FieldAttributes.Hidden, "PASSWORD"),
        };

        Assert.Throws<ArgumentException>(
            () => HostTerminalService.CreateDecisionTargets(fields, """{"0":"password"}"""));
    }

    [Fact]
    public async Task HostChooseAutoLabels_UsesFakeScreenTextAndOmitsHiddenFields()
    {
        var provider = FakeTerminalProvider.CreateDemo();
        var screen = await provider.Sessions["A"].GetScreenAsync();

        var targets = HostTerminalService.CreateDecisionTargets(screen, null, autoLabels: true);

        Assert.Equal(["0"], targets.Keys);
        Assert.Equal("Userid", targets["0"]);
        Assert.DoesNotContain("Password", string.Join(' ', targets.Values), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task HostChooseAutoLabels_UsesProtectedTextAndFallsBackToTheRowAbove()
    {
        var session = new FakeTerminalSession();
        session.Poke(2, 1, "SECRET99 HIDDENXX    Account____:");
        session.AddField(2, 1, 8, FieldAttributes.None, "SECRET99");
        session.AddField(2, 10, 8, FieldAttributes.Hidden | FieldAttributes.Protected, "HIDDENXX");
        session.AddField(3, 30, 8);
        var screen = await session.GetScreenAsync();

        var targets = HostTerminalService.CreateDecisionTargets(screen, null, autoLabels: true);

        Assert.Equal("Account", targets["2"]);
        var allLabels = string.Join(' ', targets.Values);
        Assert.DoesNotContain("SECRET99", allLabels, StringComparison.Ordinal);
        Assert.DoesNotContain("HIDDENXX", allLabels, StringComparison.Ordinal);
    }

    [Fact]
    public async Task HostChooseAutoLabels_ExplicitLabelsWinAndLabelsAreLimitedToFortyCharacters()
    {
        var session = new FakeTerminalSession();
        session.Poke(1, 1, new string('A', 50) + "::::");
        session.AddField(1, 56, 8);
        var screen = await session.GetScreenAsync();

        var autoTargets = HostTerminalService.CreateDecisionTargets(screen, null, autoLabels: true);
        var customTargets = HostTerminalService.CreateDecisionTargets(
            screen,
            """{"0":"caller label"}""",
            autoLabels: true);

        Assert.Equal(40, autoTargets["0"].Length);
        Assert.Equal("caller label", customTargets["0"]);
    }

    [Fact]
    public async Task HostChoose_RequiresDecisionSwitchBeforeConnecting()
    {
        var previous = Environment.GetEnvironmentVariable("HOSTMCP_DECISIONS");
        Environment.SetEnvironmentVariable("HOSTMCP_DECISIONS", "off");
        try
        {
            var (service, manager, _) = Create();
            using (manager)
            {
                var error = await Assert.ThrowsAsync<InvalidOperationException>(
                    () => service.HostChooseAsync("not-a-session", "find an input field"));

                Assert.Contains("HOSTMCP_DECISIONS", error.Message, StringComparison.OrdinalIgnoreCase);
            }
        }
        finally
        {
            Environment.SetEnvironmentVariable("HOSTMCP_DECISIONS", previous);
        }
    }

    [Fact]
    public async Task HostChoosePlan_MapsBothStepsInOneDecisionRequest()
    {
        const string Response = """
            {"answers":{
              "q0":{"choice":"c1","confidence":0.99},
              "q1":{"choice":"c2","confidence":0.99},
              "q2":{"choice":"c3","confidence":0.99},
              "q3":{"choice":"c2","confidence":0.99}
            },
            "usage":{"input_tokens":14,"output_tokens":6}}
            """;
        using var endpoint = DecisionEndpoint.Start(Response);
        using var environment = new DecisionEnvironment(endpoint.Address);
        var (service, manager, provider) = Create();
        using (manager)
        {
            var session = provider.Sessions["A"];
            session.AddField(1, 1, 8, FieldAttributes.Protected, "USER ID:");
            session.AddField(1, 11, 8);
            session.AddField(2, 1, 12, FieldAttributes.Protected, "TRANSACTION:");
            session.AddField(2, 15, 8);

            var result = await service.HostChooseAsync(
                "A",
                "Fill the user id and transaction code fields",
                steps: ["user id field", "transaction code field"]);

            var plan = Assert.IsType<HostChoosePlanResult>(result);
            Assert.Equal("selected", plan.Outcome);
            Assert.Equal(["collect", "decide", "total"], plan.TimingsMs.Keys.Order());
            Assert.Equal(2, plan.Steps.Count);
            Assert.Equal(("user id field", "selected", "1", "write_field"),
                (plan.Steps[0].Text, plan.Steps[0].Outcome, plan.Steps[0].Target, plan.Steps[0].Action));
            Assert.Equal("test-model", plan.Steps[0].Model);
            Assert.Equal(("transaction code field", "selected", "3", "write_field"),
                (plan.Steps[1].Text, plan.Steps[1].Outcome, plan.Steps[1].Target, plan.Steps[1].Action));
            Assert.Equal(1, endpoint.RequestCount);

            var json = await ToolInvoker.InvokeAsync("host_choose", () => Task.FromResult<object>(result));
            using var serialized = JsonDocument.Parse(json);
            Assert.Equal("selected", serialized.RootElement.GetProperty("outcome").GetString());
            Assert.Equal("1", serialized.RootElement.GetProperty("steps")[0].GetProperty("target").GetString());
            Assert.Equal("test-model", serialized.RootElement.GetProperty("steps")[0].GetProperty("model").GetString());
            Assert.Equal("test-model", serialized.RootElement.GetProperty("model").GetString());
            Assert.Equal(0, serialized.RootElement.GetProperty("escalations").GetInt32());
            Assert.Equal(14, serialized.RootElement.GetProperty("input_tokens").GetInt32());
            Assert.Equal(6, serialized.RootElement.GetProperty("output_tokens").GetInt32());
            Assert.True(serialized.RootElement.GetProperty("timings_ms").TryGetProperty("collect", out _));

            using var request = JsonDocument.Parse(endpoint.LastRequestBody!);
            using var requestedPlan = JsonDocument.Parse(request.RootElement.GetProperty("input").GetString()!);
            Assert.Equal(2, requestedPlan.RootElement.GetProperty("plan").GetArrayLength());
        }
    }

    [Fact]
    public async Task HostChoosePlan_ReturnsPartialWhenOneStepIsBelowThreshold()
    {
        const string Response = """
            {"answers":{
              "q0":{"choice":"c1","confidence":0.99},
              "q1":{"choice":"c2","confidence":0.99},
              "q2":{"choice":"c3","confidence":0.70},
              "q3":{"choice":"c2","confidence":0.99}
            }}
            """;
        using var endpoint = DecisionEndpoint.Start(Response);
        using var environment = new DecisionEnvironment(endpoint.Address);
        var (service, manager, provider) = Create();
        using (manager)
        {
            var session = provider.Sessions["A"];
            session.AddField(1, 1, 8, FieldAttributes.Protected, "USER ID:");
            session.AddField(1, 11, 8);
            session.AddField(2, 1, 12, FieldAttributes.Protected, "TRANSACTION:");
            session.AddField(2, 15, 8);

            var result = await service.HostChooseAsync(
                "A",
                "Fill the user id and transaction code fields",
                steps: ["user id field", "transaction code field"]);

            var plan = Assert.IsType<HostChoosePlanResult>(result);
            Assert.Equal("partial", plan.Outcome);
            Assert.Equal("selected", plan.Steps[0].Outcome);
            Assert.Equal("1", plan.Steps[0].Target);
            Assert.Equal("abstained", plan.Steps[1].Outcome);
            Assert.Null(plan.Steps[1].Target);
            Assert.Equal(1, endpoint.RequestCount);
        }
    }

    [Fact]
    public async Task HostChoose_ReportsEscalationAndCombinedTokenUsage()
    {
        const string FastResponse = """
                {"answers":{
                  "q0":{"choice":"c0","confidence":0.50},
                  "q1":{"choice":"c0","confidence":0.99}
                },
                "usage":{"input_tokens":2,"output_tokens":1}}
                """;
        const string EscalationResponse = """
                {"answers":{
                  "q0":{"choice":"c0","confidence":0.99},
                  "q1":{"choice":"c1","confidence":0.99}
                },
                "usage":{"input_tokens":5,"output_tokens":3}}
                """;
        using var endpoint = DecisionEndpoint.Start(FastResponse, EscalationResponse);
        using var environment = new DecisionEnvironment(endpoint.Address, "test-escalator");
        var (service, manager, provider) = Create();
        using (manager)
        {
            provider.Sessions["A"].AddField(1, 1, 8);

            var result = Assert.IsType<HostChooseResult>(
                await service.HostChooseAsync("A", "read the user id field"));

            Assert.Equal("selected", result.Outcome);
            Assert.Equal("read_field", result.Action);
            Assert.True(result.Escalated);
            Assert.Equal("test-escalator", result.Model);
            Assert.Equal(7, result.InputTokens);
            Assert.Equal(4, result.OutputTokens);

            var json = await ToolInvoker.InvokeAsync("host_choose", () => Task.FromResult<object>(result));
            using var serialized = JsonDocument.Parse(json);
            Assert.True(serialized.RootElement.GetProperty("escalated").GetBoolean());
            Assert.Equal(7, serialized.RootElement.GetProperty("input_tokens").GetInt32());
            Assert.Equal(4, serialized.RootElement.GetProperty("output_tokens").GetInt32());
        }
    }

    [Fact]
    public async Task HostChoosePlan_RejectsInvalidStepsBeforeSendingRequest()
    {
        using var endpoint = DecisionEndpoint.Start("""{"answers":{}}""");
        using var environment = new DecisionEnvironment(endpoint.Address);
        var (service, manager, _) = Create();
        using (manager)
        {
            await Assert.ThrowsAsync<ArgumentException>(() => service.HostChooseAsync(
                "A",
                "Fill fields",
                steps: ["valid step", new string('x', 201)]));

            Assert.Equal(0, endpoint.RequestCount);
        }
    }

    [Fact]
    public async Task HostRun_ResolvesFieldsPerScreenAndKeepsValuesOutOfDecisionRequests()
    {
        const string FirstResponse = """
                {"answers":{
                  "q0":{"choice":"c1","confidence":0.99},
                  "q1":{"choice":"c0","confidence":0.99}
                }}
                """;
        const string SecondResponse = """
                {"answers":{
                  "q0":{"choice":"c3","confidence":0.99},
                  "q1":{"choice":"c0","confidence":0.99}
                }}
                """;
        using var endpoint = DecisionEndpoint.Start(FirstResponse, SecondResponse);
        using var environment = new DecisionEnvironment(endpoint.Address);
        var (service, manager, provider) = Create();
        using (manager)
        {
            var session = provider.Sessions["A"];
            ArrangeSignOnScreen(session);
            session.EnqueueHostResponse(s =>
            {
                s.Poke(4, 1, "TRANSACTION >>>:");
                s.AddField(4, 21, 8);
            });

            var result = await service.HostRunAsync(
                "A",
                "Fill the user id then transaction fields",
                """
                    [
                      {"text":"user id field","value":"userId"},
                      {"text":"submit the sign-on screen","keys":"[enter]"},
                      {"text":"transaction field","value":"transaction"}
                    ]
                    """,
                """{"userId":"USER_VALUE_NEVER_SENT","transaction":"TX_VALUE_NEVER_SENT"}""");

            Assert.True(result.Success);
            Assert.Equal(["executed", "executed", "executed"], result.Steps.Select(step => step.Outcome));
            Assert.Equal(["write_field", "send_keys", "write_field"], result.Steps.Select(step => step.Action));
            Assert.Equal("test-model", result.Steps[0].Model);
            Assert.Equal("test-model", result.Steps[2].Model);
            var finalScreen = await session.GetScreenAsync();
            Assert.Equal("USER_VAL", finalScreen.Fields[1].TrimmedText);
            Assert.Equal("TX_VALUE", finalScreen.Fields[4].TrimmedText);
            Assert.Equal(2, endpoint.RequestCount);
            Assert.All(endpoint.RequestBodies, body =>
            {
                Assert.DoesNotContain("USER_VALUE_NEVER_SENT", body, StringComparison.Ordinal);
                Assert.DoesNotContain("TX_VALUE_NEVER_SENT", body, StringComparison.Ordinal);
            });
            var resultJson = JsonSerializer.Serialize(result);
            Assert.DoesNotContain("USER_VALUE_NEVER_SENT", resultJson, StringComparison.Ordinal);
            Assert.DoesNotContain("TX_VALUE_NEVER_SENT", resultJson, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task HostRun_StopsAtTheFirstAbstainedStep()
    {
        using var endpoint = DecisionEndpoint.Start("""{"answers":{}}""");
        using var environment = new DecisionEnvironment(endpoint.Address);
        var (service, manager, provider) = Create();
        using (manager)
        {
            var session = provider.Sessions["A"];
            ArrangeSignOnScreen(session);

            var result = await service.HostRunAsync(
                "A",
                "Fill the fields",
                """
                    [
                      {"text":"user id field","value":"userId"},
                      {"text":"password field","value":"password"}
                    ]
                    """,
                """{"userId":"LOCAL1","password":"LOCAL2"}""");

            Assert.False(result.Success);
            Assert.Equal(["abstained", "not_run"], result.Steps.Select(step => step.Outcome));
            Assert.Equal(string.Empty, (await session.GetScreenAsync()).Fields[1].TrimmedText);
            Assert.Equal(1, endpoint.RequestCount);
        }
    }

    [Fact]
    public async Task HostChoose_SendsThePerCallModelOverride()
    {
        using var endpoint = DecisionEndpoint.Start("""
            {"answers":{"q0":{"choice":"c0","confidence":0.99},"q1":{"choice":"c0","confidence":0.99}}}
            """);
        using var environment = new DecisionEnvironment(endpoint.Address);
        var (service, manager, provider) = Create();
        using (manager)
        {
            provider.Sessions["A"].AddField(1, 1, 8);

            var result = Assert.IsType<HostChooseResult>(
                await service.HostChooseAsync("A", "fill the field", model: "override-model"));

            Assert.Equal("override-model", result.Model);
            using var request = JsonDocument.Parse(endpoint.LastRequestBody!);
            Assert.Equal("override-model", request.RootElement.GetProperty("model").GetString());
        }
    }

    [Fact]
    public async Task HostRunSteps_OnlyUsesTheSelectedApprovedFieldAndKeepsScreenAndValuesLocal()
    {
        using var endpoint = DecisionEndpoint.Start(
            """{"answers":{"q0":{"choice":"c1","confidence":0.99}}}""",
            """{"answers":{"q0":{"choice":"c2","confidence":0.99}}}""");
        using var environment = new DecisionEnvironment(endpoint.Address);
        var (service, manager, provider) = Create();
        using (manager)
        {
            var session = provider.Sessions["A"];
            ArrangeSignOnScreen(session);
            var result = await service.HostRunStepsAsync("A", "Fill the identifier", allowed: """
                [
                  {"label":"Read the heading","action":"read_field","args":{"fieldIndex":0}},
                  {"label":"Fill identifier","action":"write_field","args":{"fieldIndex":1,"text":"LOCAL123"}}
                ]
                """);

            Assert.Equal("completed", result.Outcome);
            Assert.Equal("write_field", Assert.Single(result.Steps).Action);
            Assert.Equal("LOCAL123", (await session.GetScreenAsync()).Fields[1].TrimmedText);
            Assert.All(endpoint.RequestBodies, body =>
            {
                Assert.DoesNotContain("LOCAL123", body, StringComparison.Ordinal);
                Assert.DoesNotContain("fieldIndex", body, StringComparison.Ordinal);
                Assert.DoesNotContain("PASSWORD:", body, StringComparison.Ordinal);
            });
        }
    }

    [Theory]
    [InlineData("""[{"label":"Read hidden","action":"read_field","args":{"fieldIndex":3}}]""")]
    [InlineData("""[{"label":"Go","action":"send_keys","args":{"keys":"[enter]"}}]""")]
    [InlineData("""[{"label":"Write","action":"write_field","args":{"fieldIndex":1,"text":"Too long for the field"}}]""")]
    public async Task HostRunSteps_BoundedModeRejectsInvalidOrMixedRequestsBeforeInference(string allowed)
    {
        using var endpoint = DecisionEndpoint.Start("""{"answers":{}}""");
        using var environment = new DecisionEnvironment(endpoint.Address);
        var (service, manager, provider) = Create();
        using (manager)
        {
            ArrangeSignOnScreen(provider.Sessions["A"]);
            await Assert.ThrowsAsync<ArgumentException>(() => service.HostRunStepsAsync("A", "Check", allowed: allowed));
            await Assert.ThrowsAsync<ArgumentException>(() => service.HostRunStepsAsync("A", "Check", "[]", allowed: allowed));
            Assert.Equal(0, endpoint.RequestCount);
        }
    }

    [Fact]
    public async Task HostRunSteps_DoesNotWriteToAReplacementScreenWithTheSameFieldIndex()
    {
        using var endpoint = DecisionEndpoint.Start("""{"answers":{"q0":{"choice":"c0","confidence":0.99}}}""");
        using var environment = new DecisionEnvironment(endpoint.Address);
        var (service, manager, provider) = Create();
        using (manager)
        {
            var session = provider.Sessions["A"];
            ArrangeSignOnScreen(session);
            endpoint.BeforeReply = () => session.Poke(1, 1, "OTHER");
            var result = await service.HostRunStepsAsync("A", "Fill identifier", allowed: """
                [{"label":"Fill","action":"write_field","args":{"fieldIndex":1,"text":"LOCAL123"}}]
                """);
            Assert.Equal("stale", result.Outcome);
            Assert.Equal(0, result.CompletedSteps);
            Assert.Empty((await session.GetScreenAsync()).Fields[1].TrimmedText);
        }
    }

    [Fact]
    public async Task HostRunSteps_DecidesEachStepOnTheCurrentScreenAndKeepsArgsLocal()
    {
        const string WriteSecondTarget = """
            {"answers":{"q0":{"choice":"c1","confidence":0.99},"q1":{"choice":"c0","confidence":0.99}}}
            """;
        const string PressKeysOnTheKeyboard = """
            {"answers":{"q0":{"choice":"c3","confidence":0.99},"q1":{"choice":"c3","confidence":0.99}}}
            """;
        using var endpoint = DecisionEndpoint.Start(WriteSecondTarget, PressKeysOnTheKeyboard, WriteSecondTarget);
        using var environment = new DecisionEnvironment(endpoint.Address);
        var (service, manager, provider) = Create();
        using (manager)
        {
            var session = provider.Sessions["A"];
            ArrangeSignOnScreen(session);
            session.EnqueueHostResponse(s =>
            {
                s.Clear();
                s.Poke(1, 1, "MAIN MENU");
                s.AddField(2, 1, 7, FieldAttributes.Protected, "OPTION:");
                s.AddField(2, 9, 2);
            });

            var result = await service.HostRunStepsAsync(
                "A",
                "Sign on and open option 11",
                """
                    [
                      {"text":"user id field","args":{"text":"RUN_SECRET"}},
                      {"text":"press enter to sign on","args":{"keys":"[enter]"}},
                      {"text":"menu option field","args":{"text":"11"}}
                    ]
                    """);

            Assert.Equal("completed", result.Outcome);
            Assert.Equal(3, result.CompletedSteps);
            Assert.Equal(["1", "keyboard", "1"], result.Steps.Select(step => step.Target));
            Assert.Equal(["write_field", "send_keys", "write_field"], result.Steps.Select(step => step.Action));
            Assert.Equal(["observe", "decide", "act", "total"], result.TimingsMs.Keys);
            var finalScreen = await session.GetScreenAsync();
            Assert.StartsWith("MAIN MENU", finalScreen.Buffer, StringComparison.Ordinal);
            Assert.Equal("11", finalScreen.Fields[1].TrimmedText);
            Assert.Equal(3, endpoint.RequestCount);
            Assert.All(endpoint.RequestBodies, body =>
            {
                Assert.DoesNotContain("RUN_SECRET", body, StringComparison.Ordinal);
                Assert.DoesNotContain("RUN_SECR", body, StringComparison.Ordinal);
            });
            Assert.Contains("press enter to sign on", endpoint.RequestBodies[2], StringComparison.Ordinal);

            var json = await ToolInvoker.InvokeAsync("host_run_steps", () => Task.FromResult<object>(result));
            Assert.DoesNotContain("RUN_SECRET", json, StringComparison.Ordinal);
            using var serialized = JsonDocument.Parse(json);
            Assert.Equal(1, serialized.RootElement.GetProperty("steps")[0].GetProperty("result").GetProperty("field_index").GetInt32());
        }
    }

    [Fact]
    public async Task HostRunSteps_ReportsFailedAndAbstainedSteps()
    {
        using var endpoint = DecisionEndpoint.Start(
            """{"answers":{"q0":{"choice":"c1","confidence":0.99},"q1":{"choice":"c0","confidence":0.99}}}""",
            """{"answers":{}}""");
        using var environment = new DecisionEnvironment(endpoint.Address);
        var (service, manager, provider) = Create();
        using (manager)
        {
            ArrangeSignOnScreen(provider.Sessions["A"]);

            var failed = await service.HostRunStepsAsync("A", "Fill the user id", """["user id field"]""");
            var abstained = await service.HostRunStepsAsync("A", "Fill the user id", """["user id field"]""");

            Assert.Equal("failed", failed.Outcome);
            Assert.Contains("args.text", Assert.Single(failed.Steps).Error, StringComparison.Ordinal);
            Assert.Equal("abstained", abstained.Outcome);
            Assert.Equal(0, abstained.CompletedSteps);
            Assert.Equal(string.Empty, (await provider.Sessions["A"].GetScreenAsync()).Fields[1].TrimmedText);
        }
    }

    [Theory]
    [InlineData("""[{"text":"user id","args":{"value":"x"}}]""")]
    [InlineData("""[{"text":"user id","args":{"text":5}}]""")]
    [InlineData("""[{"text":"user id","value":"x"}]""")]
    [InlineData("""[{"args":{"text":"x"}}]""")]
    [InlineData("""[]""")]
    [InlineData("""{"text":"user id"}""")]
    public async Task HostRunSteps_RejectsInvalidStepsBeforeSendingRequest(string steps)
    {
        using var endpoint = DecisionEndpoint.Start("""{"answers":{}}""");
        using var environment = new DecisionEnvironment(endpoint.Address);
        var (service, manager, _) = Create();
        using (manager)
        {
            await Assert.ThrowsAsync<ArgumentException>(() => service.HostRunStepsAsync("A", "Fill fields", steps));

            Assert.Equal(0, endpoint.RequestCount);
        }
    }

    [Fact]
    public void ParseRunStepInputs_AcceptsStringsAndObjectsAndHidesInvalidKeys()
    {
        var steps = HostTerminalService.ParseRunStepInputs(
            """["user id field", {"Text":"submit","Args":{"Keys":"[enter]"}}]""");

        Assert.Equal(["user id field", "submit"], steps.Select(step => step.Text));
        Assert.Null(steps[0].Args);
        Assert.Equal("[enter]", steps[1].Args!.Value.GetProperty("Keys").GetString());

        var error = Assert.Throws<ArgumentException>(() => HostTerminalService.ParseRunStepInputs(
            """[{"text":"submit","args":{"keys":"KEY_SECRET[nope]"}}]"""));
        Assert.DoesNotContain("KEY_SECRET", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task HostVerify_SendsAMaskedScreenSummaryAndClassifiesTheProbability()
    {
        using var endpoint = DecisionEndpoint.Start("""
            {"answers":{"verified":{"probability":0.95}},"usage":{"input_tokens":9,"output_tokens":1}}
            """);
        using var environment = new DecisionEnvironment(endpoint.Address);
        var (service, manager, provider) = Create();
        using (manager)
        {
            var session = provider.Sessions["A"];
            session.Poke(1, 1, "SIGN ON");
            session.AddField(3, 1, 9, FieldAttributes.Protected, "PASSWORD:");
            session.AddField(3, 11, 8, FieldAttributes.Hidden, "HUNTER22");

            var result = await service.HostVerifyAsync("A", "the sign-on screen is shown");

            Assert.Equal("verified", result.Outcome);
            Assert.Equal(0.95, result.Probability);
            Assert.Equal(9, result.InputTokens);
            Assert.Equal(["collect", "decide", "total"], result.TimingsMs.Keys.Order());
            var body = endpoint.LastRequestBody!;
            Assert.Contains("SIGN ON", body, StringComparison.Ordinal);
            Assert.Contains("PASSWORD:", body, StringComparison.Ordinal);
            Assert.DoesNotContain("HUNTER22", body, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void CreateVerifyState_StaysWithinEightKilobytes()
    {
        const int Rows = 62;
        const int Columns = 160;
        var fields = Enumerable.Range(0, 60)
            .Select(index => new ScreenField(index, index + 1, 1, 10, FieldAttributes.None, new string(' ', 10)))
            .ToList();
        var screen = new ScreenModel(
            Rows,
            Columns,
            new string('X', Rows * Columns),
            new CursorPosition(1, 1),
            fields,
            OiaStatus.Ready);

        var state = HostTerminalService.CreateVerifyState(screen);

        Assert.True(Encoding.UTF8.GetByteCount(state) <= 8 * 1024);
        using var json = JsonDocument.Parse(state);
        Assert.True(json.RootElement.GetProperty("truncated").GetBoolean());
        Assert.InRange(json.RootElement.GetProperty("fields").GetArrayLength(), 1, 50);
        Assert.StartsWith("XXXX", json.RootElement.GetProperty("text").GetString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task WriteField_PadsAndTruncatesToTheFieldLength()
    {
        var (service, manager, provider) = Create();
        using (manager)
        {
            ArrangeSignOnScreen(provider.Sessions["A"]);

            var result = await service.WriteFieldAsync("A", "USER01", fieldIndex: 1);

            Assert.True(result.Success);
            Assert.Equal("USER01", result.Field!.Text);

            var truncated = await service.WriteFieldAsync("A", "VERYLONGUSERNAME", fieldIndex: 1);
            Assert.Equal("VERYLONG", truncated.Field!.Text);
        }
    }

    [Fact]
    public async Task WriteField_RejectsProtectedFields()
    {
        var (service, manager, provider) = Create();
        using (manager)
        {
            ArrangeSignOnScreen(provider.Sessions["A"]);

            var ex = await Assert.ThrowsAsync<TerminalException>(
                () => service.WriteFieldAsync("A", "X", fieldIndex: 0));

            Assert.Contains("protected", ex.Message, StringComparison.OrdinalIgnoreCase);
        }
    }

    [Fact]
    public async Task GetTextAndSetText_UseOneBasedCoordinates()
    {
        var (service, manager, provider) = Create();
        using (manager)
        {
            provider.Sessions["A"].AddField(5, 10, 5);

            await service.SetTextAsync("A", 5, 10, "ABCDE");
            var text = await service.GetTextAsync("A", 5, 10, 5);

            Assert.Equal("ABCDE", text.Text);
            Assert.Equal(5, text.Row);
            Assert.Equal(10, text.Column);
        }
    }

    [Fact]
    public async Task SendKeys_WaitsForTheHostAndReturnsTheNewScreen()
    {
        var (service, manager, provider) = Create();
        using (manager)
        {
            var session = provider.Sessions["A"];
            ArrangeSignOnScreen(session);
            session.InhibitPollsPerAid = 2;
            session.EnqueueHostResponse(s =>
            {
                s.Clear();
                s.Poke(1, 1, "WELCOME TO THE HOST");
            });

            var screen = await service.SendKeysAsync("A", "[tab]USER01[enter]");

            Assert.True(screen.Success);
            Assert.Contains("WELCOME TO THE HOST", screen.Text, StringComparison.Ordinal);
            Assert.False(screen.Oia.InputInhibited);
            Assert.Equal("[tab]USER01[enter]", session.SentKeys[^1]);
        }
    }

    [Fact]
    public async Task SendKeys_RejectsUnknownMnemonics()
    {
        var (service, manager, _) = Create();
        using (manager)
        {
            await Assert.ThrowsAsync<FormatException>(() => service.SendKeysAsync("A", "[nope]"));
        }
    }

    [Fact]
    public async Task WaitForReady_ReportsElapsedTime()
    {
        var (service, manager, _) = Create();
        using (manager)
        {
            var result = await service.WaitForReadyAsync("A");

            Assert.True(result.Success);
            Assert.NotNull(result.Oia);
            Assert.False(result.Oia!.InputInhibited);
        }
    }

    [Fact]
    public async Task WaitForText_MatchesAnywhereAndAtAnExactPosition()
    {
        var (service, manager, provider) = Create();
        using (manager)
        {
            provider.Sessions["A"].Poke(4, 6, "READY");

            var anywhere = await service.WaitForTextAsync("A", "READY");
            var exact = await service.WaitForTextAsync("A", "READY", row: 4, column: 6);

            Assert.True(anywhere.Success);
            Assert.True(exact.Success);
        }
    }

    [Fact]
    public async Task WaitForText_TimesOut_WhenTheTextNeverAppears()
    {
        var (service, manager, _) = Create();
        using (manager)
        {
            await Assert.ThrowsAsync<TerminalTimeoutException>(
                () => service.WaitForTextAsync("A", "NEVER", timeoutSeconds: 0));
        }
    }

    [Fact]
    public async Task SearchText_ReturnsTheOneBasedPosition()
    {
        var (service, manager, provider) = Create();
        using (manager)
        {
            provider.Sessions["A"].Poke(2, 3, "TARGET");

            var found = await service.SearchTextAsync("A", "TARGET");
            var missing = await service.SearchTextAsync("A", "ABSENT");

            Assert.True(found.Found);
            Assert.Equal(2, found.Row);
            Assert.Equal(3, found.Column);
            Assert.False(missing.Found);
        }
    }

    [Fact]
    public async Task GetCursorAndSetCursor_RoundTrip()
    {
        var (service, manager, _) = Create();
        using (manager)
        {
            await service.SetCursorAsync("A", 7, 12);
            var cursor = await service.GetCursorAsync("A");

            Assert.Equal(7, cursor.Row);
            Assert.Equal(12, cursor.Column);
        }
    }

    [Fact]
    public async Task SetCursor_RejectsOutOfRangeCoordinates()
    {
        var (service, manager, _) = Create();
        using (manager)
        {
            await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => service.SetCursorAsync("A", 99, 1));
        }
    }

    [Fact]
    public async Task TransferFile_IsNotImplementedButValidatesItsArguments()
    {
        var (service, manager, _) = Create();
        using (manager)
        {
            await Assert.ThrowsAsync<ArgumentException>(
                () => service.TransferFileAsync("A", "sideways", "C:\\tmp\\a.txt", "USER.DATA"));

            var result = await service.TransferFileAsync("A", "send", "C:\\tmp\\nonexistent-hostmcp-test-file.txt", "USER.DATA");

            Assert.False(result.Success);
            Assert.Contains("not found", result.ErrorMessage ?? result.Message ?? string.Empty, StringComparison.OrdinalIgnoreCase);
        }
    }

    [Fact]
    public async Task Batch_ExecutesStepsInOrder()
    {
        var (service, manager, provider) = Create();
        using (manager)
        {
            var session = provider.Sessions["A"];
            ArrangeSignOnScreen(session);
            session.EnqueueHostResponse(s =>
            {
                s.Clear();
                s.Poke(1, 1, "MAIN MENU");
            });

            const string Steps = """
                [
                  {"tool":"write_field","session":"A","field_index":1,"text":"USER01"},
                  {"tool":"send_keys","session":"A","keys":"[enter]"},
                  {"tool":"wait_for_text","session":"A","text":"MAIN MENU"},
                  {"tool":"get_cursor","session":"A"}
                ]
                """;

            var result = await service.BatchAsync(Steps);

            Assert.True(result.Success);
            Assert.Equal(4, result.StepsExecuted);
            Assert.All(result.Steps, step => Assert.True(step.Success));
            Assert.Equal(["write_field", "send_keys", "wait_for_text", "get_cursor"], result.Steps.Select(s => s.Tool));
        }
    }

    [Fact]
    public async Task Batch_StopsAtTheFirstFailure_ByDefault()
    {
        var (service, manager, _) = Create();
        using (manager)
        {
            const string Steps = """
                [
                  {"tool":"get_cursor","session":"A"},
                  {"tool":"send_keys","session":"A","keys":"[nope]"},
                  {"tool":"get_cursor","session":"A"}
                ]
                """;

            var result = await service.BatchAsync(Steps);

            Assert.False(result.Success);
            Assert.Equal(2, result.StepsExecuted);
            Assert.False(result.Steps[1].Success);
        }
    }

    [Fact]
    public async Task Batch_ContinuesPastFailures_WhenStopOnErrorIsFalse()
    {
        var (service, manager, _) = Create();
        using (manager)
        {
            const string Steps = """
                [
                  {"tool":"send_keys","session":"A","keys":"[nope]"},
                  {"tool":"get_cursor","session":"A"}
                ]
                """;

            var result = await service.BatchAsync(Steps, stopOnError: false);

            Assert.False(result.Success);
            Assert.Equal(2, result.StepsExecuted);
            Assert.True(result.Steps[1].Success);
        }
    }

    [Fact]
    public async Task Batch_RejectsMalformedInput()
    {
        var (service, manager, _) = Create();
        using (manager)
        {
            await Assert.ThrowsAsync<ArgumentException>(() => service.BatchAsync("not json"));
            await Assert.ThrowsAsync<ArgumentException>(() => service.BatchAsync("[]"));

            // A step object without a 'tool' property is reported as a failing step rather than
            // aborting the whole batch, so the caller sees which step was malformed.
            var result = await service.BatchAsync("""[{"session":"A"}]""");
            Assert.False(result.Success);
            Assert.False(result.Steps[0].Success);
        }
    }

    [Fact]
    public async Task Batch_RejectsUnknownTools()
    {
        var (service, manager, _) = Create();
        using (manager)
        {
            var result = await service.BatchAsync("""[{"tool":"launch_missiles","session":"A"}]""");

            Assert.False(result.Success);
            Assert.Contains("launch_missiles", result.Steps[0].ErrorMessage ?? string.Empty, StringComparison.Ordinal);
        }
    }

    private sealed class DecisionEnvironment : IDisposable
    {
        private readonly Dictionary<string, string?> _previous = new(StringComparer.Ordinal);

        public DecisionEnvironment(Uri endpoint, string escalation = "none")
        {
            Set("HOSTMCP_DECISIONS", "on");
            Set("HOSTMCP_DECISION_ENDPOINT", endpoint.ToString());
            Set("HOSTMCP_DECISION_FORMAT", "decisions");
            Set("HOSTMCP_DECISION_AUTH", "none");
            Set("HOSTMCP_DECISION_MODEL", "test-model");
            Set("HOSTMCP_DECISION_ESCALATE", escalation);
        }

        public void Dispose()
        {
            foreach (var (name, value) in _previous)
            {
                Environment.SetEnvironmentVariable(name, value);
            }
        }

        private void Set(string name, string value)
        {
            _previous.TryAdd(name, Environment.GetEnvironmentVariable(name));
            Environment.SetEnvironmentVariable(name, value);
        }
    }

    private sealed class DecisionEndpoint : IDisposable
    {
        private readonly HttpListener _listener;
        private readonly string[] _responseBodies;
        private readonly Task _serveTask;
        private readonly List<string> _requestBodies = [];
        private int _requestCount;

        private DecisionEndpoint(HttpListener listener, Uri address, string[] responseBodies)
        {
            _listener = listener;
            Address = address;
            _responseBodies = responseBodies;
            _serveTask = Task.Run(ServeAsync);
        }

        public Uri Address { get; }

        public int RequestCount => Volatile.Read(ref _requestCount);

        public string? LastRequestBody { get; private set; }

        public string[] RequestBodies => [.. _requestBodies];

        public Action? BeforeReply { get; set; }

        public static DecisionEndpoint Start(params string[] responseBodies)
        {
            using var reservation = new TcpListener(IPAddress.Loopback, 0);
            reservation.Start();
            var port = ((IPEndPoint)reservation.LocalEndpoint).Port;
            reservation.Stop();

            var address = new Uri($"http://127.0.0.1:{port}/");
            var listener = new HttpListener();
            listener.Prefixes.Add(address.ToString());
            listener.Start();
            return new DecisionEndpoint(listener, address, responseBodies);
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

                var requestNumber = Interlocked.Increment(ref _requestCount);
                using (var reader = new StreamReader(context.Request.InputStream, context.Request.ContentEncoding))
                {
                    LastRequestBody = await reader.ReadToEndAsync();
                    _requestBodies.Add(LastRequestBody);
                }

                BeforeReply?.Invoke();
                var responseBody = _responseBodies[Math.Min(requestNumber - 1, _responseBodies.Length - 1)];
                var response = Encoding.UTF8.GetBytes(responseBody);
                context.Response.ContentType = "application/json";
                context.Response.ContentLength64 = response.Length;
                await context.Response.OutputStream.WriteAsync(response);
                context.Response.Close();
            }
        }
    }
}
