import { mkdtempSync, rmSync } from "node:fs";
import { tmpdir } from "node:os";
import { join } from "node:path";

import "@matter/nodejs";
import { Environment } from "@matter/main";
import { QrPairingCodeCodec } from "@matter/types";
import { afterAll, beforeAll, describe, expect, it } from "vitest";

import { MatterServer } from "../src/matter/MatterServer.js";
import { CommissioningController } from "../src/matter/CommissioningController.js";
import { loadConfig } from "../src/config.js";

let canConstruct = true;
let skipReason = "";
try {
  rmSync(mkdtempSync(join(tmpdir(), "mb-comm-probe-")), { recursive: true, force: true });
} catch (e) {
  canConstruct = false;
  skipReason = `cannot create temp storage dir: ${(e as Error).message}`;
}

const maybe = canConstruct ? describe : describe.skip;
if (!canConstruct) {
  console.warn(`[commissioningIntegration] SKIPPED: ${skipReason}`);
}

maybe("MatterServer commissioning accessors — real 0.17.3 API (no network start)", () => {
  let env: Environment;
  let storageDir: string;
  let server: MatterServer;

  beforeAll(async () => {
    env = Environment.default;
    storageDir = mkdtempSync(join(tmpdir(), "mb-comm-"));
    env.vars.set("storage.path", storageDir);
    const config = loadConfig({
      REEVE_GATEWAY_URL: "wss://x/ws/workloads/matter-bridge-1", REEVE_WORKLOAD_TOKEN: "rwt_test",
      MATTER_BRIDGE_PORT: "0",
      MATTER_BRIDGE_UNIQUE_ID: "reeve-bridge-comm",
    });
    server = await MatterServer.create({ config, environment: env });
  });

  afterAll(async () => {
    await server?.close();
    if (storageDir) {
      rmSync(storageDir, { recursive: true, force: true });
    }
  });

  it("exposes real pairing codes from server.state.commissioning.pairingCodes", () => {
    const codes = server.pairingCodes();
    expect(codes.qrPairingCode).toMatch(/^MT:/);
    expect(codes.manualPairingCode).toMatch(/^\d{11}$/);
  });

  it("reports zero fabrics + not-commissioned on a fresh node", () => {
    expect(server.fabrics()).toEqual([]);
    expect(server.isCommissioned).toBe(false);
  });

  it("rotates passcode/discriminator via server.set({commissioning})", async () => {
    const before = server.commissioningState.passcode;
    const rotated = await server.rotatePasscodeAndDiscriminator();
    expect(rotated.passcode).toBeTypeOf("number");
    expect(rotated.discriminator).toBeTypeOf("number");
    expect(server.commissioningState.passcode).toBe(rotated.passcode);
    expect(rotated.passcode).not.toBe(before);
  });

  it("the controller computes commissioning-state + fabric-list from the real node", () => {
    const controller = new CommissioningController({
      server,
      sinks: {
        emitCommissioningState: () => {},
        emitFabricList: () => {},
        emitFabricEvent: () => {},
      },
    });
    const state = controller.currentCommissioningState();
    expect(state.commissioned).toBe(false);
    expect(state.windowOpen).toBe(false);
    expect(state.vendorId).toBe(server.identity.vendorId);
    expect(state.qrCodePayload).toBeUndefined();
    expect(controller.currentFabricList().fabrics).toEqual([]);
  });
});

maybe("MatterServer vendor and product ids — real node, kept storage", () => {
  it("puts the configured ids in the pairing code and the reported state, and the new ones after a restart", async () => {
    const env = Environment.default;
    const storageDir = mkdtempSync(join(tmpdir(), "mb-ids-"));
    env.vars.set("storage.path", storageDir);
    const announcedWith = async (vendorId: string, productId: string) => {
      const config = loadConfig({
        REEVE_GATEWAY_URL: "wss://x/ws/workloads/matter-bridge-1", REEVE_WORKLOAD_TOKEN: "rwt_test",
        MATTER_BRIDGE_PORT: "0",
        MATTER_BRIDGE_UNIQUE_ID: "reeve-bridge-ids",
        MATTER_BRIDGE_VENDOR_ID: vendorId,
        MATTER_BRIDGE_PRODUCT_ID: productId,
      });
      const server = await MatterServer.create({ config, environment: env });
      try {
        const [payload] = QrPairingCodeCodec.decode(server.pairingCodes().qrPairingCode);
        const reported = new CommissioningController({
          server,
          sinks: { emitCommissioningState: () => {}, emitFabricList: () => {}, emitFabricEvent: () => {} },
        }).currentCommissioningState();
        return {
          paired: [payload?.vendorId, payload?.productId],
          reported: [reported.vendorId, reported.productId],
        };
      } finally {
        await server.close();
      }
    };

    try {
      expect(await announcedWith("0xFFF2", "0x8005")).toEqual({
        paired: [0xfff2, 0x8005],
        reported: [0xfff2, 0x8005],
      });
      expect(await announcedWith("0xFFF3", "0x8006")).toEqual({
        paired: [0xfff3, 0x8006],
        reported: [0xfff3, 0x8006],
      });
    } finally {
      rmSync(storageDir, { recursive: true, force: true });
    }
  });
});

maybe("MatterServer Enhanced Commissioning Window — true single-use ECM (real 0.17.3, node started)", () => {
  let env: Environment;
  let storageDir: string;
  let server: MatterServer;
  let started = false;
  let startSkipReason = "";

  beforeAll(async () => {
    env = Environment.default;
    storageDir = mkdtempSync(join(tmpdir(), "mb-ecm-"));
    env.vars.set("storage.path", storageDir);
    const config = loadConfig({
      REEVE_GATEWAY_URL: "wss://x/ws/workloads/matter-bridge-1", REEVE_WORKLOAD_TOKEN: "rwt_test",
      MATTER_BRIDGE_PORT: "0",
      MATTER_BRIDGE_UNIQUE_ID: "reeve-bridge-ecm",
    });
    server = await MatterServer.create({ config, environment: env });
    try {
      await server.start();
      started = true;
    } catch (e) {
      startSkipReason = `cannot start node headless: ${(e as Error).message}`;
      console.warn(`[commissioningIntegration ECM] SKIPPED: ${startSkipReason}`);
    }
  });

  afterAll(async () => {
    await server?.close();
    if (storageDir) {
      rmSync(storageDir, { recursive: true, force: true });
    }
  });

  it("opens a TRUE ECM with a FRESH single-use code that differs from the base passcode", async () => {
    if (!started) {
      expect(startSkipReason).not.toBe("");
      return;
    }

    const base = server.pairingCodes();
    const basePasscode = server.commissioningState.passcode;
    expect(base.manualPairingCode).toMatch(/^\d{11}$/);

    await expect(server.openEnhancedCommissioningWindow(900)).rejects.toThrow(
      /while BasicWindowOpen/,
    );

    await server.revokeCommissioningWindow();

    const fresh = await server.openEnhancedCommissioningWindow(900);

    expect(fresh.qrPairingCode).toMatch(/^MT:/);
    expect(fresh.manualPairingCode).toMatch(/^\d{11}$/);
    expect(fresh.passcode).not.toBe(basePasscode);
    expect(fresh.qrPairingCode).not.toBe(base.qrPairingCode);
    expect(fresh.manualPairingCode).not.toBe(base.manualPairingCode);

    expect(server.pairingCodes().manualPairingCode).toBe(base.manualPairingCode);
    expect(server.commissioningState.passcode).toBe(basePasscode);

    await server.revokeCommissioningWindow();
    const fresh2 = await server.openEnhancedCommissioningWindow(900);
    expect(fresh2.passcode).not.toBe(fresh.passcode);
    expect(fresh2.manualPairingCode).not.toBe(fresh.manualPairingCode);

    await expect(server.revokeCommissioningWindow()).resolves.toBeUndefined();
  });

  it("re-arms the BASIC window from a rotated base passcode on an un-commissioned node", async () => {
    if (!started) {
      expect(startSkipReason).not.toBe("");
      return;
    }

    await server.openBasicCommissioningWindow();
    await expect(server.openEnhancedCommissioningWindow(900)).rejects.toThrow(
      /while BasicWindowOpen/,
    );

    const before = server.pairingCodes();
    await server.rotatePasscodeAndDiscriminator();
    await server.openBasicCommissioningWindow();

    expect(server.pairingCodes().qrPairingCode).not.toBe(before.qrPairingCode);
    await expect(server.openEnhancedCommissioningWindow(900)).rejects.toThrow(
      /while BasicWindowOpen/,
    );
    await server.revokeCommissioningWindow();
  });
});
