# When to choose Reeve

## Purpose

This page describes where Reeve fits and where it does not. Reeve goes deep on architecture, access control and operations, and this page helps you decide whether that matches your deployment.

---

## Scope

Reeve goes deep, not wide. It invests in architecture, access control and operations (typed workflows, RBAC, OIDC, audit, Kubernetes-native deployment) rather than integration count. It ships a focused plugin set (Zigbee2MQTT, ESPHome, BLE, Home Assistant MQTT Discovery, the Matter bridge and the virtual-device harness), not thousands of integrations.

If breadth of device support is your most important need, Reeve may not be the right tool.

---

## Reeve fits when

1. **You have real device counts.** Reeve uses TimescaleDB hypertables, indexed queries and horizontal replication, so it is built for large device counts.

2. **Multiple people need different access.** Reeve ships a fine-grained permission-based RBAC model with per-user / per-device overrides and time-windowed (per-device scheduled) access. Not just "admin" and "guest".

3. **You already run an identity provider.** OIDC federation with dynamic multi-provider configuration (Keycloak, Authentik, Auth0, Microsoft Entra), plus local PBKDF2, scoped personal access tokens, TOTP, and WebAuthn.

4. **You want automations you can read, test, and reproduce.** A node-based, typed visual workflow engine with Try/Catch error handling, version diff, an expression language, persistent helpers, and per-workflow concurrency modes — not opaque config you are afraid to touch.

5. **You need an audit trail.** Every state change, automation, and admin action is logged with retention and CSV export.

6. **You deploy like production.** Kubernetes-native: a Helm chart, multi-replica backend, Redis SignalR backplane, advisory-lock leader election, OpenTelemetry metrics and traces, pre-built Grafana dashboards, GitOps-friendly.

7. **You want integrated energy/utility tracking.** Real-time consumption with advanced tariff modelling (formulas, scheduled coefficients, fixed vs variable cost split) for electricity, gas, water, sewage, and heat.

---

## Reeve is *not* for you if

1. **You run a single box and want the simplest possible setup.** Reeve expects more resources and is designed for multi-machine and Kubernetes topologies.

2. **Raw integration breadth is your number-one criterion.** Reeve ships a curated plugin set; if you need a specific device working tomorrow and would rather not write or wait for a plugin, a breadth-first platform is the better choice.

3. **You prefer a YAML-only configuration model with no UI.** Reeve is UI-first with visual, typed workflows.

---

## What Reeve is

A full-stack, self-hosted IoT platform: a **.NET 11** backend on Clean Architecture, a **React 19** SPA, and a **.NET
MAUI** Android companion app. **TimescaleDB** (PostgreSQL + time-series) and **Redis**; MQTT integrations use a broker
the operator runs. Integrations are plugins: native .NET plugins (trusted code that runs in a pool process) or sandboxed
WebAssembly modules. MIT-licensed.

---

## Migration

There is **no automated importer** from other platforms — data models differ too much to map cleanly. Migrating means a manual rebuild:

1. Rediscover or re-add your devices using Reeve plugins.
2. Rebuild automations in the Reeve workflow editor.
3. Recreate dashboards using the Reeve dashboard builder.
4. Re-configure plugin instances (Zigbee2MQTT, ESPHome, etc.).

If you have hundreds of existing automations, the effort is significant. Start with a parallel Reeve instance and move devices incrementally.

---

## Definitions

- **Reeve**: this project. Backup, certificate management and database replication are left to the infrastructure.
- **Plugin**: an extension in Reeve (e.g. the Zigbee2MQTT plugin, the notifications plugin).
- **Adapter**: a separate microservice that communicates with the backend over the workload session plane (e.g. the Bluetooth adapter) — used for hardware-bound integrations and deployment topology.

---

## Links

- **Architecture overview**: [Architecture overview](../architecture/README.md)
- **Kubernetes deployment**: [Deployment](../operations/deployment.md) and the Helm chart in `deploy/helm/reeve/`
- **Backup strategy**: [Backup and restore](../operations/backup-and-restore.md)
