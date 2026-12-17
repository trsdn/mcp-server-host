# Development

## Prerequisites

- Windows (the providers automate a local emulator; there is no cross-platform path)
- .NET SDK 9.0.x — the version is pinned in `global.json` with `rollForward: latestFeature`
- No emulator needed to build, test or develop

```powershell
dotnet build HostMcp.sln
dotnet test HostMcp.sln
```

Both are green on a machine with no emulator installed. That is a hard requirement, not a
coincidence — see [Testing](#testing).

## Layout

```
HostMcp.sln
Directory.Build.props        # shared compiler + analyzer settings, HostMcpPlatform switch
Directory.Packages.props     # central package version management
global.json                  # pinned SDK
src/
  HostMcp.Core/              # net9.0        abstraction, model, services  (no COM, no P/Invoke)
  HostMcp.ComInterop/        # net9.0-windows PCOMM + EHLLAPI providers
  HostMcp.Generators.Mcp/    # netstandard2.0 Roslyn source generator
  HostMcp.McpServer/         # net9.0-windows stdio MCP server
  HostMcp.CLI/               # net9.0-windows hostmcp CLI
tests/
  HostMcp.Core.Tests/
  HostMcp.ComInterop.Tests/
  HostMcp.McpServer.Tests/
docs/
```

`HostMcp.Core` deliberately has **no dependency on COM or Win32**. Everything that touches an
emulator lives behind `ITerminalProvider` / `ITerminalSession` in `HostMcp.ComInterop`. That split
is what makes the core testable on any runner.

## Adding a tool

The tool surface is generated. Do **not** hand-write MCP tool classes.

1. Add a method to `IHostTerminalService` with a `[Description]` on the method and on every
   parameter. The descriptions are the schema the model sees, so write them for a reader who has
   never seen a 3270 screen.
2. Implement it in `HostTerminalService`. Route anything that changes host state through
   `ReadySynchronizer` — never poll the OIA in a tool.
3. Add a result record to `ToolResults.cs` if the shape is new.
4. Build. The generator emits the `[McpServerTool]` wrapper with a `snake_case` name derived from
   the method name.
5. Document it in `docs/TOOLS.md`.

`HostMcp.McpServer.Tests` asserts that the generated tool count matches the interface and that every
tool and parameter carries a description, so a missing `[Description]` fails the build's test step
rather than shipping a blank schema.

### How the generator works

`src/HostMcp.Generators.Mcp/McpToolGenerator.cs` looks for an interface annotated with
`[McpTool(className, accessorExpression)]`, then emits one static method per interface method that:

- converts the method name to `snake_case`
- copies `[Description]` attributes onto the generated method and parameters
- calls `ToolInvoker.InvokeAsync(name, () => accessor.Method(...))`, which serializes the result or
  renders a structured error

The generated source is not written to disk by default. To inspect it:

```xml
<EmitCompilerGeneratedFiles>true</EmitCompilerGeneratedFiles>
<CompilerGeneratedFilesOutputPath>generated</CompilerGeneratedFilesOutputPath>
```

The generator project must stay `netstandard2.0` and must **not** get a `PlatformTarget` — see
`Directory.Build.props`.

## Testing

Three rules:

1. **No test may require an installed emulator.** CI runs on a bare `windows-latest` runner.
2. Terminal behaviour is tested against `FakeTerminalProvider`, an in-memory presentation space
   that lives in `HostMcp.Core` (not in the test project) so the CLI and demos can use it too.
3. Provider tests assert the *unavailable* path: probing must return a clear reason instead of
   throwing.

Coverage today:

| Area | Where |
| --- | --- |
| Mnemonic parsing, AID detection, round-tripping | `MnemonicParserTests` |
| 1-based ↔ linear offset mapping, bounds | `CoordinateMapperTests` |
| Screen model, field extraction, hidden-field masking | `ScreenModelTests` |
| Central OIA polling, timeout, interval | `ReadySynchronizerTests` |
| In-memory provider semantics | `FakeTerminalProviderTests` |
| Every tool including `batch` | `HostTerminalServiceTests` |
| Decision target privacy, auto-label derivation, slot privacy and run orchestration | `HostTerminalServiceTests` |
| Step-wise `run-steps` wiring, `verify` screen summary and per-call model overrides | `HostTerminalServiceTests` |
| EHLLAPI escape table, provider probing, ProgIDs, function numbers | `ProviderTests`, `EhllapiMnemonicsTests` |
| Generated tool surface, including `host_choose`, `host_run`, `host_run_steps` and `host_verify` | `GeneratedToolTests` |
| CLI `run`/`run-steps` privacy through a loopback decision endpoint, `decision set` without options | `ProcessBoundaryTests` |
| Native fast-client argument routing and decision output parity | `GeneratedToolTests` |

```powershell
dotnet test HostMcp.sln
dotnet test tests/HostMcp.Core.Tests --filter FullyQualifiedName~MnemonicParser
```

Publish the optional NativeAOT CLI client on Windows with:

```powershell
dotnet publish src/HostMcp.CLI.Native/HostMcp.CLI.Native.csproj -c Release -r win-x64 -nr:false -p:NuGetAudit=false
```

The decision path can be exercised without an emulator using the fake provider and a compatible
loopback endpoint. The built-in endpoint is cloud-hosted; add `--allow-cloud` only when explicitly
consenting to send the goal, step descriptions, action names and labels there. Actual `run`
value-slot contents are applied locally and are excluded from decision requests.

```powershell
$env:HOSTMCP_PROVIDER = "fake"
$env:HOSTMCP_DECISIONS = "on"
dotnet run --project src/HostMcp.CLI -- choose A --goal "find the account field" --provider fake --json
```

Use `hostmcp decision status|enable|disable|reset|set` to inspect or manage the persisted
`%APPDATA%\hostmcp\decision.json` configuration (`set --preset ms11|luna --account <gh login>` is
the shortest setup). Environment variables still override its values. Tests point
`HOSTMCP_DECISION_CONFIG` at a file in the test output directory instead.

Automatic labels are opt-in (`choose --auto-labels` / MCP `autoLabels: true`): they are derived
locally from static/protected screen text next to an unprotected field, then sent as prompt labels.
Explicit field labels win. Keep this option disabled unless the derived text is safe to send.

`choose` and MCP `host_choose` only return proposals; they do not execute the selected command.
For several fields, pass all steps to choose once, then run one batch; execute only steps with
outcome `selected` and never guess abstained ones. Steps describe fields, never values the agent
intends to type. Plans use the screen snapshot from before the plan runs; after an Enter/AID key
changes the screen, read it and call choose again. Keep goals and optional field labels free of
credentials and sensitive values.

`hostmcp run` / MCP `host_run` accepts a JSON array of field-description/value-slot steps and
single-mnemonic key steps, plus a JSON object of actual values. It executes explicit steps locally,
resolves all field steps on a screen in one model call, and resolves remaining steps against a new
screen after an AID key. It stops on the first abstention or failure. Its final summary contains no
screen text or field values.

`hostmcp run-steps` / MCP `host_run_steps` re-reads the screen before every step and decides one
step at a time through `LocalDecision.RunAsync`; step `args` stay local. `hostmcp verify` / MCP
`host_verify` sends a capped (8 KB) screen summary with visible text to the model. Both, and
`choose`, accept per-call `--model`, `--account` and `--escalate` overrides and report `timings_ms`.

## Manual verification against a real emulator

The providers are written against the documented PCOMM and EHLLAPI APIs but have not been run
against a live host. When you first try them:

```powershell
dotnet publish src/HostMcp.CLI -c Release -p:HostMcpPlatform=x86 -o out/cli
out/cli/hostmcp.exe providers      # which provider is detected, and why not the others
out/cli/hostmcp.exe sessions
out/cli/hostmcp.exe screen A
out/cli/hostmcp.exe send A "[pf3]"
```

`providers` is the diagnostic to run first: it prints each provider's availability and the exact
reason a probe failed, which is almost always a bitness problem
([docs/PLATFORM.md](PLATFORM.md)).

Because everything is late-bound, mistakes in COM member names surface only here, at runtime. Fix
them in `PcommTerminalSession` / `EhllapiTerminalSession`; nothing else needs to change.

## Code style

`.editorconfig` is authoritative and enforced at build time: `TreatWarningsAsErrors`,
`EnforceCodeStyleInBuild`, `CodeAnalysisTreatWarningsAsErrors`, and the CodeQuality, Performance,
Globalization and Security analyzer categories escalated to error. In practice:

- `StringComparison` and `CultureInfo` must be explicit — use
  `string.Create(CultureInfo.InvariantCulture, $"...")` instead of plain interpolation in messages
- every public member needs an XML doc comment (`GenerateDocumentationFile` is on everywhere)
- unused usings are errors (IDE0005)

Globally suppressed warnings and the reason for each are listed in `Directory.Build.props`.

Comment sparingly, and only to explain *why*. The domain has enough genuinely surprising behaviour
(OIA timing, EHLLAPI's process-global presentation space, PCOMM's bitness) that those comments earn
their place; restating what the code does does not.

## CI

`.github/workflows/ci.yml` on `windows-latest`:

1. restore, build `Release`, `dotnet test` the whole solution
2. publish the MCP server and the CLI for **both** `x86` and `x64` and upload them as artifacts

The publish matrix is not decoration: the x86 path is the one most users need, and it is easy to
break with a stray `PlatformTarget`.

## Security

This repository is public and must never contain host names, LU names, session profiles (`.ws`),
user IDs, or credentials — not in code, not in tests, not in fixtures, not in documentation
examples. Use placeholders such as `USER01` and `USER.DATA(MEMBER)`.
