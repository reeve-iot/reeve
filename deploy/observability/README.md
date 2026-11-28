# Observability assets

Grafana dashboards and Prometheus alert rules for Reeve.

| Path | Contents |
|---|---|
| `grafana/dashboards/reeve-overview.json` | The overview dashboard |
| `grafana/dashboards/reeve-utility.json` | The automations and activity dashboard |
| `grafana/dashboards/reeve-cluster.json` | The cluster dashboard: membership, change-log convergence, ownership and mutexes, the replica bus |
| `prometheus/alerts.yml` | Prometheus alert rules. The `reeve` group covers every installation and the `reeve-cluster` group the cluster library's series |

The dashboards work with Grafana 10.0 and newer. They expect a Prometheus datasource, and the cluster dashboard tells
replicas apart by the scrape target's `instance` label. Check the rules with:

```bash
promtool check rules deploy/observability/prometheus/alerts.yml
```

For importing the dashboards, loading the alert rules, the Kubernetes ServiceMonitor, local setup and troubleshooting,
see [Observability](../../docs/operations/observability.md).
