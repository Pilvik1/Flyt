# Desk cockpit

Flyt Desk is the human-operated session-control layer. It launches one to ten
Claude, Codex, OpenCode, or shell panes, keeps their identities durable, and makes the next
required operator action visible.

## Templates

Create `.flyt/desk.json` interactively:

```powershell
flyt desk configure --path .
```

The guided configurator prompts for and validates a working directory for every
pane. It accepts `.`, `..`, `~`, absolute paths, or a numbered recent repository.
Use `--panes`, `--providers`, and pipe-delimited `--working-directories` for a
repeatable non-interactive configuration. The provider list accepts `claude`,
`codex`, `opencode`, and `shell`.

Create it with `flyt desk new --name NAME --template default`. A pane can define its
provider, stable name, role, task, working directory, command, colour, tags, and
provider session ID. Relative working directories resolve from the workspace.
Global named templates can be stored under the Flyt state directory in
`templates/<name>.json`.

## Colour and attention semantics

Role colour is stable: planner cyan, builder blue, researcher purple, reviewer
magenta, verifier green, ops yellow, and shell grey. State colour changes:
Working blue, Needs Input yellow, Done green, Failed red, and inactive/unknown grey.
Every state also has text and a coloured glyph; colour is never the only signal.
Every pane keeps a persistent top header containing its configured name, a
role-colour badge, role, state, repository, and task when space permits. A deliberately
faint, near-black role tint is applied to terminal-default background cells; provider
applications remain free to paint their own cells. The badge is stored in the pane
title so it remains visible through psmux's attached-client renderer; the focused
pane also receives the role-coloured active border.

State evidence is ranked:

1. psmux OSC 7501 program status (`working`, `blocked`, `done`, `error`);
2. conservative provider-output attention signals;
3. pane process liveness and exit code;
4. persisted registration state.

These states drive attention and notification only. They do not complete Mission
steps or replace deterministic verification.

## Cockpit and filtering

`flyt desk open --path .` is the primary entry point for an existing Desk. It
reopens the selected Desk, restores the most recently focused pane, applies the
adaptive layout, runs state reconciliation and queue dispatch while attached,
and enters the interactive psmux grid. With no name it opens the only Desk for the
current workspace or shows a picker when several exist. Creation is always explicit
through `desk new` or the guided configurator.

The integrated grid uses:

- a stable role-colour badge and very faint background tint in every pane;
- explicit state glyph and text, kept separate from role identity;
- a role-coloured active border and dimmed inactive panes;
- compact `pane · ROLE · STATE · task · repo` headers;
- an aggregate `repo/branch · agents · working · waiting · queue · RAM` status line;
- persistent `Ctrl+b→n add · x close · O menu · F1 keys` control hints; and
- adaptive layouts for one through ten panes.

Focus and layout metadata survive reconciliation and stop/reopen cycles. `--no-attach`
applies and verifies the cockpit configuration without entering the full-screen client.

### Keyboard controls and overlays

| Keys | Action |
|---|---|
| `Alt+1` … `Alt+9` | Jump directly to panes 1–9 |
| `Alt+0` | Jump directly to pane 10 |
| `F1` | Open the shortcut sheet without using the prefix |
| `Ctrl+b`, `A` | Focus the next pane needing attention |
| `Ctrl+b`, `Z` | Zoom or restore the active pane |
| `Ctrl+b`, `n` or `N` | Add a pane to the running Desk |
| `Ctrl+b`, `X` or `x` | Close the active pane after a warning |
| `Ctrl+b`, `S` | Preview and send text |
| `Ctrl+b`, `R` | Confirm and restart/resume the active pane |
| `Ctrl+b`, `H` | Create and deliver a structured handoff |
| `Ctrl+b`, `Q` | Queue work for the active pane |
| `Ctrl+b`, `L` | Show recent logs in a popup |
| `Ctrl+b`, `O` | Open the Desk action menu |
| `Ctrl+b`, `?` | Show the Flyt Desk shortcut sheet |

The prefix is a sequence, not a chord: press `Ctrl+b`, release both keys, then press
`n`, `x`, or another action key. The status line shows this sequence and `F1` opens
the complete key map without a prefix. Flyt applies these bindings when a Desk opens. If
the installed version predates v0.6.2 or the terminal intercepts the key, use the
explicit CLI commands below.

The action menu keeps pane creation and removal, queue state, failure receipts,
history, logs, handoffs, and pane jumping in context instead of forcing the operator
into a separate dashboard. Added panes are registered durably and survive
stop/reopen. Closing a pane always warns that the process and unsaved terminal work
will be lost; any queued or dispatched work assigned to that pane is cancelled.

Role colour is stable: planner cyan, builder blue, researcher/reviewer purple,
verifier green, ops yellow, and generalist white. Every pane keeps its role badge in
the border title and a deliberately subtle near-black tint; the active pane also uses
its role colour for the border. High-contrast and no-colour profiles suppress the tint.
Provider state remains a separate glyph so role and attention are not conflated.

The same lifecycle operations are available without the popup:

```powershell
flyt desk add-pane --name full-review --provider codex --pane reviewer-2
flyt desk remove-pane --name full-review --pane reviewer-2
```

The last pane cannot be removed; use `flyt desk stop` to close one Desk or
`flyt desk stop --all` from a normal PowerShell window to close every Desk.

Popup bindings use psmux's `PSMUX_SESSION` job context plus a live active-pane lookup
when the key is pressed instead of embedding the last configured Desk or relying on
unexpanded psmux format placeholders. Flyt also qualifies each session-local pane ID
with its owning Desk before focus, send, restart, capture, style, or close operations.
This keeps all controls scoped to the active Desk when several named Desks share one
psmux server.

`flyt desk watch --notify` refreshes the cockpit and requests both a native Windows
toast and an OSC 9/BEL terminal fallback when a pane newly needs input, completes,
or fails. A successful native request means Windows accepted it, not necessarily
that Windows displayed it. Filter `status` or `watch` with `--name`, `--role`,
`--tag`, `--state`, or `--search`. Use `flyt desk notify` to test API acceptance and
`flyt doctor --interactive` to record human-visible delivery.

`flyt desk focus --name NAME --next` prioritizes Needs Input, Failed, then Done.

## Targeted send

`flyt desk send` selects recipients with `--pane`, `--role`, `--tag`, `--state`,
or `--all`. Multi-pane sends require `--yes` after the recipient preview. Shell
panes are excluded unless `--include-shell` is present. Text crosses a base64
bracketed-paste boundary and is submitted separately, preserving multiline input.

## Recovery and failure receipts

`flyt desk recover --name NAME` previews recovery. Add `--apply` to re-create a
missing Desk, add missing panes, or restart dead panes. Claude, Codex, and OpenCode resume
identities are translated into provider-owned launch commands when present. OpenCode
uses its documented [`--session`](https://opencode.ai/docs/cli/) interface.

The first dead transition stores a failure receipt with pane identity, command,
working directory, exit code, recent output, tracked memory, and timestamp.
Inspect receipts with `flyt desk failures --name NAME`.

## Resource-gated work queue

The cockpit displays tracked pane-process memory. Templates define a memory
warning threshold and a maximum number of simultaneously active panes tagged
`expensive`. Queue work with:

```powershell
flyt desk queue add --name NAME --pane verifier --text "Run tests" --expensive
flyt desk queue list --name NAME
flyt desk queue dispatch --name NAME
```

The dispatcher never kills or pauses interactive agents. It claims queued work
durably, then sends it only when the target pane is available, the Desk is below
its memory threshold, and the expensive-work ceiling has capacity. `desk watch`
runs the dispatcher continuously. Completion or failure is derived from a newer
structured pane transition after dispatch, not stale output.

## History and reopen

Pane transitions, sends, queue actions, recovery, and handoffs are written to the
SQLite event ledger. Search them with `flyt desk history --search TEXT`; add
`--name NAME` to scope the result. `flyt desk reopen --name NAME` recreates a
stopped or missing Desk from its durable pane definitions and provider resume IDs.

## Structured handoffs

`flyt desk handoff` writes a JSON handoff under `.flyt/handoffs`, captures the
current branch and changed files, and writes a binary-capable Git patch when a
working-tree diff exists. Optional decisions, verification evidence, and blockers
travel with the bundle. `--send` pastes the artifact path and requested action into
the destination pane.

Windows CI runs real ten-pane and concurrent two-Desk psmux lifecycles using shell panes and proves
integrated chrome configuration, role/state headers, action dispatch, re-adoption,
queueing, handoffs, history, focus persistence, stop/reopen, and recovery after
unexpected psmux session loss. The target-host proof remains mandatory for
authenticated Claude/Codex sessions, provider-specific resume, visual ConPTY colour
rendering, popup ergonomics, and interactive toast delivery on Håkon's machine.

Flyt requires psmux 3.4.0 or newer and checks the viewport before attaching. Set
`NO_COLOR=1`, `FLYT_ASCII=1`, or `FLYT_HIGH_CONTRAST=1` before launch for the
corresponding fallback. See [operator-guide.md](operator-guide.md) for supported
sizes, the full keyboard map, and recovery recipes.
