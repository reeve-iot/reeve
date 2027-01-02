# Blueprints

A blueprint is a ready-made workflow that you install by filling in a short form: which motion sensor, which light, how
long. It is published in a remote repository, verified by checksum and installed against typed inputs that are bound at
install time. Administrators decide which repositories are trusted, and installing is a household-member action.

A blueprint install, rollback, update or repair, and a workflow bundle import, scan the published workflow for device
references, along with the automations bound to it and the workflows that call it, in the transaction that makes the
version current, so problems appear as they do after an editor publish, and automations get the same
[holds](automation-and-workflows.md#switch-and-holds). A rollback, update or repair whose rendered definition and
input/output parameter documents are structurally unchanged writes no new workflow version and skips the scan. One whose
rendered workflow does not compile changes nothing. An update, repair or rollback that found the workflow already
as rendered answers `409` and changes nothing when the workflow was published before it could be applied.

The official blueprints are in [reeve-iot/reeve-blueprints](https://github.com/reeve-iot/reeve-blueprints).

## Repository manifest

The manifest is the file `reeve-blueprints.json`, at the repository root or under the repository's configured path:

```json
{ "schemaVersion": 1, "blueprints": [ {
    "id": "motion-lights", "name": "Motion Lights", "version": "1.0.0",
    "file": "blueprints/motion-lights.json", "checksum": "sha256:<hex>",
    "tags": ["lighting"], "minPlatformVersion": "1.0.0", "author": "<author>",
    "description": "Turn on lights when motion is detected." } ] }
```

`id`, `name`, `version`, `file` and `checksum` are required. `schemaVersion` must be `1`. An unknown version is
rejected and recorded as the repository's last sync error. Each referenced file is a workflow export with the
blueprint's own `id`, `author`, `tags`, `version`, `inputs` and `changelog` beside it. Any other member is refused by
name with a `400`, as `schemas/blueprints.schema.json` lists.

Raw URLs resolve for the common hosted-Git layouts, or from a configured template such as
`https://<host>/raw/{branch}/{path}`. Reeve fetches each file by its URL and uses neither SSH nor a clone of the repository.

Every sync request, and every redirect hop it follows, must go to a host on `Repositories:AllowedHosts`; the GitHub
commit lookup on `api.github.com` is the one fixed exception. A github.com or GitLab repository URL must be on that list
even when the repository has a raw-URL template. A request or a redirect to another host is not sent, is written to the
egress block log, and fails the sync with an error that names the host it was refused for and, for a redirect, the host
that redirected.

### Private repositories

A private repository references a stored repository credential. The credential's host is a host
(`gitlab.example.org`), a host and port (`gitlab.example.org:8443`) or an http(s) URL with no path
(`https://gitlab.example.org`); it is stored as a lower-case host and port with the default port left out, and any other
value is refused when the credential is created. A credential is attached to a repository only when its host is the
repository URL's host and port; github.com, `api.github.com`, `raw.githubusercontent.com` and `codeload.github.com`
count as one host. A credential for those hosts can also be attached to a repository on `ghcr.io`. An attach that does not match is refused with `credential_host_mismatch`, and a credential whose
stored host cannot be read is refused with `credential_host_unreadable` until its token is stored again under a valid
host.

At sync time each request is decided on its own, by the one rule every repository type uses: the token travels only
over https, to the GitHub hosts for a repository on a GitHub host, to the repository's own host, port and project path
for a GitLab one, and to the repository's own host and port for a repository on any other host. A raw-URL template on a
different host is fetched without the token, so a repository on another host never sends its token to the GitHub
hosts. A repository on plain http never receives a token, and a credential cannot be attached to it. A redirect hop outside that scope drops the token, and a request that fails with 401, 403 or 404 without it
reports that the token was withheld from that host; any other status surfaces as its own error.

## Install-time placeholders versus runtime expressions

Blueprints use two separate syntaxes, and they must not be mixed.

| Syntax | Resolved by | When |
|---|---|---|
| `{{input.<name>}}` | The blueprint installer | At install time, on the server, once. Pure string substitution. |
| `${…}` | The [runtime expression engine](expressions.md) | At workflow execution time, on every run. |

The installer never invokes the expression engine. A bound value that itself contains an expression is substituted as
a literal string, and the expression engine evaluates it later during execution.

## Input schema

The input schema is published as `schemas/blueprints.schema.json`.

| Field | Required | Meaning |
|---|---|---|
| `name` | yes | Identifier referenced as `{{input.<name>}}`. Names must be unique within a blueprint. |
| `label` | yes | Form label |
| `description` | no | Helper text under the field |
| `required` | no | Defaults to `true` |
| `default` | no | Shown in the form. An input left unbound takes it, see [install processing order](#install-processing-order). |
| `selector` | yes | Typed selector |

The set of selectors is closed:

| Type | Config | Result |
|---|---|---|
| `device` | `deviceType?`, `capability?` | A logical-device id. The picker is filtered by both constraints. |
| `capability` | `deviceInputName` (must reference an earlier `device` input) | A capability key, scoped to that device. The form offers the device's canonical keys (a gang as `<root>.channels[n].isOn`), keeps a saved vendor key selected with a note that it is not one of the device's current capabilities, and the validator accepts both. The kinds it may take are derived from the node that consumes it, see below. |
| `room` | none | A room id |
| `number` | `min?`, `max?`, `step?`, `unit?` | A number. Bounds and step alignment are enforced on the server, with a floating-point epsilon, and not only in the form. |
| `time_range` | none | `{ start, end }`. Rejected when start is after end. |
| `boolean` | none | A boolean |

The allowed kinds of a `capability` input are not authored. The schema validator derives them from the node that
consumes the input's key in the blueprint's `definitionJson` and serialises them as `capabilityKinds`
(`RequiredCapabilityKinds`). A `SetDeviceState` node whose `CanonicalCapabilityKey` is `{{input.X}}` gives the one
kind of its `Kind`. A `SetProperty`, `GetProperty` or `WaitForProperty` node gives every kind that maps to its
`typeArguments` `T`, and an `AdjustProperty` node gives the kinds of `Number`:

| `T` | Kinds |
|---|---|
| `Boolean` | `Toggle` |
| `Number` | `Number` |
| `String` | `Enum`, `Text`, `OpenEnum` |
| `Collection<String>` | `TokenSet` |

For a property node, write the edge's `Target` mapping as a literal `{ "deviceId": "{{input.D}}", "key":
"{{input.K}}" }` together with the node's `typeArguments`, because a placeholder key alone gives no evidence of `T`.
The first consuming node wins, and an input that no node consumes stays unconstrained. At install, a bound capability
of any other kind is refused, and the error names the kinds the node requires.

A time window that wraps midnight must be two separate `time_range` inputs. The `helper` selector and the `visibleIf`
conditional-visibility field are reserved. Declaring either is a manifest error, and the entry is rejected at sync.

## Worked example: set a numeric property

This blueprint uses the `device`, `capability` and `number` selectors. The user picks a device, one of its numeric
capabilities and a value.

```json
{
  "id": "set-level",
  "schemaVersion": "1.0",
  "name": "Set a level",
  "version": "1.0.0",
  "description": "Set a numeric capability of a device to a chosen value.",
  "tags": [
    "general"
  ],
  "author": "<author>",
  "definitionJson": "{\"nodes\":[{\"id\":\"start\",\"blockTypeId\":\"WorkflowInput\",\"position\":{\"x\":160,\"y\":160},\"configuration\":{}},{\"id\":\"set-level\",\"blockTypeId\":\"SetProperty\",\"position\":{\"x\":400,\"y\":160},\"configuration\":{},\"typeArguments\":{\"T\":\"Number\"}}],\"edges\":[{\"id\":\"start->set-level\",\"sourceNodeId\":\"start\",\"targetNodeId\":\"set-level\",\"mappings\":{\"Target\":{\"type\":\"literal\",\"literalValue\":{\"deviceId\":\"{{input.device}}\",\"key\":\"{{input.property}}\"}},\"Value\":{\"type\":\"literal\",\"literalValue\":\"{{input.level}}\"}}}]}",
  "inputs": [
    {
      "name": "device",
      "label": "Device",
      "required": true,
      "selector": {
        "type": "device",
        "deviceType": "Light"
      }
    },
    {
      "name": "property",
      "label": "Property",
      "required": true,
      "selector": {
        "type": "capability",
        "deviceInputName": "device"
      }
    },
    {
      "name": "level",
      "label": "Level (%)",
      "required": false,
      "default": 60,
      "selector": {
        "type": "number",
        "min": 0,
        "max": 100,
        "step": 1,
        "unit": "%"
      }
    }
  ]
}
```

## Worked example: set a fan's power

This blueprint uses the `device` selector, constrained by capability and device type, and a `boolean` input with a
default.

```json
{
  "id": "set-fan-power",
  "schemaVersion": "1.0",
  "name": "Set fan power",
  "version": "1.0.0",
  "description": "Switch a fan on or off based on a boolean input.",
  "tags": [
    "general"
  ],
  "author": "<author>",
  "definitionJson": "{\"nodes\":[{\"id\":\"start\",\"blockTypeId\":\"WorkflowInput\",\"position\":{\"x\":160,\"y\":160},\"configuration\":{}},{\"id\":\"set-power\",\"blockTypeId\":\"SetProperty\",\"position\":{\"x\":400,\"y\":160},\"configuration\":{},\"typeArguments\":{\"T\":\"Boolean\"}}],\"edges\":[{\"id\":\"start->set-power\",\"sourceNodeId\":\"start\",\"targetNodeId\":\"set-power\",\"mappings\":{\"Target\":{\"type\":\"literal\",\"literalValue\":{\"deviceId\":\"{{input.device}}\",\"key\":\"fan.isOn\"}},\"Value\":{\"type\":\"literal\",\"literalValue\":\"{{input.on}}\"}}}]}",
  "inputs": [
    {
      "name": "device",
      "label": "Fan",
      "required": true,
      "selector": {
        "type": "device",
        "capability": "fan.isOn",
        "deviceType": "Fan"
      }
    },
    {
      "name": "on",
      "label": "Power on",
      "required": true,
      "default": true,
      "selector": {
        "type": "boolean"
      }
    }
  ]
}
```

## Install processing order

The installer makes two passes over the workflow JSON, in this order. First it remaps ids: every id-shaped string
outside the `inputs` subtree is replaced with a fresh id and the old-to-new map is recorded. Then it resolves
placeholders: every string value that matches a placeholder exactly is replaced with the bound value, written as its
native JSON type (string id, number, object for a time range, boolean).

| Rule | Consequence |
|---|---|
| The two passes never run in the other order, and the installer's own chosen ids are never remapped. | Either mistake destroys the installer's choices. |
| Substitution is one pass. | It does not recurse into a bound value that itself looks like a placeholder. |
| An unbound input takes its declared default. | The default is merged into the bindings before validation and substitution, with its native JSON type. An explicit value, including `false` or `0`, always wins. The merged values are stored on the installation, so update and repair render the same values. A default accepted at install therefore stays with the installation: a new version's default applies only to inputs that version adds or that have no stored value. A default must fit its selector, or the blueprint's schema is refused. |
| The installation row and its workflow commit in one transaction. | A failed installation insert leaves no orphan workflow. |
| Rollback, update and repair persist the re-rendered definition. | |
| Repair records the version it rendered. | The cache keeps only the latest content, so a repair always renders it, and the installation moves to that version. |
| The binding-error read-back uses the full entity-level validator. | A schema-only check confirms an id is well-formed but never notices that the device is gone. |
| An install is an import, not an edit. | It creates the workflow through the workflow import path, so a `***` or an `enc:` value in a template is left out, a name-rule value is protected for the new workflow (or left out when references are required), and a `ref:` the installing user may not bind is left out. `InstallBlueprintResponse` lists each as `droppedSecrets`, and the install dialog shows them. A rollback, update or repair is an edit by the user who runs it ([secrets and audit](../architecture/security/secrets-and-audit.md)): an entry it cannot keep refuses the whole action, and the `droppedSecrets` of `BlueprintRollbackResponse` is always empty. |
| Install, update, repair and rollback apply content through one gate. | The gate refuses a tampered entry, missing or unreadable content, a scripting node without the scripting permission, and a community-trust scripting node without approval. See below. |

A scripting node is a `CSharpScript` node or one whose block type the block registry marks privileged. The gate checks
the definition before and after the input bindings are substituted. The approval is the `approveScripts` flag that
every one of these actions takes. It applies to that one action, so each update, repair and rollback asks again, and
the dialogs show the install dialog's checkbox. A refusal answers `403` with the same body on every endpoint. A missing
approval also carries `errorCode` `script_approval_required` and the `scriptNodeIds` it needs. The details view scans
the stored template, so a script that only an input value brings in is not flagged there. The dialog learns of it from
the `403`, shows the checkbox with the named nodes and sends the action again with the approval.

## Installation lifecycle

| Status | Meaning |
|---|---|
| `Active` | Bindings resolve and the workflow is enabled. |
| `BindingError` | At least one binding no longer resolves. The workflow is disabled by detaching its triggers, and the page shows a banner with a Repair action. |
| `Disabled` | Administratively disabled. |

The maintenance step `blueprint-validation` re-validates every active installation daily and flips stale ones to `BindingError`. An
installation whose blueprint left the catalogue keeps its status, and update and repair answer `404` for it. A manual
endpoint runs the same pass on demand, rate-limited per user.

Update re-renders with the same bindings when the inputs schema is unchanged. A new required input returns `409`
listing the missing names, and the dialog reopens pre-filled. A removed input has its stale binding dropped and audited.
Repair does the same. Update, repair and rollback switch the workflow back on only when the binding error switched it
off. The re-validation pass records on the installation whether it did, and a workflow the user had switched off before
stays off.

A rollback rewrites the workflow of one installation from the copy of the chosen version that the install history
holds, with the input values stored on that installation. The workflow keeps its id and name, the installation moves to
that version, and changes made to the workflow by hand are overwritten. The request names the installation with
`installationId`. It may leave it out only while the caller has one installation of the blueprint; otherwise it answers
`409`. A version with no history row answers `404`, and a row whose stored copy is missing answers `400`. In each case
nothing changes. Versions are not pinned, so a later update or repair renders the latest version again.

When the chosen version requires a value the installation does not hold, or refuses a stored one, the rollback changes
nothing and answers `409` with `errorCode` `rollback_inputs_required` and the definitions of those inputs in
`inputsSchemaJson`, in the form of the detail endpoint's inputs schema. The dialog shows the input form for them and
sends the values again. Values sent in `inputBindings` are merged over the stored ones and saved with the installation.

When the re-render would replace a workflow that holds an unpublished draft, rollback, update and repair answer `409` with
`errorCode` `draft_discard_required` and change nothing. The dialog says the draft would be discarded and resends
with `discardDraft=true` once the user confirms. Published edits stay in the version history. The cache keeps one
version of a blueprint, so repair renders the latest and moves the installation to it. The dialog says so (from X to Y)
when the two differ.

## Withdrawn versions

A `yanked` entry of the index that owns a blueprint repository withdraws the version of the blueprint it names, or
every version when it names none. An entry that names a `repo` applies to the repository at that address; one without
applies only to repositories the index created, which the index then keeps. A blueprint of the same id from another
repository is not affected.

- A withdrawn version is never offered as an update.
- Installing it, or moving to it by hand with an update, a repair or a rollback, asks for confirmation in the browser.
  The server does not refuse it.
- An installed blueprint keeps working and is labelled Yanked.

Reeve keeps only the newest version of a blueprint and records no mark on a version: once the index entry names another
version, the earlier one is no longer labelled.

## API

Repository administration requires the `blueprints.repositories.manage` permission. Everything else requires
`blueprints.install`. A personal access token with a device filter cannot install, update, repair or roll back a
blueprint ([personal access tokens](../architecture/security/authorization.md#personal-access-tokens)).

| Method | Path | Notes |
|---|---|---|
| GET / POST | `/api/blueprints/repositories` | |
| PATCH / DELETE | `/api/blueprints/repositories/{id}` | Delete also removes the repository's marketplace install history and its snapshots. Installations from it stay, with their workflows, as installations whose blueprint left the catalogue. A resource index removes its repositories the same way when it is deleted or stops listing one. |
| POST | `/api/blueprints/repositories/{id}/sync` | Rate-limited per repository |
| GET | `/api/blueprints` and `/api/blueprints/{repoId}/{blueprintId}` | Detail includes the typed inputs schema |
| POST | `/api/blueprints/{repoId}/{blueprintId}/install-with-inputs` | Install with typed bindings. Answers `409` with `errorCode` `capability_switched_off` when the blueprint holds the C# script block and the deployment turned scripting off (a caller without the scripting permission gets `403` first). A privileged plugin block needs the permission and the approval but not the scripting switch, so the install dialog disables Install for the switch only when the template holds a `CSharpScript` node. |
| POST | `/api/blueprints/marketplace/{repoId}/{slug}/rollback` | Body: `version`, `installationId` and optionally `inputBindings`. See [installation lifecycle](#installation-lifecycle). Answers `409` with `errorCode` `rollback_inputs_required` when the version needs other input values, and with `draft_discard_required` over an unpublished draft unless `discardDraft=true`. |
| GET | `/api/blueprints/updates` | |
| GET | `/api/blueprint-installations` and `/{id}` | |
| POST | `/api/blueprint-installations/{id}/update`, `/repair`, `/validate-all` | `validate-all` is rate-limited per user. `update` and `repair` answer `409` with `errorCode` `capability_switched_off` for a blueprint that holds the C# script block while the deployment turned scripting off, and `409` with `errorCode` `draft_discard_required` over an unpublished draft unless `discardDraft=true`. |
| GET | `/api/blueprint-installations/{id}/binding-errors` | Names the offending input and the missing entity |
| DELETE | `/api/blueprints/installations/{installationId}` | Uninstall: removes the caller's provenance row and answers `204`. Another user's installation answers `404`. |
| DELETE | `/api/blueprints/installed/{repoId}/{slug}` | Uninstall by blueprint: removes the caller's provenance records that make the generated workflow undeletable and soft-deletes the caller's install rows. Other users' installations of the same blueprint stay. `deleteWorkflow=true` also deletes the generated workflow. A workflow the workflow delete guards refuse to delete stays and is listed in `retainedWorkflowIds`, while the installations are still removed. |

The marketplace surface is a browsable, filterable gallery with screenshots, per-blueprint version history and
rollback. It lives under `/api/blueprints/marketplace`, with list filters for search, category, repository and
recently-updated. The installed list (`GET /api/blueprints/installed`) shows the caller's own installations, one row
per repository and blueprint, whichever endpoint installed them. The caller's install history adds the install id, the
version and the prior-version count where it has rows. A row whose repository no longer lists its blueprint is marked
`leftCatalogue` (with `repositoryName` null once its repository is removed) and can still be uninstalled.

Version history and rollback work on the caller's own install history. Other users' installs of the same blueprint
are not shown and cannot be rolled back to. Install history rows are retained per user and blueprint up to a
configured count and soft-deleted beyond it. Soft-deleted rows stay visible in version history, are excluded from
install counts, and are exported so rollback history survives a restore. A catalogue update or repair that moves an
installation to a new version adds a history row for that version, with its content snapshot and input bindings, so
the installed list shows the new version and a rollback can return to the one before.

## Repository sync

A new installation gets the official blueprint repository and the official resource index once, when start-up creates
the built-in administrator (the index only while `Managed:Indexes` is absent). A later start never adds them again, so
a deleted official repository or index stays deleted. Add it back on its page. No widget repository is seeded.

Sync loads the repository into a staging table and swaps it in inside one transaction. The swap is decided only by an
explicit changed/unchanged flag and never by counting staged rows, because an empty but legitimate upstream and a
failed fetch look the same by row count.

An unresolvable upstream revision fails closed and leaves the live catalogue untouched. A parse failure, including a
manifest entry that is not valid or a blueprint id listed twice, leaves the catalogue byte-identical and records only
the error. A failure in one repository does not stop the others. A manual or index-triggered sync runs the same cycle
and also fetches a repository whose upstream revision cannot be resolved.

One sync of a repository runs at a time across the cluster. A sync asked for while another one runs waits for it, runs
again and finds nothing changed. A manual sync answers `202`, also when it failed or still runs after ten minutes; the
repository row shows how it ended. The maintenance step `catalogue` syncs every enabled repository six hours after its
last success, and a failed one after 5, 10, 20 minutes and so on, up to six hours.

| Option | Default | Meaning |
|---|---|---|
| `Blueprints:MaxManifestSizeBytes` | `2097152` | Largest accepted manifest |
| `Blueprints:Marketplace:KeepLastVersions` | `5` | Install history rows kept per user and blueprint |
| `Blueprints:Marketplace:MarketplacePageSize` | `30` | Gallery page size |
| `Blueprints:Marketplace:RecentUpdatesDays` | `30` | Window of the recently-updated filter |

## Trust and audit

A checksum mismatch marks the cache entry tampered. It stays listed for diagnostics and cannot be installed, updated
or repaired. A community-trust blueprint that contains a scripting node needs explicit approval at install, update,
repair and rollback. A trusted one (`Verified` in the API) does not.

Every add, remove, update and install writes an audit entry, and a sync writes one only when it fails. Entries carry
the blueprint id and version and, for a binding error, the offending input name, never user-supplied free text. The
events are `blueprint.installation.created`, `blueprint.installation.updated`, `blueprint.installation.repaired`,
`blueprint.installation.binding-error-detected`, `blueprint.schema.rejected`, `blueprint.installed`,
`blueprint.uninstalled` and `blueprint.rolled_back`. Browsing the marketplace writes no row.

## Troubleshooting

| Symptom | Cause and fix |
|---|---|
| An installed blueprint's workflow contains literal placeholder text | An optional input without a default was left unbound. Bind it, or give the input a default. |
| An installation flips to a binding error | A bound device or room no longer resolves. Repair rebinds and re-renders. |
| An update is refused listing missing inputs | The new version added a required input. The dialog reopens pre-filled. |
| A blueprint cannot be installed and is marked tampered | The fetched file did not match its checksum. |
| Deleting a blueprint-installed workflow returns a conflict | Its installation record still references it. Uninstall first, from the installed list. |
| An install or update fails while fetching the snapshot | Nothing is recorded: a failed snapshot fetch never stores an empty `{}` snapshot. Retry once the repository is reachable. |
