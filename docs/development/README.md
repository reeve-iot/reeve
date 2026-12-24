# Development

How to build, test and extend Reeve. If you want it to speak to one more device or service, write a plugin: it lives in
your own repository and you release it when you like. If you want to change Reeve itself, start with
[getting started](getting-started.md). What the product does is in [reference](../reference/README.md), and the rules a
change must keep are in [architecture](../architecture/README.md).

## Working in this repository

| Page | Covers |
|---|---|
| [getting-started.md](getting-started.md) | Prerequisites, repository shape, build, test, conventions and the pull request flow |
| [backend-projects.md](backend-projects.md) | The backend assemblies, what each owns and what it may reference, and database migrations |
| [frontend.md](frontend.md) | The web application's architecture, UX product rules, data layer and behaviour rules |
| [design-tokens.md](design-tokens.md) | Colour roles, spacing, radii, elevation and widths, and how a screen names them |
| [mobile.md](mobile.md) | The Android companion's projects, build, tests, platform details and behaviour rules |
| [e2e-testing.md](e2e-testing.md) | The test tiers and testing rules, the end-to-end suite, the visual harness and the failure suite |
| [image-builds.md](image-builds.md) | How the backend, plugin pool, frontend, Matter bridge and media plane images are built, and how a release publishes them |

## Writing a plugin

| Page | Covers |
|---|---|
| [plugin-contribution-kit.md](plugin-contribution-kit.md) | Your first plugin, from a template to a published release |
| [plugin-authoring.md](plugin-authoring.md) | The full guide: the manifest, permissions, devices, flows, automation blocks, native plugins and testing |
| [json-source-generation.md](json-source-generation.md) | Source-generated JSON metadata for stored values and session-plane payloads |
| [client-value-flows.md](client-value-flows.md) | Plugin-supplied values that a client displays or edits |
| [flow-end-hook.md](flow-end-hook.md) | What a plugin hears when a configuration flow ends |

Distribution, signing and installation of plugins are in [plugin distribution](../reference/plugin-distribution.md)
and [plugin installs](../reference/plugin-installs.md).
