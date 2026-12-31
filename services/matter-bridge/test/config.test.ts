import { describe, expect, it } from "vitest";

import { instanceIdFromGatewayUrl, loadConfig, type SecretFileWaiter } from "../src/config.js";
import { mkdtempSync, rmSync, writeFileSync } from "node:fs";
import { tmpdir } from "node:os";
import { join } from "node:path";

const BRIDGE_GUID = "a1b2c3d4-0003-4e5f-8a9b-000000000003";
const gatewayUrl = `ws://backend:8080/ws/workloads/${BRIDGE_GUID}`;

describe("instanceIdFromGatewayUrl", () => {
  it("extracts the trailing {instanceId} path segment", () => {
    expect(instanceIdFromGatewayUrl(gatewayUrl)).toBe(BRIDGE_GUID);
  });

  it("tolerates a trailing slash and a query string", () => {
    expect(instanceIdFromGatewayUrl(`wss://x/ws/workloads/${BRIDGE_GUID}/?x=1`)).toBe(BRIDGE_GUID);
  });

  it("URL-decodes the segment", () => {
    expect(instanceIdFromGatewayUrl("wss://x/ws/workloads/a%20b")).toBe("a b");
  });

  it("throws on a URL with no instance segment", () => {
    expect(() => instanceIdFromGatewayUrl("wss://x/")).toThrow(/no \{instanceId\} path segment/);
  });

  it("throws on a non-URL", () => {
    expect(() => instanceIdFromGatewayUrl("not a url")).toThrow(/not a valid URL/);
  });
});

describe("loadConfig — WS-session identity is the gateway URL segment (token↔instance binding)", () => {
  it("loads the workload token from a mounted file and removes one terminal newline", () => {
    const dir = mkdtempSync(join(tmpdir(), "matter-token-"));
    const path = join(dir, "token");
    writeFileSync(path, "rwt_file\r\n");
    try {
      const cfg = loadConfig({
        REEVE_GATEWAY_URL: "wss://x/ws/workloads/matter-bridge-1",
        REEVE_WORKLOAD_TOKEN_FILE: path,
      });
      expect(cfg.gatewayToken).toBe("rwt_file");
    } finally {
      rmSync(dir, { recursive: true, force: true });
    }
  });

  it("loads the DAC key from a mounted file, taking the file value as the configured source", () => {
    const dir = mkdtempSync(join(tmpdir(), "matter-dac-"));
    const path = join(dir, "dac-key");
    writeFileSync(path, "file-key\n");
    try {
      const cfg = loadConfig({
        REEVE_GATEWAY_URL: gatewayUrl,
        REEVE_WORKLOAD_TOKEN: "rwt_test",
        MATTER_DAC_KEY_FILE: path,
      });
      expect(cfg.dacKey).toBe("file-key");
    } finally {
      rmSync(dir, { recursive: true, force: true });
    }
  });

  it("waits for a missing DAC key file and does not expose its path when the wait expires", () => {
    let now = 0;
    let reads = 0;
    const waiter: SecretFileWaiter = {
      readFile: () => {
        reads += 1;
        if (reads > 400) throw new Error("fake clock stopped advancing");
        const error = new Error("ENOENT") as NodeJS.ErrnoException;
        error.code = "ENOENT";
        throw error;
      },
      now: () => now,
      wait: (milliseconds) => { now += milliseconds; },
    };
    let message = "";
    try {
      loadConfig({
        REEVE_GATEWAY_URL: gatewayUrl,
        REEVE_WORKLOAD_TOKEN: "rwt_test",
        MATTER_DAC_KEY_FILE: "/missing/matter-dac-key",
      }, waiter);
    } catch (error) {
      message = error instanceof Error ? error.message : String(error);
    }
    expect(message).toMatch(/MATTER_DAC_KEY_FILE could not be read/);
    expect(message).not.toContain("/missing/matter-dac-key");
    expect(now).toBeGreaterThan(0);
    expect(reads).toBeLessThanOrEqual(400);
  });

  it("waits for the workload-token file and reads it when it appears", () => {
    let now = 0;
    let reads = 0;
    const waiter: SecretFileWaiter = {
      readFile: () => {
        reads += 1;
        if (reads === 1) {
          const error = new Error("ENOENT") as NodeJS.ErrnoException;
          error.code = "ENOENT";
          throw error;
        }
        return "rwt_delayed";
      },
      now: () => now,
      wait: (milliseconds) => { now += milliseconds; },
    };
    const config = loadConfig({
      REEVE_GATEWAY_URL: gatewayUrl,
      REEVE_WORKLOAD_TOKEN_FILE: "/late/token",
    }, waiter);
    expect(config.gatewayToken).toBe("rwt_delayed");
    expect(reads).toBe(2);
    expect(now).toBeGreaterThan(0);
  });

  it("rejects setting both DAC key sources", () => {
    expect(() => loadConfig({
      REEVE_GATEWAY_URL: gatewayUrl,
      REEVE_WORKLOAD_TOKEN: "rwt_test",
      MATTER_DAC_KEY: "direct-key",
      MATTER_DAC_KEY_FILE: "/unused",
    })).toThrow(/MATTER_DAC_KEY and MATTER_DAC_KEY_FILE cannot both be set/);
  });

  it("derives instanceId from REEVE_GATEWAY_URL, not a label env", () => {
    const cfg = loadConfig({ REEVE_GATEWAY_URL: gatewayUrl, REEVE_WORKLOAD_TOKEN: "rwt_test" });
    expect(cfg.instanceId).toBe(BRIDGE_GUID);
  });

  it("reports REEVE_APP_VERSION, and an empty version when it is unset", () => {
    const base = { REEVE_GATEWAY_URL: gatewayUrl, REEVE_WORKLOAD_TOKEN: "rwt_test" };
    expect(loadConfig({ ...base, REEVE_APP_VERSION: "1.0.0" }).appVersion).toBe("1.0.0");
    expect(loadConfig(base).appVersion).toBe("");
  });
});

describe("loadConfig — REEVE_BACKEND_URL (the media ticket's fetch origin)", () => {
  const base = {
    REEVE_GATEWAY_URL: "ws://backend.svc:8080/ws/workloads/1f7a9c3e-5b62-4d08-9e14-6a0b8d2c4f51",
    REEVE_WORKLOAD_TOKEN: "rwt_test",
  };

  it("is optional — the bridge has never made an HTTP call and must still boot without it", () => {
    const config = loadConfig({ ...base });
    expect(config.backendUrl).toBeUndefined();
  });

  it("is carried through when set", () => {
    const config = loadConfig({ ...base, REEVE_BACKEND_URL: "http://reeve-backend.reeve.svc:8080" });
    expect(config.backendUrl).toBe("http://reeve-backend.reeve.svc:8080");
  });

  it("drops a trailing slash so callers can concatenate a path without doubling it", () => {
    const config = loadConfig({ ...base, REEVE_BACKEND_URL: "http://reeve-backend.reeve.svc:8080///" });
    expect(config.backendUrl).toBe("http://reeve-backend.reeve.svc:8080");
  });

  it("rejects a value that is not a URL, at BOOT rather than at first use", () => {
    expect(() => loadConfig({ ...base, REEVE_BACKEND_URL: "not a url" })).toThrow(/REEVE_BACKEND_URL/);
  });

  it("rejects a non-http(s) scheme", () => {
    expect(() => loadConfig({ ...base, REEVE_BACKEND_URL: "ws://backend.svc:8080" })).toThrow(
      /REEVE_BACKEND_URL/,
    );
  });

  it("treats whitespace as unset rather than as a URL", () => {
    expect(loadConfig({ ...base, REEVE_BACKEND_URL: "   " }).backendUrl).toBeUndefined();
  });
});

describe("loadConfig — MATTER_BRIDGE_MEDIA_PORT", () => {
  const base = {
    REEVE_GATEWAY_URL: "ws://backend.svc:8080/ws/workloads/1f7a9c3e-5b62-4d08-9e14-6a0b8d2c4f51",
    REEVE_WORKLOAD_TOKEN: "rwt_test",
  };

  it("defaults to a port next to the operational one, not to an ephemeral pick", () => {
    expect(loadConfig({ ...base }).mediaPort).toBe(5541);
  });

  it("is overridable, because it is the one setting that can collide on a busy node", () => {
    expect(loadConfig({ ...base, MATTER_BRIDGE_MEDIA_PORT: "6541" }).mediaPort).toBe(6541);
  });

  it("does not silently accept a non-numeric value", () => {
    expect(() => loadConfig({ ...base, MATTER_BRIDGE_MEDIA_PORT: "not-a-port" })).toThrow(
      /MATTER_BRIDGE_MEDIA_PORT/,
    );
  });
});

describe("loadConfig — MATTER_BRIDGE_VENDOR_ID and MATTER_BRIDGE_PRODUCT_ID", () => {
  it("takes the hexadecimal numbers the application hands to the container", () => {
    const cfg = loadConfig({
      REEVE_GATEWAY_URL: gatewayUrl,
      REEVE_WORKLOAD_TOKEN: "rwt_test",
      MATTER_BRIDGE_VENDOR_ID: "0xFFF2",
      MATTER_BRIDGE_PRODUCT_ID: "0x8005",
    });

    expect(cfg.vendorId).toBe(0xfff2);
    expect(cfg.productId).toBe(0x8005);
  });
});
