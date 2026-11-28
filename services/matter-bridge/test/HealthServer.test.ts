import { afterEach, describe, expect, it } from "vitest";

import {
  computeLiveStatus,
  computeReadyStatus,
  HealthServer,
  type HealthStatusProvider,
} from "../src/health/HealthServer.js";

describe("computeReadyStatus (readiness gate)", () => {
  it("is 200/ok only when the gateway session is connected AND the node has started", () => {
    expect(computeReadyStatus({ sessionConnected: true, nodeStarted: true })).toEqual({
      httpStatus: 200,
      reason: "ok",
    });
  });

  it("is 503/session-disconnected while the gateway session is not connected (checked first)", () => {
    expect(computeReadyStatus({ sessionConnected: false, nodeStarted: false })).toEqual({
      httpStatus: 503,
      reason: "session-disconnected",
    });
    expect(computeReadyStatus({ sessionConnected: false, nodeStarted: true })).toEqual({
      httpStatus: 503,
      reason: "session-disconnected",
    });
  });

  it("is 503/node-not-started when the session is up but the matter.js node has not started yet", () => {
    expect(computeReadyStatus({ sessionConnected: true, nodeStarted: false })).toEqual({
      httpStatus: 503,
      reason: "node-not-started",
    });
  });
});

describe("computeLiveStatus (liveness)", () => {
  it("is always 200/ok — liveness must not depend on the gateway session or the node (no CrashLoop during boot)", () => {
    expect(computeLiveStatus()).toEqual({ httpStatus: 200, reason: "ok" });
  });
});

describe("HealthServer HTTP wiring", () => {
  let server: HealthServer | undefined;

  const provider = (overrides: Partial<HealthStatusProvider> = {}): HealthStatusProvider => ({
    sessionConnected: () => false,
    nodeStarted: () => false,
    fabricCount: () => 0,
    bridgedEndpointCount: () => 0,
    devicesWithoutEndpointsCount: () => 0,
    ...overrides,
  });

  afterEach(async () => {
    await server?.stop();
    server = undefined;
  });

  const reasonOf = async (res: Response): Promise<string> => {
    const body = (await res.json()) as { reason?: unknown };
    return String(body.reason);
  };

  it("routes /healthz, /readyz and /metrics and reflects live readiness", async () => {
    let session = false;
    let started = false;
    const port = 18080;
    server = new HealthServer(
      provider({
        sessionConnected: () => session,
        nodeStarted: () => started,
        fabricCount: () => 2,
        bridgedEndpointCount: () => 7,
        devicesWithoutEndpointsCount: () => 3,
      }),
      port,
    );
    await server.start();
    const base = `http://127.0.0.1:${port}`;

    const live = await fetch(`${base}/healthz`);
    expect(live.status).toBe(200);

    const notReady = await fetch(`${base}/readyz`);
    expect(notReady.status).toBe(503);
    expect(await reasonOf(notReady)).toBe("session-disconnected");

    session = true;
    const stillNotReady = await fetch(`${base}/readyz`);
    expect(stillNotReady.status).toBe(503);
    expect(await reasonOf(stillNotReady)).toBe("node-not-started");

    started = true;
    const ready = await fetch(`${base}/readyz`);
    expect(ready.status).toBe(200);
    expect(await reasonOf(ready)).toBe("ok");

    const metrics = await fetch(`${base}/metrics`);
    expect(metrics.status).toBe(200);
    const body = await metrics.text();
    expect(body).toContain("matter_bridge_ready 1");
    expect(body).toContain("matter_bridge_session_connected 1");
    expect(body).toContain("matter_bridge_node_started 1");
    expect(body).toContain("matter_bridge_fabrics 2");
    expect(body).toContain("matter_bridge_bridged_endpoints 7");
    expect(body).toContain("matter_bridge_devices_without_endpoints 3");

    const missing = await fetch(`${base}/nope`);
    expect(missing.status).toBe(404);
  });

  it("stop() is idempotent and releases the port", async () => {
    const port = 18081;
    const srv = new HealthServer(provider(), port);
    await srv.start();
    await srv.stop();
    await srv.stop();

    server = new HealthServer(provider(), port);
    await server.start();
    const res = await fetch(`http://127.0.0.1:${port}/healthz`);
    expect(res.status).toBe(200);
  });
});
