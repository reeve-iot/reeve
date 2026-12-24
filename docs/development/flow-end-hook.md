# The flow end hook

An action flow or a configuration flow can override `OnFlowEndedAsync(flowId, reason, ct)`. Reeve calls it when the
operator aborts the flow, when a step times out or fails, and when the flow reaches its deadline, so the plugin can tidy
up what the flow had started: close a commissioning window, stop a pairing run, drop a connection. The [plugin authoring
guide](plugin-authoring.md#when-a-flow-ends-without-the-plugin-ending-it) has the short version. This page lists every
ending, those that do not call the hook included.

## When it is called

Every end of a flow, including one the plugin reports itself, first takes the flow's state out of the replica that holds
it, the moment the end is decided and before the host does anything else with it (creating or updating an instance
included). The end that got the state is the flow's end; one that finds none does nothing. Only a winning end that is not
the plugin's own tells the plugin, and the end does not wait for it: the notice runs in the background, so a hook can
start before the operator's abort has answered. A flow that is over takes no further step, save or abort (410).

Because delivery is detached, a notice can arrive after the operator started a new flow. A hook that stops a resource
shared between flows (a commissioning window, a pairing run) must check that the resource still belongs to `flowId`
before it stops it.

| How the flow ends | Hook | Reason | Runs on | Notes |
| --- | --- | --- | --- | --- |
| The plugin returns `Finish` | no | | | If an abort ended the flow while the step ran, the `Finish` is discarded: no instance is created or updated, and the submit answers 410. |
| The plugin returns `Error` | no | | | An `Error` that lost to an abort is discarded likewise and answers 410. |
| A `Finish` whose instance create or update fails | no | | | The plugin reported `Finish`, so it is not told; the operator sees the failure. |
| The operator aborts | yes | `Aborted` | The replica that handled the abort. | An abort of a flow that already ended answers 410 and calls nothing. |
| The operator aborts while a step is still running | yes | `Aborted` | As above. | The hook runs while `SubmitAsync` is still in flight. What that step then returns (`Finish` included) is discarded. |
| A step runs past the submit time bound (30 s, 180 s for a `Polling` step) | yes | `TimedOut` | The replica that ran the step. | The step's own task is abandoned, not stopped; the hook is how the plugin stops what it started. |
| `SubmitAsync` throws | yes | `Failed` | The replica that ran the step. | The exception type is audited, never its message. |
| The host cannot decrypt the flow's stored answers or OAuth tokens | yes | `Failed` | The replica that ran the step. | |
| The flow reaches its deadline (30 minutes without a submit or poll) | yes | `Expired` | The replica that holds the flow. | A submit before the deadline moves it. |
| A new flow starts while another is open | no | | | The host has no replacement: each start is an independent flow. A plugin that allows one run at a time decides what to do with the older one in its own `SubmitAsync`. |
| The replica that holds the flow stops | no | | | The flow is gone with it, and the next submit answers 410. |
| The host is shutting down | | | | A hook that is running is cancelled through its token. A notice that starts while the host is stopping runs no hook. |
| The plugin instance stops, reloads or is uninstalled while a flow is open | no | | | There is no live plugin to call. A later expiry finds none or a new incarnation, which must ignore a flow id it holds nothing for. |
| The client disconnects mid-step | no | | | The flow stays for its next submit. |

## What the hook guarantees

- **At most once per flow, across replicas.** Only the end that took the flow's state calls the plugin.
- **Never after the plugin's own `Finish` or `Error`.** That end is taken when it is decided, so no abort, timeout or
  expiry tells the plugin afterwards, however long the host then spends creating the instance.
- **The hook is bounded** (`ConfigFlow:EndHookTimeoutMs`, default 5 s). It receives a token cancelled at that bound or
  when the host stops; a hook that outlasts the bound is abandoned, and a throw is logged by type only. A hook never
  fails or delays the operator's abort.
- **Best-effort.** The plugin is not told when the replica that holds the flow stops, or when the host stops after an end
  was decided and before its notice was delivered. Keep a deadline of your own for the work (Matter keeps one for
  pairing) and treat the hook as the fast path.
- Do not rely on the hook seeing the flow's in-memory state: it can run on a replica that ran no step of the flow. Stop
  the work through something every replica reaches, such as the adapter or a shared store, keyed by the flow id.
- Ignore a flow id you hold nothing for. The hook can arrive after the plugin already finished its work, or for a flow
  that ran on another replica.
- Do not log or audit anything secret from the hook. It receives no answers.

A `Finish` refused after the plugin's external effect leaves that effect without an instance.
