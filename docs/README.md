# Reeve documentation

**Setting Reeve up at home? Read the [guide](guide/what-is-reeve.md).** The other pages are the technical documentation, for
administrators and developers.

Reeve is a self-hosted home-automation platform: a .NET backend, a React web app and an Android app built with .NET MAUI.
Integrations are plugins, written in .NET, Python or a compiled language such as Rust or C. They are trusted code, they
run in a pool apart from the backend, and the operator can require them to be signed. These pages describe the code in
this repository.

## Where to start

| You want to | Read |
|---|---|
| Set it up and use it at home | [What is Reeve?](guide/what-is-reeve.md), [Install with Docker](guide/install-docker.md), [First steps](guide/first-steps.md) |
| Come from Home Assistant | [Coming from Home Assistant](guide/coming-from-home-assistant.md) |
| See what Reeve offers | [Why Reeve](guide/why-reeve.md), [What Reeve does](reference/requirements.md) |
| Install and run it | [Requirements](operations/requirements.md), [Deployment](operations/deployment.md) |
| Configure or upgrade a running install | [Configuration](operations/configuration.md), [Helm chart settings](operations/helm-values.md), [Upgrading](operations/upgrading.md) |
| Fix something that is not working | [Troubleshooting](operations/troubleshooting.md), [Questions and fixes](faq.md) |
| Understand how it is built | [Architecture](architecture/README.md) |
| Build, test or change the code | [Getting started](development/getting-started.md) |
| Run or understand a sidecar | Matter bridge: [how it works](reference/matter-bridge.md), [running it](operations/matter-bridge.md). Matter controller: [how it works](reference/matter-controller.md). Camera media plane: [how it works](reference/media-plane.md), [running it](operations/media-plane.md) |
| Write a plugin | [Your first plugin in 15 minutes](development/plugin-contribution-kit.md), [Plugin authoring guide](development/plugin-authoring.md) |

## The tree

- [guide/](guide/what-is-reeve.md): installing and using Reeve at home.
- [architecture/](architecture/README.md): how the system is put together, the constraints every change keeps,
  and [security](architecture/security/authentication.md) (authentication, authorization, plugin trust,
  network egress, secrets and audit, security boundaries).
- [operations/](operations/README.md): requirements, deployment, configuration, upgrading, backup and restore,
  secrets, observability, running more than one replica, the Matter bridge, the camera media plane and
  troubleshooting.
- [reference/](reference/README.md): what each feature does and the rules it follows, for users, operators and
  plugin authors, including the sidecars: the Matter bridge, the Matter controller and the camera media plane.
- [development/](development/README.md): working on the code: the backend projects, the frontend, mobile, tests,
  image builds and writing a plugin. The plugin SDK, its tool and test kit are documented in [the SDK repository](https://github.com/reeve-iot/reeve-sdk/blob/main/docs/README.md).
- [faq.md](faq.md): common questions, and what to do about a specific error.
- [assets/](assets/): images the pages above use.

The [changelog](../CHANGELOG.md) lists what changed in each release.
