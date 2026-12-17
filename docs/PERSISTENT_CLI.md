# Persistent CLI session manager

The CLI normally creates and disposes its terminal provider and session manager for every
invocation. Opt in to a local daemon when you need an emulator connection (or fake-provider state)
to survive across separate `hostmcp` commands:

```powershell
hostmcp connect A --provider pcomm --persistent
hostmcp screen A --provider pcomm --persistent
hostmcp send A "[enter]" --provider pcomm --persistent
hostmcp daemon --stop --provider pcomm
```

`--persistent` is opt-in. To enable it for a shell instead, set
`HOSTMCP_PERSISTENT_CLI=1`; `--no-persistent` overrides that setting for one command. The
`providers` diagnostic always probes locally and does not use the daemon.

## Native fast client

`hostmcp-fast` is a Windows NativeAOT front end for common terminal commands. It uses the same
user/session/provider/timing/dimension pipe identity and JSON-line request protocol as the managed
CLI. It first tries the existing daemon; a pipe connection failure launches the managed `hostmcp`
with the original arguments and inherited stdin/stdout/stderr. Commands that need local behavior
(for example `providers`, `daemon`, and `decision`) and unsupported options use the managed CLI.
`--no-persistent` also bypasses the fast pipe.

The fast client supports the common session, screen, field, text, cursor, wait, search and
`batch` operations, plus the decision commands `choose` (with `--json`), `run-steps` and `verify`,
whose JSON output matches the managed CLI. `sessions`, `screen`, `send`, and `wait-text` use the fast path only with
`--json` so their normal managed rendering is preserved; `choose` without `--json`, `run`,
`run-steps --steps-json -` and `transfer-file` stay managed. Like `hostmcp`, it accepts and
ignores the global `-q`/`--quiet` flag.

Install the local tools with `scripts\install-local.ps1 -Version <version>`; the script stops
matching daemons, installs the managed tools, publishes `hostmcp-fast.exe`, places it beside
`hostmcp.exe`, and writes the managed executable path to
`%LOCALAPPDATA%\hostmcp\native-client.txt`. The wrapper can use another configuration path through
`HOSTMCP_FAST_CONFIG`. Start a daemon using the managed CLI, then use the fast executable:

```powershell
hostmcp connect A --provider pcomm --persistent
hostmcp-fast get-cursor A --provider pcomm --json
hostmcp-fast get-text A --row 8 --column 20 --length 8 --provider pcomm --json
hostmcp daemon --stop --provider pcomm
```

### Batch input and results

Both clients accept inline JSON, `--input <file>` or a JSON array on stdin. Omit the input option
to read stdin, or specify `-i -` or `--input -`. For example, with a running fake-provider daemon:

```powershell
'[{"tool":"get_cursor","session":"A"}]' | hostmcp-fast batch --provider fake --input -
```

The fast client connects **before** reading stdin. If the connection fails, the managed CLI
receives the original input. Once connected, the client reads to EOF and sends one `BatchAsync`
request without retry. Supply the input promptly: the daemon allows five seconds to receive
the request and limits the encoded request line to 1,048,576 characters.

The complete batch result goes to stdout as JSON, even without `--json` and even if a step
fails. The exit code is `0` on success or `1` when any step fails. `--continue-on-error`
executes the remaining steps without turning failure into success. Empty or malformed input
produces an `Error:` diagnostic on stdout and exit code `-1` instead of a batch result.

## Daemon lifecycle

The CLI starts one hidden daemon per Windows user and provider on first use. Commands send the
same `IHostTerminalService` operations used by the regular CLI through a current-user-only named
pipe. Each provider has a separate pipe and session manager. The daemon executes one request at a
time, keeps connected sessions alive, and exits after five minutes without a request or immediately
after `hostmcp daemon --stop`. Stopping it disposes the provider sessions but does not log off the
host emulator.

If a client connects and closes before the daemon accepts the connection, the daemon discards
that connection and listens for the next client. No terminal operation has run at that point.

The daemon does not replay a failed request. If the pipe closes or the daemon exits during an
operation, the CLI reports the failure and the caller must inspect the host before deciding whether
to issue another command. Cancelling a CLI command after sending a request does not cancel an
operation already running in the daemon. Do not retry state-changing operations blindly.

Pipe and daemon identity are scoped to the current Windows user SID, logon session, provider and
terminal timing/dimension configuration. The client and daemon both require current-user-only pipe
access. File transfers still require an absolute Windows path, including inside a batch.
Use `HOSTMCP_SESSION_MANAGER_INSTANCE` to isolate multiple workflows with the same settings.
Use the same environment and provider when stopping the daemon.

This pilot is local to the current Windows user and machine. It is not a Windows service, does not
survive logoff or reboot, and does not provide cross-user sharing. `HOSTMCP_PROVIDER=fake` can be
used to exercise persistent state without connecting to an emulator.

## Performance notes

### Five-step stdin batch

On Windows x64, both Release executables ran `batch --input - --provider fake --persistent --json`
against the same warm, isolated fake-provider daemon. Each fresh process received `set_text`,
`get_text`, `set_cursor`, `get_cursor` and `search_text` on stdin. After one excluded warm-up
pair, 24 pairs alternated which client ran first. Timings include process startup, stdin,
the pipe round trip, and process exit. The p95 is the nearest-rank value (23rd of 24).

| Client | Median | p95 |
| --- | ---: | ---: |
| `hostmcp.exe` (managed) | 572.4 ms | 609.4 ms |
| `hostmcp-fast.exe` (NativeAOT) | 222.9 ms | 246.9 ms |

All 24 measured pairs had identical JSON stdout, empty stderr and exit code `0`. The native
median was about 2.6× faster in this local sample; this does not measure a live emulator.
To reproduce from a checkout with restored dependencies, use PowerShell 7:

```powershell
dotnet publish src\HostMcp.CLI\HostMcp.CLI.csproj -c Release --no-restore
dotnet publish src\HostMcp.CLI.Native\HostMcp.CLI.Native.csproj -c Release -r win-x64 --no-restore
pwsh -NoProfile -File .\scripts\measure-stdin-batch.ps1
```

The script uses a fresh `HOSTMCP_SESSION_MANAGER_INSTANCE`, makes managed fallback fail
instead of counting it as a native sample, and stops only its own daemon.

### Earlier single-command measurements

The daemon is intended to amortize **real emulator session attachment**, not to make a no-op fake
provider faster. A local Windows measurement used the Debug .NET 9 CLI, ten fresh CLI processes
per command case, and the median elapsed wall time (`--no-persistent` for in-process, `--persistent`
for daemon):

| Phase / command | Measured time |
| --- | ---: |
| CLI process startup (`--version`) | 289 ms |
| In-process fake `get-cursor` | 400 ms |
| Warm persistent fake `get-cursor` | 464 ms |
| First persistent command including daemon launch/readiness | 923 ms |
| Named-pipe connect, measured separately (20 connections) | 0.34 ms |
| Request/response after connection, including daemon dispatch (20 calls) | 0.84 ms |
| In-process fake service call after initialization (20 calls) | 0.05 ms |

The earlier local sample was 328 ms in-process and 425 ms persistent; the newer managed sample was
400 ms and 464 ms respectively. A follow-up used 12 fresh processes per path against an already
running fake-provider daemon: `dotnet hostmcp.dll get-cursor A --provider fake --persistent --json`
had a 443.7 ms median, while the Release NativeAOT command
`hostmcp-fast.exe get-cursor A --provider fake --json` had a 105.3 ms median (about 4.2× faster).
This is still process-per-command wall time, not a controlled benchmark. The fake service call is
effectively free, and the native client keeps the same pipe path rather than changing the daemon
protocol.

The initial daemon-launch command is intentionally slower because it starts a second process and
waits for the pipe to become ready. No live PCOMM/EHLLAPI host was attached during this
measurement. If attaching to the user's real emulator takes seconds, preserving that already-open
connection across commands can outweigh the measured ~64 ms warm-call difference after the first
command; measure with the actual emulator before enabling it by default.
