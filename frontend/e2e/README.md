# E2E Tests

These Playwright tests target the real Reeve backend plus the local Virtual Devices app and containerized infrastructure. The E2E compose stack includes TimescaleDB, Mosquitto, Redis, Mailhog, Jaeger, the virtual-devices app, and the backend.

## Prerequisites

Run the backing services and applications:

```bash
deploy/e2e/up.sh
cd frontend && npm run e2e:install
```

**Use `deploy/e2e/up.sh`, not a bare `docker compose -f deploy/docker-compose.e2e.yml up`.** The stack
needs a device source built first, and the script does that before bringing the stack up. Skip it and
everything looks healthy while `GET /api/plugins/types` returns `[]`, so the 38 spec files that call
`ensureVirtualDevicesPlugin()` all die in Arrange without reaching a single assertion.

The `virtual-devices` container is only the simulator: it holds devices but does not register them with the
backend. A device source on the backend side has to discover them. The shipped `virtual-devices` plugin does not do
that in this stack, because its devices arrive over an adapter session whose token exists only when a workload
orchestrator deployed the simulator, and a plain docker-compose stack has no orchestrator. The tier therefore pins
the 0.1.x line of the same plugin, which talks to the simulator over HTTP (`BaseUrl`, `ApiKey`), and fetches it from
the registry. `deploy/e2e/README.md` describes what that arrangement does not cover.

For local source runs without compose, the backend needs a plugin that provides the virtual devices in
`Plugins:Directory`. There is no bundled plugin DLL to point at.

The bootstrap admin password rotates between runs on this persistent stack, so a login that "should"
work fails. `POST http://127.0.0.1:5000/api/test/reset` restores it to the configured initial password
before a run.

Default endpoints:

```text
E2E_APP_BASE_URL=http://127.0.0.1:5173
E2E_API_BASE_URL=http://127.0.0.1:5000
E2E_VIRTUAL_DEVICES_BASE_URL=http://127.0.0.1:5179
```

Credentials:

```text
E2E_ADMIN_USERNAME=admin
E2E_ADMIN_PASSWORD=<configured admin password>
```

If the bootstrap admin still requires a first password change, run that manually once or run against an HTTPS backend and set:

```text
E2E_BOOTSTRAP_NEW_PASSWORD=<new admin password>
```

## Running Tests

```bash
cd frontend

# All tests
npm run e2e

# MVP critical path only (@smoke tests, faster feedback)
npm run e2e:smoke

# Specs whose behaviour depends on the number of pool or backend replicas (run on the Kubernetes job)
npm run e2e -- --grep @replicas

# Interactive UI debugger
npm run e2e:ui

# Step-through debugging
npm run e2e:debug

# Single spec file
npm run e2e -- auth.spec.ts

# Single test
npm run e2e -- --grep "Toggle light"
```

## Test Coverage Matrix

| Feature | Test File | Tests | Spec Count | Status |
|---------|-----------|-------|-----------|--------|
| **Authentication** | `auth.spec.ts` | Login, RBAC (3 roles), lockout, token refresh | 5 | ✅ Complete |
| **Device Management** | `devices.spec.ts` | List, filter, search, real-time updates, RBAC, editing | 7 | ✅ Complete |
| **Automations** | `automations.spec.ts` | Creation, execution, logging, triggers | 8 | ✅ Complete |
| **Dashboards** | `dashboards.spec.ts` | Widgets, layouts, scene activation, personal/shared | 6 | ✅ Complete |
| **Scenes** | `scenes.spec.ts` | Capture current state, manual scenes, activation, delete | 4 | ✅ Complete |
| **Geofences** | `geofences.spec.ts` | Map page create/delete, enter/exit automation trigger execution | 4 | ✅ Complete |
| **Notifications** | `notifications.spec.ts` | FCM config, Mailhog email send-test, webhook send-test, workflow block, triggered notification automation | 5 | ✅ Complete |
| **Plugins** | `plugins.spec.ts` | HA MQTT Discovery, Zigbee2MQTT, instance toggles/configuration | 5 | ✅ Complete |
| **Mobile (PWA)** | `mobile-companion.spec.ts` | Manifest installability metadata, mobile viewport, favorites, navigation drawer | 4 | ✅ Complete |
| **Observability** | `observability.spec.ts` | Health checks, metrics, ProblemDetails trace IDs, Jaeger request spans | 7 | ✅ Complete |
| **Infrastructure** | `infrastructure.spec.ts` | Database migrations, CORS, health | 3 | ✅ Complete |
| **Blueprints** | `blueprints.spec.ts` | Sync/list, install, approval flow, update detection, no-uninstall provenance guard | 5 | ✅ Complete |
| | | **Total** | **60+** | **12/12 MVP Complete** |

### Legend
- ✅ **Complete**: executable E2E coverage with no feature-placeholder skips.
- Environment-guarded skips are allowed only for missing required runtime inputs such as `E2E_ADMIN_PASSWORD`.

## Environment Variables

Configure before running tests:

```bash
# Application URLs (defaults shown)
E2E_APP_BASE_URL=http://127.0.0.1:5173
E2E_API_BASE_URL=http://127.0.0.1:5000
# The simulator is an orchestrator-deployed workload with no container DNS name; this is the host
# port it publishes. A CONTAINERISED runner (CI) must use the docker host's own address, not loopback.
E2E_VIRTUAL_DEVICES_BASE_URL=http://127.0.0.1:5179

# Credentials
E2E_ADMIN_USERNAME=admin
E2E_ADMIN_PASSWORD=admin123!

# Optional
E2E_RUN_ID=local                              # Test data suffix
E2E_BOOTSTRAP_NEW_PASSWORD=newpass!           # Bootstrap password change flow
E2E_MQTT_URL=mqtt://127.0.0.1:1885            # MQTT broker for Playwright publishers
E2E_MQTT_USERNAME=reeve                       # generated by the e2e broker at startup
E2E_MQTT_PASSWORD=reeve
E2E_MQTT_HOST_FOR_BACKEND=mosquitto           # Broker hostname from backend container
E2E_MQTT_PORT_FOR_BACKEND=1883
E2E_JAEGER_BASE_URL=http://127.0.0.1:16686
E2E_BLUEPRINT_SERVER_HOST=host.docker.internal
```

## Test Infrastructure Setup

### Using Docker Compose (Recommended)

```bash
# Start test infrastructure
cd deploy
docker compose -f docker-compose.e2e.yml up -d

# Verify services are ready
docker compose -f docker-compose.e2e.yml ps

# View logs
docker compose -f docker-compose.e2e.yml logs -f timescaledb
```

### Manual Setup

If running services manually, ensure:
- **TimescaleDB**: `127.0.0.1:5434` (user: reeve, pass: reeve, db: reeve_e2e)
- **Mosquitto**: `127.0.0.1:1885` (user: reeve, pass: reeve)
- **Redis**: `127.0.0.1:6381`
- **Jaeger**: query UI/API at `127.0.0.1:16686`, OTLP HTTP at `127.0.0.1:4318`

## Debugging Failed Tests

### View Playwright Report

```bash
npm run e2e
# Then open the report
npx playwright show-report
```

### Run with Inspector

```bash
npm run e2e:debug
# Playwright Inspector opens with step-through debugging
```

### Check Logs

```bash
# Backend logs
docker logs reeve-backend-e2e

# MQTT logs
docker logs reeve-e2e-mosquitto

# Database connection
psql -h 127.0.0.1 -U reeve -d reeve_e2e
```

## For More Information

See [E2E Testing Guide](../../docs/development/e2e-testing.md) for comprehensive documentation.
