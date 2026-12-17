# Tool reference

All tools return a JSON object with `snake_case` properties. Every result carries
`success` (boolean) and, on failure, `error_message`. Errors never propagate as exceptions across
the MCP boundary — a failing tool returns:

```json
{
  "success": false,
  "error_message": "connect_session failed: COM ProgID 'PCOMM.autECLConnList' is not registered ...",
  "error_kind": "no_provider",
  "is_error": true
}
```

`error_kind` is machine readable: `no_provider`, `timeout`, `terminal`, `bad_mnemonic`,
`bad_argument`, `cancelled`, or an exception type name for anything unexpected.

## Conventions

- **Rows and columns are 1-based**, matching EHLLAPI and every emulator UI. Row 1 / column 1 is the
  top-left character.
- **Field indexes are 0-based**, matching the `fields` array returned by `get_screen`.
- **`session` is the emulator short name** (`"A"`, `"B"`, …), not a host name.
- Tools that change the screen wait for host readiness before returning, unless documented
  otherwise.

---

## Discovery and lifecycle

### `list_sessions`

Lists the terminal sessions the detected emulator exposes. Call this first.

| Parameter | Type | Default | Description |
| --- | --- | --- | --- |
| `provider` | string? | `auto` | `auto`, `pcomm`, `ehllapi` or `fake`. |

Returns `{ provider, sessions: [{ name, provider, connected, rows, columns, description }], success }`.

The EHLLAPI provider cannot enumerate; it reports the conventional short names `A`–`Z` and notes
that existence is only verified on connect.

### `connect_session`

Attaches to a session and caches the connection for subsequent tools.

| Parameter | Type | Default | Description |
| --- | --- | --- | --- |
| `session` | string | — | Emulator short name. |
| `provider` | string? | `auto` | Provider override. |

Returns `{ session, provider, rows, columns, success }`.

### `disconnect_session`

Releases the cached connection. **Does not log the user off the host.**

| Parameter | Type | Default | Description |
| --- | --- | --- | --- |
| `session` | string | — | Emulator short name. |

---

## Reading the screen

### `get_screen`

The primary read tool: a complete structured snapshot.

| Parameter | Type | Default | Description |
| --- | --- | --- | --- |
| `session` | string | — | Emulator short name. |

Returns:

```json
{
  "session": "A",
  "rows": 24,
  "columns": 80,
  "text": "...newline separated screen...",
  "fields": [
    {
      "index": 0,
      "row": 1,
      "column": 2,
      "length": 20,
      "text": "USERID",
      "protected": true,
      "numeric": false,
      "hidden": false
    }
  ],
  "cursor_row": 5,
  "cursor_column": 20,
  "oia": {
    "input_inhibited": false,
    "alarm": false,
    "communication_error": false,
    "status_text": null
  },
  "success": true
}
```

**Hidden (non-display / password) fields are returned with empty `text`.** This is deliberate: MCP
clients log tool results, and a password field must not end up in a transcript.

### `read_field`

One field, addressed by index or by any coordinate inside it.

| Parameter | Type | Default | Description |
| --- | --- | --- | --- |
| `session` | string | — | Emulator short name. |
| `field_index` | int? | — | 0-based index from `get_screen`. |
| `row` | int? | — | 1-based row inside the field, when `field_index` is omitted. |
| `column` | int? | — | 1-based column inside the field. |

Provide either `field_index` **or** `row`+`column`.

### `get_text`

A fixed number of characters from a coordinate, ignoring field boundaries.

| Parameter | Type | Default | Description |
| --- | --- | --- | --- |
| `session` | string | — | Emulator short name. |
| `row` | int | — | 1-based row. |
| `column` | int | — | 1-based column. |
| `length` | int | — | Characters to read. Wraps across row boundaries. |

### `search_text`

Searches the *current* screen without waiting.

| Parameter | Type | Default | Description |
| --- | --- | --- | --- |
| `session` | string | — | Emulator short name. |
| `text` | string | — | Text to find. |
| `ignore_case` | bool | `false` | Case-insensitive comparison. |

Returns `{ session, found, row, column, success }`.

### `get_cursor`

Returns `{ session, row, column, success }`.

---

## `host_choose` — proposal only

Returns an advisory proposal for a visible field and one of the supported host commands. It
**never executes** the proposed action. The decision feature is disabled unless
`HOSTMCP_DECISIONS=on`; configured cloud endpoints additionally require `allowCloud: true`.
For several fields, pass all steps to `host_choose` once, then run one `batch`; execute only steps
with outcome `selected` and never guess abstained ones. Steps describe fields, never values the
agent intends to type. Every step is resolved against the same screen snapshot from before the plan
runs. After an Enter/AID key changes the screen, read the new screen and call `host_choose` again.

| Parameter | Type | Default | Description |
| --- | --- | --- | --- |
| `session` | string | — | Emulator short name. |
| `goal` | string | — | Goal for the proposal. Do not include credentials or secrets. |
| `targetLabelsJson` | string? | — | Optional JSON object mapping up to 50 visible field indexes to non-sensitive labels, e.g. `{"0":"account search"}`. When supplied, it defines the candidate subset. |
| `allowCloud` | bool | `false` | Explicit opt-in for a configured cloud decision endpoint. |
| `steps` | string[]? | — | Optional 1-10 field-description steps (1-200 characters each), resolved in one decision call. Never include field values to type. |
| `autoLabels` | bool | `false` | Derive each unprotected field's label locally from the protected/static text immediately to its left on the same row (falling back to the row above), trimming fill punctuation and limiting it to 40 characters. These derived prompt labels are sent to the model. |
| `model` | string? | — | Decision model for this call only: a preset (`ms11`, `luna`) or a model ID. |
| `account` | string? | — | GitHub login whose `gh` token authenticates this call only. |
| `escalate` | string? | — | Escalation for this call only: `auto`, `luna`, `ms11`, `none` or a model ID. |

The model receives the goal, the target IDs and labels, and supported command names only. By
default, targets are described using field position and attributes; screen text and field values
are not used. Hidden fields are omitted. Caller-provided labels must be labels, never field values,
passwords, or other sensitive data. When `autoLabels` is enabled, the derived text is sent as
prompt labels; inspect the screen first and only enable it when that protected/static text is safe
to send. Explicit `targetLabelsJson` entries override automatically derived labels. Auto-labeling
is off by default.

Supported action proposals are `get_screen`, `read_field`, `write_field`, `get_text`, `set_text`,
`send_keys`, `wait_for_ready`, `wait_for_text`, `search_text`, `get_cursor` and `set_cursor`.
These are names of implemented tools; returning one is not an invocation.

Returns `{ outcome, target, action, target_confidence, action_confidence, model, decision_ms, escalated, escalation_ms, input_tokens, output_tokens, timings_ms }`.
The outcome is `selected` or `abstained`. A selected target is a field index string.
`timings_ms` holds `collect` (reading the screen fields), `decide` and `total` in milliseconds.

When `steps` is supplied, returns
`{ outcome, steps: [{ step, text, outcome, target, action, target_confidence, action_confidence, model }], model, decision_ms, escalations, escalation_ms, input_tokens, output_tokens, timings_ms }`.
The plan outcome is `selected`, `partial`, or `abstained`; each step outcome is `selected` or
`abstained`. The `target` is the resolved field index string and is null for an abstained step.
Use only selected entries when constructing a batch; do not infer targets or actions for abstained
entries. Each entry describes the screen before the plan runs, not a later screen resulting from an
Enter/AID key.

### `host_run` — execute a caller-authored plan

`host_run` executes the user's explicit plan, stopping at the first abstained or failed step. Field
steps on one screen are resolved together in one decision call. An AID key is sent and waits for
host readiness; later field steps are then resolved against the newly returned screen. Key steps
are explicit and do not call the model. The only model-selected field actions are `write_field`,
`read_field` and `set_cursor`.

| Parameter | Type | Default | Description |
| --- | --- | --- | --- |
| `session` | string | — | Emulator short name. |
| `goal` | string | — | Goal; do not include credentials or secrets. |
| `steps` | string | — | JSON array (1-10 items). A field step is `{"text":"describe the field","value":"slotName"}`. A key step is `{"text":"describe the key press","keys":"[enter]"}`. `keys` must be exactly one bracketed mnemonic; key steps never invoke the model. |
| `values` | string | — | JSON object mapping slot names to actual text, e.g. `{"userId":"<local value>"}`. Values are used only for local `write_field` calls and are never included in decision requests. |
| `targetLabelsJson` | string? | — | Optional field-index-to-non-sensitive-label map. |
| `allowCloud` | bool | `false` | Explicit opt-in for a configured cloud endpoint. |
| `autoLabels` | bool | `false` | Derive prompt labels from protected/static screen text locally; those labels are sent to the model. |
| `model` / `account` / `escalate` | string? | — | Per-call decision overrides, as for `host_choose`. |

Example CLI invocation (keep the placeholders local and do not put their actual contents in
`goal`, `text`, or `targetLabelsJson`):

```powershell
hostmcp run A --goal "complete the requested sign-on" `
  --steps '[{"text":"user id field","value":"userId"},{"text":"submit sign-on","keys":"[enter]"},{"text":"transaction field","value":"transaction"}]' `
  --values '{"userId":"<local user id>","transaction":"<local transaction>"}' `
  --allow-cloud
```

The result reports per-step outcome, selected action/field, model, decision and execution timing,
and token counts. Decision timing and token counts are attached once to the first field step in
each decision call and also summarized at the top level. The final screen summary includes only
dimensions, cursor/OIA state, and field positions/attributes; it omits screen text and field values.
No action is guessed after an abstention or failure; later steps are marked `not_run`.

### `host_run_steps` — decide each step on the current screen

`host_run_steps` (CLI `run-steps`) runs 1-20 steps one at a time. Before each step it reads the
screen fresh, offers the same field candidates as `host_choose` plus a `keyboard` target for
whole-screen key presses, lets the model pick a target and one of `write_field`, `read_field`,
`set_cursor` or `send_keys`, and executes it. It is marked destructive because it changes the
host screen. Use `host_run` when the plan and the screen sequence are known in advance.

| Parameter | Type | Default | Description |
| --- | --- | --- | --- |
| `session` | string | — | Emulator short name. |
| `goal` | string | — | Goal; do not include credentials or secrets. |
| `steps` | string | — | JSON array of strings or `{"text":"describe the step","args":{"text":"value to type","keys":"[enter]"}}` objects. Only `text` is sent to the model; `args` stay local. |
| `allowed` | string | — | Instead of `steps`: JSON array of 1-20 approved `{label,action,args}` operations on visible fields. Do not combine with `autoLabels`. |
| `allowCloud` | bool | `false` | Explicit opt-in for a configured cloud endpoint. |
| `threshold` | number | `0.75` | Confidence threshold 0.5-1 for the target and the action. |
| `autoLabels` | bool | `false` | Derive prompt labels from protected/static screen text locally; those labels are sent to the model. |
| `model` / `account` / `escalate` | string? | — | Per-call decision overrides, as for `host_choose`. |

`write_field` types `args.text`; `send_keys` presses `args.keys` (on the chosen field, or anywhere
for the `keyboard` target). Unknown args, non-string args and unknown mnemonics are rejected before
any decision request. Returns
`{ outcome, goal, steps: [{ step, text, outcome, target, target_label, action, target_confidence, action_confidence, model, escalated, result, error, timings_ms }], completed_steps, escalations, input_tokens, output_tokens, timings_ms }`
with outcome `completed`, `abstained`, `stuck` (same target and action on an unchanged screen),
`stale` (the field vanished twice) or `failed`, and `timings_ms` holding `observe`, `decide`,
`act` and `total`.

```powershell
hostmcp run-steps A --goal "sign on" --steps-json steps.json --allow-cloud
# steps.json: [{"text":"user id field","args":{"text":"<local value>"}},{"text":"press enter to sign on","args":{"keys":"[enter]"}}]
hostmcp run-steps A --goal "Read the heading" --allowed '[{"label":"Read heading","action":"read_field","args":{"fieldIndex":0}}]'
```

In bounded mode (`--allowed`), the model may select a subset and order the approved operations.
Only the goal, public labels and action names leave the process. `read_field` and `set_cursor`
take a zero-based `fieldIndex`; `write_field` also requires a `text` string that fits an editable
field. No key presses, hidden fields or automatic labels. Each entry can run at most once.

Repeat `--step "<text>"` for steps without args; they run before the `--steps-json` steps. The CLI
exits non-zero unless the outcome is `completed`; `--steps-json -` reads standard input.

### `host_verify` — check an expectation against the current screen

`host_verify` (CLI `verify`) returns `verified`, `not-verified` or `uncertain` for an expectation
such as "the main menu is shown". Unlike `host_choose`, it **sends a screen summary to the
decision model**: cursor, keyboard lock, visible fields and the visible screen text with hidden
fields blanked, capped at 8 KB. Do not use it on screens with data that must not leave the machine.

| Parameter | Type | Default | Description |
| --- | --- | --- | --- |
| `session` | string | — | Emulator short name. |
| `expectation` | string | — | What should be true, at most 500 characters (CLI `--expect`). |
| `allowCloud` | bool | `false` | Explicit opt-in for a configured cloud endpoint. |
| `threshold` | number | `0.75` | Probability threshold 0.5-1 for `verified` or `not-verified`. |
| `model` / `account` / `escalate` | string? | — | Per-call decision overrides, as for `host_choose`. |

Returns `{ outcome, expectation, probability, threshold, model, decision_ms, escalated, input_tokens, output_tokens, timings_ms }`
with `timings_ms` holding `collect`, `decide` and `total`. The CLI exits 0 for every outcome.

### CLI decision configuration

Decision settings are opt-in and stored at `%APPDATA%\hostmcp\decision.json` by default. The
`hostmcp decision` command is local CLI configuration only:

```powershell
hostmcp decision status
hostmcp decision enable
hostmcp decision set --preset luna --account <gh login>
hostmcp decision set --endpoint http://127.0.0.1:8080/x --format decisions --model test-model --auth none --escalate none
hostmcp decision disable
hostmcp decision reset
```

Each command prints the effective configuration as JSON, including `account`, `escalate` and the
resolved `escalation` model. `--preset ms11|luna` sets endpoint, format, model and `gh` auth;
explicit options override it. `decision set` without options prints its usage, exits 1 and does
not change the file. Environment variables override persisted
values. `HOSTMCP_DECISION_CONFIG` changes the config file path.

Decision configuration:

| Variable | Default | Meaning |
| --- | --- | --- |
| `HOSTMCP_DECISIONS` | off | Set to `on` to enable local decision requests. |
| `HOSTMCP_DECISION_ENDPOINT` | Copilot System One | Override the decision endpoint. Non-loopback endpoints require explicit cloud consent. |
| `HOSTMCP_DECISION_MODEL` | Format-dependent | Model identifier; defaults are supplied by the selected format. |
| `HOSTMCP_DECISION_FORMAT` | `systemone` | Response format: `systemone` or `decisions`. |
| `HOSTMCP_DECISION_AUTH` | Endpoint-dependent | Authentication mode: `gh`, `none`, or `env:VAR`. |
| `HOSTMCP_DECISION_ESCALATE` | `auto` | Escalation model, `none`, or a model ID; loopback endpoints do not implicitly escalate. |

---

## Writing

Writing tools **do not submit the screen**. Use `send_keys` with an AID mnemonic
(`[enter]`, `[pf3]`, …) to hand control to the host.

### `write_field`

| Parameter | Type | Default | Description |
| --- | --- | --- | --- |
| `session` | string | — | Emulator short name. |
| `text` | string | — | Text to place in the field. |
| `field_index` | int? | — | 0-based index from `get_screen`. |
| `row` / `column` | int? | — | 1-based coordinate inside the field. |

The text is truncated to the field length. Writing to a protected field fails with
`error_kind: "terminal"`.

### `set_text`

| Parameter | Type | Default | Description |
| --- | --- | --- | --- |
| `session` | string | — | Emulator short name. |
| `row` | int | — | 1-based row. |
| `column` | int | — | 1-based column. |
| `text` | string | — | Text to write. |

### `set_cursor`

| Parameter | Type | Default | Description |
| --- | --- | --- | --- |
| `session` | string | — | Emulator short name. |
| `row` | int | — | 1-based row. |
| `column` | int | — | 1-based column. |

---

## Keystrokes and synchronization

### `send_keys`

The workhorse. Literal text mixed with bracketed mnemonics.

| Parameter | Type | Default | Description |
| --- | --- | --- | --- |
| `session` | string | — | Emulator short name. |
| `keys` | string | — | For example `USER01[tab]SECRET[enter]`. Write `[[` for a literal `[`. |
| `wait_for_ready` | bool | `true` | Wait for the OIA keyboard lock to clear before returning. |
| `timeout_seconds` | int? | `30` | Timeout for the readiness wait. |

Returns a full `get_screen`-shaped result **after** the host responded, so a single call covers the
usual type–submit–read cycle.

Set `wait_for_ready: false` only for keystrokes that never reach the host (cursor movement, local
field editing). Waiting when nothing was submitted just burns the timeout.

Supported mnemonics:

| Category | Mnemonics |
| --- | --- |
| AID keys | `[enter]` `[clear]` `[pf1]`–`[pf24]` `[pa1]`–`[pa3]` `[attn]` `[sysreq]` |
| Navigation | `[tab]` `[backtab]` `[home]` `[end]` `[left]` `[right]` `[up]` `[down]` |
| Editing | `[delete]` `[backspace]` `[insert]` `[eraseeof]` `[eraseinput]` `[reset]` |
| Diagnostic | `[test]` |

Mnemonic names are case-insensitive. `[pf03]` and `[pf3]` are the same key. An unknown mnemonic
fails fast with `error_kind: "bad_mnemonic"` and lists the supported names.

### `wait_for_ready`

Waits until the OIA reports the keyboard is no longer inhibited.

| Parameter | Type | Default | Description |
| --- | --- | --- | --- |
| `session` | string | — | Emulator short name. |
| `timeout_seconds` | int? | `30` | Timeout. |

Returns `{ session, elapsed_milliseconds, oia, success }`. A timeout is reported with
`error_kind: "timeout"` rather than an exception.

### `wait_for_text`

Waits for a text to appear. Use this when the host redraws in several steps and the keyboard
unlocks before the final screen arrives.

| Parameter | Type | Default | Description |
| --- | --- | --- | --- |
| `session` | string | — | Emulator short name. |
| `text` | string | — | Text to wait for. |
| `row` | int? | — | 1-based row. With `column`, the text must appear exactly there. |
| `column` | int? | — | 1-based column. |
| `ignore_case` | bool | `false` | Case-insensitive comparison. |
| `timeout_seconds` | int? | `30` | Timeout. |

---

## `batch`

Runs several tools sequentially in one round trip, waiting for host readiness between steps. This
is the efficient way to drive a multi-screen transaction.

| Parameter | Type | Default | Description |
| --- | --- | --- | --- |
| `steps` | string | — | JSON array of step objects. Each needs a `tool` property; the rest are that tool's arguments. |
| `stop_on_error` | bool | `true` | Stop at the first failing step. |

```json
[
  { "tool": "send_keys",     "session": "A", "keys": "LOGON[enter]" },
  { "tool": "wait_for_text", "session": "A", "text": "PASSWORD" },
  { "tool": "write_field",   "session": "A", "row": 8, "column": 20, "text": "..." },
  { "tool": "send_keys",     "session": "A", "keys": "[enter]" },
  { "tool": "get_screen",    "session": "A" }
]
```

Returns `{ steps: [{ index, tool, success, result, error_message }], steps_executed, success }`.
`batch` cannot nest — a step with `"tool": "batch"` is rejected.

---

## `transfer_file` — not implemented

IND$FILE transfer is **defined but not implemented**. The tool validates its arguments, connects
the session, and then returns an unsuccessful transfer result:

```json
{
  "session": "A",
  "bytes_transferred": 0,
  "message": "IND$FILE transfer is not implemented ...",
  "success": false,
  "error_message": "IND$FILE transfer is not implemented ..."
}
```

Invalid arguments (an unknown `direction`, a relative `local_path`) fail earlier with
`error_kind: "bad_argument"`.

| Parameter | Type | Default | Description |
| --- | --- | --- | --- |
| `session` | string | — | Emulator short name. |
| `direction` | string | — | `send` (workstation → host) or `receive` (host → workstation). |
| `local_path` | string | — | Absolute workstation path. |
| `host_file` | string | — | Host dataset or member, for example `USER.DATA(MEMBER)`. |
| `options` | string? | — | Emulator specific options, for example `ASCII CRLF`. |
| `timeout_seconds` | int? | `300` | Transfer timeout. |

### Why it is deferred

The tool exists now so the contract is stable, but the implementation is not trivial and is easy to
get dangerously wrong:

- **PCOMM** exposes transfer through `autECLSession.autECLXfer` (`SendFile`/`ReceiveFile`) with
  emulator-specific option strings, and the option syntax differs between CMS, TSO and CICS hosts.
- **EHLLAPI** has no transfer function at all. It would have to be driven by typing an `IND$FILE`
  command and screen-scraping the progress, which is fragile.
- **Overwriting a host dataset is destructive and irreversible.** It needs an explicit confirmation
  design and a clear audit story before an agent is allowed to do it.

Track the work before relying on it. Until then, run transfers through the emulator's own UI.
