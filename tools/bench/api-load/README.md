# API load: k6 script

`scenario.js` is the [k6](https://k6.io) load script for measuring the latency and memory of the backend API on one
installation. Every run executes it unchanged, so runs on different builds or settings are comparable.

One k6 run covers three load phases, back to back:

| Scenario | Starts at | Load |
|---|---|---|
| `read20` | 0 | 20 req/s for one phase over the read mix |
| `read50` | 1 phase | 50 req/s for one phase over the read mix |
| `command` | 2 phases | 5 req/s for one phase: canonical on/off commands to the perf switch, alternating |
| `commandReads` | 2 phases | 2 req/s for one phase: `GET` of the perf switch |

A phase is 10 minutes unless `PHASE_MINUTES` says otherwise (the short format uses 3).

The read mix rotates evenly over `GET /api/home`, `GET /api/devices`, `GET /api/devices/{id}` (five fixed
devices in turn), the last 24 h of history of one sensor, a 7-day `POST /api/analytics/chart` of one temperature
property, `GET /api/dashboards/personal` and `GET /api/automations`. Each request carries a `name` tag, so the
summary reports latency per request and per scenario.

The device ids are inputs, because they belong to the installation the comparison runs on. The perf switch is a
virtual-devices switch in no room and used by no automation; it is the only device that receives commands.

## Running it

k6 runs inside the cluster and targets the backend Service directly, so ingress and TLS stay out of the
measurement. It needs these environment variables:

- `BASE_URL`: the backend Service, for example `http://<backend-service>.<namespace>.svc`
- `REEVE_PAT`: a personal access token with read access to devices, dashboards, analytics and automations, and
  control of the perf switch
- `PERF_SWITCH_ID`: the perf switch
- `FIXED_DEVICE_IDS`: five comma-separated device ids that the read mix fetches in turn
- `HISTORY_DEVICE_ID`: the sensor whose history the read mix fetches. `HISTORY_METRIC` names the property
  (default `sensor.temperature`)
- `CHART_DEVICE_ID`: the device of the analytics chart. `CHART_METRIC` names the property (default
  `sensor.temperature`)
- `PHASE_MINUTES` (optional): the length of one phase, default 10

Every run of one comparison uses the same values.

```
k6 run --quiet scenario.js
```

The run stops early when more than 1 % of requests fail, evaluated after its first minute. The full summary is
printed as JSON between `===K6-SUMMARY-BEGIN===` and `===K6-SUMMARY-END===` on standard output.
