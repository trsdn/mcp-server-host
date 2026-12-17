# mcp-server-host

An [MCP](https://modelcontextprotocol.io) server that drives **IBM 3270 and 5250 host terminal
emulators** from an AI agent — through the emulator's own COM/OLE automation interface (IBM
Personal Communications) or through the vendor-neutral **EHLLAPI** entry point.

The server does not talk TN3270/TN5250 itself. It attaches to the emulator you already have
installed and already use, so your existing SSL configuration, certificates, single sign-on and
session definitions keep working unchanged.

> **Status:** early scaffold. The abstraction, tool surface, synchronization and tests are
> complete and green; the PCOMM and EHLLAPI providers are written against the documented APIs but
> have not yet been verified against a live emulator. `transfer_file` is intentionally not
> implemented (see [docs/TOOLS.md](docs/TOOLS.md)).

---

## Why this is not just "send keys"

Automating a green screen is easy to get wrong in exactly one way: **timing**. After you press
Enter, the host takes an unknown amount of time to answer. The emulator signals this by inhibiting
the keyboard and setting the *X SYSTEM* / *X CLOCK* indicator in the Operator Information Area
(OIA). Reading the screen before that indicator clears gives you the *previous* screen.

This server solves that once, centrally, in `ReadySynchronizer`: every mutating operation polls the
OIA at a configurable interval until the keyboard lock clears or a timeout expires. Individual
tools never implement their own waiting, and `send_keys` returns the screen *after* the host
responded.

---

## Architecture

```mermaid
flowchart TB
    subgraph client [MCP client]
        agent[AI agent]
    end

    subgraph server [HostMcp.McpServer]
        tools[Generated tool classes<br/>18 MCP tools]
    end

    subgraph core [HostMcp.Core]
        service[HostTerminalService]
        sync[ReadySynchronizer<br/>central OIA polling]
        manager[TerminalSessionManager<br/>provider auto-detect + session cache]
        model[ScreenModel, MnemonicParser,<br/>CoordinateMapper]
        fake[FakeTerminalProvider<br/>in-memory, used by tests and CI]
    end

    subgraph interop [HostMcp.ComInterop]
        pcomm[PcommTerminalSession<br/>late-bound COM/OLE]
        ehllapi[EhllapiTerminalSession<br/>P/Invoke pcshll32.dll]
    end

    emu[IBM Personal Communications<br/>or any EHLLAPI emulator]

    agent -- stdio / JSON-RPC --> tools
    tools --> service
    service --> sync
    service --> manager
    service --> model
    manager --> pcomm
    manager --> ehllapi
    manager -.opt-in.-> fake
    pcomm --> emu
    ehllapi --> emu
```

| Project | Target | Purpose |
| --- | --- | --- |
| `src/HostMcp.Core` | `net9.0` | `ITerminalSession` / `ITerminalProvider` abstraction, screen model, mnemonic parser, coordinate mapping, readiness synchronization, the tool service, and the in-memory fake provider. No COM, no P/Invoke. |
| `src/HostMcp.ComInterop` | `net9.0-windows` | The two real providers: PCOMM via late-bound COM, and generic EHLLAPI via `pcshll32.dll`. Plus the composition root. |
| `src/HostMcp.Generators.Mcp` | `netstandard2.0` | Roslyn source generator that turns `IHostTerminalService` into MCP tool classes, so the tool surface can never drift from the interface. |
| `src/HostMcp.McpServer` | `net9.0-windows` | The stdio MCP server executable. |
| `src/HostMcp.CLI` | `net9.0-windows` | `hostmcp` — a small CLI for probing providers and screens without an MCP client. |
| `src/HostMcp.CLI.Native` | `net9.0-windows`, NativeAOT | `hostmcp-fast` — fast pipe client for common CLI commands, with managed `hostmcp` fallback. |

The **single source of truth for the tool surface is `IHostTerminalService`**. Every method
becomes an MCP tool; `[Description]` attributes on methods and parameters become the schema the
model sees. A test asserts that the generated tool list matches the interface exactly.

---

## Supported emulators

| Emulator | Provider | Notes |
| --- | --- | --- |
| **IBM Personal Communications (PCOMM)** | `pcomm` (primary) | Full support via the `autECL*` COM automation objects. Richest surface: real field lists, OIA detail, session enumeration. |
| **IBM Personal Communications** | `ehllapi` (fallback) | Uses `pcshll32.dll`. Chosen automatically when the COM objects are not registered. |
| **Rocket (formerly Attachmate/Micro Focus) Reflection** | `ehllapi` | Ships an EHLLAPI-compatible DLL. Point the loader at it (see [docs/PLATFORM.md](docs/PLATFORM.md)). |
| **Rocket EXTRA! X-treme** | `ehllapi` | Same as above. |
| **Rocket BlueZone / BlueZone Web** | `ehllapi` | Desktop BlueZone exposes EHLLAPI; the browser edition does not. |
| **Any EHLLAPI-compliant emulator** | `ehllapi` | The provider only relies on the standard function numbers (Connect PS, Send Key, Copy PS, …). |
| _none installed_ | `fake` | An in-memory 24×80 screen for offline development, demos and the test suite. Opt-in only. |

Provider selection is `auto` by default: providers are probed in priority order (PCOMM, then
EHLLAPI) and the first available one wins. Set `HOSTMCP_PROVIDER` or pass `provider` to a tool to
force one. **If no emulator is installed the server still starts** — every tool then returns a
structured `no_provider` error explaining what is missing, instead of crashing.

---

## Tools

| Tool | What it does |
| --- | --- |
| `list_sessions` | Lists emulator sessions and their short names. Start here. |
| `connect_session` | Attaches to a session and keeps it open. |
| `disconnect_session` | Releases the session (does **not** log off the host). |
| `get_screen` | Full structured screen: dimensions, plain text, field list with position/length/`protected`/`numeric`/`hidden`, cursor, OIA status. |
| `read_field` / `write_field` | Field-addressed access, by field index or by any row/column inside the field. |
| `get_text` / `set_text` | Coordinate-addressed access, 1-based row/column like EHLLAPI. |
| `send_keys` | `USER01[tab]SECRET[enter]` — literal text mixed with mnemonics; waits for host readiness and returns the resulting screen. |
| `wait_for_ready` | Waits until the OIA keyboard lock clears. |
| `wait_for_text` | Waits for a text, anywhere or at an exact position, with timeout. |
| `search_text` | Searches the current screen without waiting. |
| `get_cursor` / `set_cursor` | Cursor position, 1-based. |
| `transfer_file` | IND$FILE send/receive. **Not implemented yet** — validates arguments and returns a structured error. |
| `batch` | Runs several steps in one round trip, with readiness waits between them. |
| `host_choose` | Optional proposal-only field/action selection; never executes the proposal. |
| `host_run` | Executes a caller-authored multi-screen plan, stopping at the first abstained or failed step. |
| `host_run_steps` | Decides and executes steps one at a time against the screen at that moment (destructive). |
| `host_verify` | Asks the decision model whether an expectation holds for the current screen. |

Full parameter reference: [docs/TOOLS.md](docs/TOOLS.md).

### Mnemonics

`[enter]` `[clear]` `[tab]` `[backtab]` `[home]` `[end]` `[delete]` `[backspace]` `[insert]`
`[eraseeof]` `[eraseinput]` `[reset]` `[attn]` `[sysreq]` `[test]` `[left]` `[right]` `[up]`
`[down]` `[pf1]`–`[pf24]` `[pa1]`–`[pa3]`. Write `[[` for a literal `[`.

---

## x86 vs x64 — read this before you file a bug

**PCOMM commonly registers its COM automation objects as 32-bit only, and `pcshll32.dll` is a
32-bit library.** A 64-bit process cannot load either. If auto-detection reports that the ProgID
is not registered or that the DLL cannot be loaded, you almost certainly need the **x86** build:

```powershell
dotnet publish src/HostMcp.McpServer -c Release -p:HostMcpPlatform=x86 -o out/x86
```

Use `-p:HostMcpPlatform=x64` for 64-bit installations. Both bitnesses are built in CI. The full
decision table is in [docs/PLATFORM.md](docs/PLATFORM.md).

---

## Getting started

### Install from NuGet

Both entry points ship as .NET tools (Windows, .NET 9 runtime required):

```powershell
# MCP server
dotnet tool install --global HostMcp.McpServer

# CLI
dotnet tool install --global HostMcp.CLI
```

`HostMcp.Core` and `HostMcp.ComInterop` are not published separately — both tool packages are
self-contained and already bundle them.

> Releases are cut from [`.github/workflows/release.yml`](.github/workflows/release.yml) and
> pushed to nuget.org through Trusted Publishing (OIDC), not a stored API key.

### Build from source

```powershell
git clone https://github.com/trsdn/mcp-server-host
cd mcp-server-host
dotnet build HostMcp.sln
dotnet test HostMcp.sln          # green without any emulator installed
```

Try it without a host, using the in-memory provider:

```powershell
$env:HOSTMCP_PROVIDER = "fake"
dotnet run --project src/HostMcp.CLI -- sessions
dotnet run --project src/HostMcp.CLI -- screen A
```

Register the MCP server with your client (see [.vscode/mcp.json](.vscode/mcp.json) for a working
example):

```json
{
  "servers": {
    "host": {
      "type": "stdio",
      "command": "path\\to\\HostMcp.McpServer.exe"
    }
  }
}
```

### Configuration

| Variable | Default | Meaning |
| --- | --- | --- |
| `HOSTMCP_PROVIDER` | `auto` | `auto`, `pcomm`, `ehllapi` or `fake`. |
| `HOSTMCP_READY_TIMEOUT_SECONDS` | `30` | Timeout for OIA readiness and text waits. |
| `HOSTMCP_POLL_INTERVAL_MS` | `100` | OIA polling interval. |
| `HOSTMCP_ROWS` / `HOSTMCP_COLUMNS` | `24` / `80` | Presentation space size assumed by the EHLLAPI provider (it cannot query it). |
| `HOSTMCP_DECISIONS` | `off` | Set to `on` to enable local decision requests for `choose`, `run`, `run-steps`, `verify` and the matching MCP tools. |
| `HOSTMCP_DECISION_ENDPOINT` | Copilot System One | Override the endpoint; cloud endpoints require explicit consent. |
| `HOSTMCP_DECISION_MODEL` | Format-dependent | Decision model identifier. |
| `HOSTMCP_DECISION_FORMAT` | `systemone` | Response format: `systemone` or `decisions`. |
| `HOSTMCP_DECISION_AUTH` | Endpoint-dependent | `gh`, `none`, or `env:VAR`. |
| `HOSTMCP_DECISION_ESCALATE` | `auto` | Escalation model, `none`, or a model ID. |
| `HOSTMCP_DECISION_CONFIG` | `%APPDATA%\hostmcp\decision.json` | Override the persisted decision settings file path. |

The CLI can optionally keep its provider and terminal sessions alive between commands with
`--persistent` or `HOSTMCP_PERSISTENT_CLI=1`. See
[docs/PERSISTENT_CLI.md](docs/PERSISTENT_CLI.md) for daemon lifecycle, opt-out and limitations.
The optional `hostmcp-fast` NativeAOT executable forwards eligible calls to that daemon without
starting the managed runtime, including `choose --json`, `run-steps`, `verify` and stdin or file `batch`, and accepts the
same global `-q`/`--quiet` flag as `hostmcp`. It falls back to the configured managed CLI when no daemon responds
or a command needs local CLI behavior. `scripts\install-local.ps1 -Version <version>` installs the
local tools and configures the fallback path; the script is not run automatically.

Use `hostmcp decision status|enable|disable|reset|set [--preset ms11|luna] [--endpoint ...] [--format ...] [--model ...] [--auth ...] [--account <gh login>] [--escalate ...]`
to inspect and manage the local opt-in decision configuration. A preset sets endpoint, format, model
and `gh` auth; explicit options override it. `decision set` without options prints its usage and
changes nothing. The default file is
`%APPDATA%\hostmcp\decision.json`; environment variables override persisted values. `decision status`
also reports `account`, `escalate` and the resolved `escalation` model.

`choose`, `run`, `run-steps` and `verify` (and their MCP tools) accept per-call `--model` (a preset
or model ID), `--account` and `--escalate` overrides that apply to that one request only. The
`choose`, `run-steps` and `verify` JSON results include `timings_ms` in milliseconds (`collect`, `decide`, `total` for `choose`/`verify`;
`observe`, `decide`, `act`, `total` for `run-steps`).

The `hostmcp choose <SESSION> --goal ...` command and MCP `host_choose` tool return a proposal
only; they never execute a host command. For several fields, pass all steps to `choose` once
(`--steps '["user id field","transaction code field"]'` on the CLI), then run one `batch`;
execute only steps with outcome `selected` and never guess abstained ones. Steps describe which
field to use, never values the agent intends to type; keep those values local. The proposal is
resolved against the screen snapshot before the plan runs. After an Enter/AID key changes the
screen, read the new screen and call `choose` again. The decision feature is off by default. Field
content, screen text and hidden fields are not sent to the decision model. Optional
field-index-to-label maps must contain non-sensitive labels only. Cloud endpoints require explicit
`--allow-cloud` / `allowCloud` opt-in.

Automatic labels are also opt-in with `choose --auto-labels` or MCP `autoLabels: true`. They are
derived locally from protected/static text beside each unprotected field, then sent to the decision
model as prompt text; review that text before enabling the option. Explicit labels take precedence.

`hostmcp run <SESSION>` / MCP `host_run` executes the user's explicit plan. Put field descriptions
and slot names in `--steps`, actual values only in `--values`; values are supplied to local
`write_field` calls and never included in decision requests. Key steps use one mnemonic such as
`[enter]`; after an AID key the next field steps are resolved against the new screen. The run stops
at the first abstention or failure and returns a final screen summary with no screen text or field
values. See [docs/TOOLS.md](docs/TOOLS.md) for the JSON shape and examples.

`hostmcp run-steps <SESSION> --goal ... --step "user id field" [--steps-json FILE|-]` / MCP
`host_run_steps` decides each step against the screen as it is at that moment (fields are read
again after every step), then executes it with `write_field`, `read_field`, `set_cursor` or
`send_keys`. Values to type and keys to press go in each step's local `args`
(`{"text":"user id field","args":{"text":"..."}}`, `{"text":"sign on","args":{"keys":"[enter]"}}`)
and are never sent to the model. Outcomes: `completed`, `abstained`, `stuck`, `stale` or `failed`;
the CLI exits non-zero unless the run completed.
Alternatively pass `--allowed` (MCP: `allowed`) instead of steps to let the model order only approved
`read_field`, `write_field` and `set_cursor` operations. Their field indices and values stay local.
See [bounded field runs](docs/TOOLS.md#host_run_steps--decide-each-step-on-the-current-screen).

`hostmcp verify <SESSION> --expect "the main menu is shown"` / MCP `host_verify` returns
`verified`, `not-verified` or `uncertain` (exit code 0 for every outcome). Unlike `choose`, verify
**sends the visible screen text** (hidden fields blanked, at most 8 KB) to the decision model; do
not use it on screens that show data the endpoint must not see.

---

## Security and compliance

Terminal automation reaches into systems of record. Treat it accordingly.

- **Mainframe access is auditable.** Every action this server performs is executed under the
  identity of the already-signed-on emulator session and will appear in RACF/ACF2/Top Secret and
  SMF records as that user. Get sign-off from the platform owner before pointing an agent at a
  production LPAR.
- **This repository is public. It contains no host names, no LU names, no session profiles, no
  user IDs and no credentials, and it must stay that way.** Keep `.ws` profiles, HOD/BlueZone
  configuration and connection details out of commits.
- **Never pass credentials through tool arguments you would not want logged.** MCP clients
  routinely log tool calls and their parameters. Prefer emulator-side single sign-on. Screen fields
  marked hidden are returned with empty text by `get_screen` for the same reason.
- **Prefer read-only exploration first.** `get_screen`, `search_text` and `get_text` do not change
  host state. `send_keys` does — including irreversible transactions. There is no undo on a
  mainframe.
- **Constrain the blast radius.** Run against a test region where possible, use a host user ID with
  the minimum required authority, and never run an agent unattended against production.

---

## Documentation

- [docs/TOOLS.md](docs/TOOLS.md) — every tool, its parameters and its result shape
- [docs/PLATFORM.md](docs/PLATFORM.md) — x86/x64, provider detection, emulator setup
- [docs/PERSISTENT_CLI.md](docs/PERSISTENT_CLI.md) — opt-in persistent CLI session manager
- [docs/DEVELOPMENT.md](docs/DEVELOPMENT.md) — project layout, code generation, testing, conventions

## License

MIT — see [LICENSE](LICENSE).
