# CLAUDE.md

This file guides Claude Code and contributors working in this repository. [README.md](README.md) introduces the
project, [CONTRIBUTING.md](CONTRIBUTING.md) covers setup, tests, commits, pull requests and releases, and
[docs/development/](docs/development/README.md) holds the contributor guides.

## What this repository is

The Reeve platform: a .NET 11 backend, a React single-page application, a .NET MAUI Android companion and the plugin
host. Plugins, shared blueprints, shared widgets and the plugin index live in their own repositories. Nothing here
references them, and they compile against the published SDK packages. A cross-repository problem is fixed by
releasing a package or raising a minimum version, never by pointing at a sibling checkout.

## Build and test

```bash
dotnet build Reeve.slnx
dotnet test Reeve.slnx --filter "FullyQualifiedName!~IntegrationTests"
```

The integration projects need Docker. The frontend (`frontend/`), the mobile app and the local stack have their own
commands in [getting started](docs/development/getting-started.md). Run what your change can reach rather than every
suite. CI runs each job when a path it depends on changes; a job that starts reading files from a new place needs that
place added to the `changes` job in `.github/workflows/ci.yml`.

## Rules to read before changing code

[docs/architecture/constraints.md](docs/architecture/constraints.md) holds the hard rules: layering, what a plugin may
reference, how a contract may grow without breaking older plugins, migrations, raw SQL, and upgrades: a release with a
migration needs every replica stopped, and a change of a message between replicas stays additive. Where existing code contradicts a constraint,
the code is the defect; do not copy it.

Read the guide for the area you change: [backend projects](docs/development/backend-projects.md) (including
migrations), [frontend](docs/development/frontend.md), [mobile](docs/development/mobile.md),
[e2e testing](docs/development/e2e-testing.md).

Generated files are never edited by hand. After a change to the C# contracts, regenerate the frontend mirrors with
`dotnet run --project backend/contracts-codegen -- generate` and commit them with the change.

## Engineering principles

Refuse rare cases instead of building mechanisms for them. The code does not have to survive every misuse: whoever
sets out to break an installation will manage it, and what matters is that the damage is noticed early and named in
plain words. Before adding a fallback, recovery path, retry, second check, compatibility shim or tolerant reader, ask
how often the case really occurs. If it is extremely rare, or only hand-crafted input reaches it, detect it, refuse it
with a clear error that says what the operator can do, and document the refusal. Stopping is a valid outcome; the
system does not have to recover from everything. When the choice is between a cheap detection with a refusal and heavy
machinery or a hopeful rescue, choose the refusal.

Source code carries no comments. Do not add any, including the explanatory comments a generated change tends to
carry: names, types and tests carry the meaning, and the documentation carries what code cannot show.
[CONTRIBUTING.md](CONTRIBUTING.md#comments) lists the few exceptions.

When review finds a serious defect, fix its cause and every other place that relies on the same assumption, not only
the line that showed it. When a plan disagrees with the code, the code wins.

Never claim a build or a test passed without the output that shows it. If you could not run something, say so.

## Tests

A test proves behaviour, never a value: assert what the code does, not that a constant holds its literal or that a
file contains a line. Never write a test that reads source or project files and matches a pattern. No fixed sleeps and
no wall-clock assertions; use fake time or an awaited signal. Integration tests use real dependencies in containers,
never SQLite or an in-memory database. The test stack and the remaining rules are in
[CONTRIBUTING.md](CONTRIBUTING.md) and [e2e testing](docs/development/e2e-testing.md).

## Documentation

Update the documentation a change affects in the same pull request. Describe the system as it is now, without
history. Use no internal hostnames, private addresses, home paths or credentials, in docs or anywhere else in a diff.
Do not commit plans, task lists, notes or scratch files.

## Pull requests

Open a pull request against `main` when the branch is finished and its tests pass. Use Conventional Commits
([CONTRIBUTING.md](CONTRIBUTING.md#commits)) and push follow-up commits rather than force-pushing during review. Leave
the Claude Code session link out of pull request descriptions, comments and reviews, and end a description written by
Claude with:

`🤖 Generated with [Claude Code](https://claude.com/claude-code)`
