import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";

import {
  CommissioningController,
  type CommissioningPublishSinks,
} from "../src/matter/CommissioningController.js";
import type { MatterServer } from "../src/matter/MatterServer.js";
import type { ExposedFabricInformationLike } from "../src/matter/MatterServer.js";
import { CredentialDurabilityGuard } from "../src/matter/DurableStorage.js";
import type {
  MatterBridgeCommissioningState,
  MatterBridgeFabricEvent,
  MatterBridgeFabricList,
} from "../src/protocol/index.js";

type LifecycleHandlers = Parameters<MatterServer["onLifecycle"]>[0];

class FakeMatterServer {
  fabricsList: ExposedFabricInformationLike[] = [];
  codes = { qrPairingCode: "MT:BASE", manualPairingCode: "11111111111" };
  isCommissioned = false;
  identity = { vendorId: 0xfff1, productId: 0x8000 };

  openWindowCalls: number[] = [];
  freshCodesIssued: Array<{ qrPairingCode: string; manualPairingCode: string }> = [];
  #freshCounter = 0;
  revokeCalls = 0;
  removeFabricCalls: number[] = [];
  rotateCalls = 0;
  basicWindowCalls = 0;
  callLog: string[] = [];
  duringBasicWindow: (() => void) | undefined;

  #lifecycle: LifecycleHandlers = {};
  #fabricHandler: ((i: number, a: "added" | "deleted" | "updated") => void) | undefined;

  onLifecycle(handlers: LifecycleHandlers): () => void {
    this.#lifecycle = handlers;
    return () => {
      this.#lifecycle = {};
    };
  }
  onFabricsChanged(handler: (i: number, a: "added" | "deleted" | "updated") => void): () => void {
    this.#fabricHandler = handler;
    return () => {
      this.#fabricHandler = undefined;
    };
  }
  fabrics(): ExposedFabricInformationLike[] {
    return this.fabricsList;
  }
  pairingCodes(): { manualPairingCode: string; qrPairingCode: string } {
    return this.codes;
  }
  async openEnhancedCommissioningWindow(seconds: number): Promise<{
    passcode: number;
    discriminator: number;
    qrPairingCode: string;
    manualPairingCode: string;
  }> {
    this.openWindowCalls.push(seconds);
    this.#freshCounter += 1;
    const n = this.#freshCounter;
    const fresh = {
      passcode: 10_000_000 + n,
      discriminator: 1000 + n,
      qrPairingCode: `MT:FRESH${n}`,
      manualPairingCode: String(20_000_000_000 + n),
    };
    this.freshCodesIssued.push({
      qrPairingCode: fresh.qrPairingCode,
      manualPairingCode: fresh.manualPairingCode,
    });
    return fresh;
  }
  async revokeCommissioningWindow(): Promise<void> {
    this.revokeCalls++;
  }
  async removeFabric(fabricIndex: number): Promise<number> {
    this.removeFabricCalls.push(fabricIndex);
    return 0;
  }
  async openBasicCommissioningWindow(): Promise<void> {
    this.basicWindowCalls++;
    this.callLog.push("arm");
    this.duringBasicWindow?.();
  }
  async rotatePasscodeAndDiscriminator(): Promise<{ passcode: number; discriminator: number }> {
    this.rotateCalls++;
    this.callLog.push("rotate");
    this.codes = {
      qrPairingCode: `MT:ROTATED${this.rotateCalls}`,
      manualPairingCode: String(22_222_222_220 + this.rotateCalls),
    };
    return { passcode: 1, discriminator: 2 };
  }

  fire(event: "online" | "commissioned" | "decommissioned"): void {
    this.#lifecycle[event]?.();
  }
  fireFabricsChanged(fabricIndex: number, action: "added" | "deleted" | "updated"): void {
    this.#fabricHandler?.(fabricIndex, action);
  }
}

function makeSinks(): {
  sinks: CommissioningPublishSinks;
  states: MatterBridgeCommissioningState[];
  lists: MatterBridgeFabricList[];
  events: MatterBridgeFabricEvent[];
} {
  const states: MatterBridgeCommissioningState[] = [];
  const lists: MatterBridgeFabricList[] = [];
  const events: MatterBridgeFabricEvent[] = [];
  return {
    states,
    lists,
    events,
    sinks: {
      emitCommissioningState: (s) => states.push(s),
      emitFabricList: (l) => lists.push(l),
      emitFabricEvent: (e) => events.push(e),
    },
  };
}

function makeController(server: FakeMatterServer, sinks: CommissioningPublishSinks, durability?: CredentialDurabilityGuard) {
  return new CommissioningController({
    server: server as unknown as MatterServer,
    sinks,
    windowSeconds: 900,
    ...(durability !== undefined ? { durability } : {}),
  });
}

const flush = () => new Promise<void>((r) => setTimeout(r, 0));

describe("CommissioningController — open pairing window", () => {
  beforeEach(() => vi.useRealTimers());
  afterEach(() => vi.useRealTimers());

  it("on an UN-commissioned node surfaces the node's BASE first-pairing code (no ECM), returns it + an expiry, and republishes state", async () => {
    const server = new FakeMatterServer();
    const { sinks, states } = makeSinks();
    const controller = makeController(server, sinks);

    const result = await controller.openPairingWindow();
    expect(server.openWindowCalls).toEqual([]);
    expect(result.qrPairingCode).toBe(server.codes.qrPairingCode);
    expect(result.manualPairingCode).toBe(server.codes.manualPairingCode);
    expect(result.expiresAt.getTime()).toBeGreaterThan(Date.now());

    const last = states.at(-1)!;
    expect(last.windowOpen).toBe(true);
    expect(last.qrCodePayload).toBe(server.codes.qrPairingCode);
    expect(last.windowKind).toBe("initial");
  });

  it("on a COMMISSIONED node mints a NEW fresh single-use ECM code each time a window is re-opened (revoking the prior one)", async () => {
    const server = new FakeMatterServer();
    server.isCommissioned = true;
    const { sinks } = makeSinks();
    const controller = makeController(server, sinks);

    const first = await controller.openPairingWindow();
    const second = await controller.openPairingWindow();
    expect(server.revokeCalls).toBe(1);
    expect(second.qrPairingCode).not.toBe(first.qrPairingCode);
    expect(second.manualPairingCode).not.toBe(first.manualPairingCode);
    expect(server.freshCodesIssued.map((c) => c.qrPairingCode)).toEqual(["MT:FRESH1", "MT:FRESH2"]);
  });

  it("labels the window 'enhanced' with a FRESH ECM code when the node is already commissioned (pair another ecosystem)", async () => {
    const server = new FakeMatterServer();
    server.isCommissioned = true;
    const { sinks } = makeSinks();
    const controller = makeController(server, sinks);
    const result = await controller.openPairingWindow();
    expect(server.openWindowCalls).toEqual([900]);
    expect(result.qrPairingCode).toBe("MT:FRESH1");
    expect(result.qrPairingCode).not.toBe(server.codes.qrPairingCode);
    expect(controller.currentCommissioningState().windowKind).toBe("enhanced");
  });

  it("AUTO-CLOSES the window on a successful add (commissioned) — codes drop from state", async () => {
    const server = new FakeMatterServer();
    const { sinks } = makeSinks();
    const controller = makeController(server, sinks);
    controller.attach();
    await controller.openPairingWindow();
    expect(controller.isWindowOpen).toBe(true);

    server.isCommissioned = true;
    server.fire("commissioned");
    await flush();

    expect(controller.isWindowOpen).toBe(false);
    const state = controller.currentCommissioningState();
    expect(state.windowOpen).toBe(false);
    expect(state.qrCodePayload).toBeUndefined();
    controller.dispose();
  });

  it("AUTO-CLOSES the ECM window on timeout, dropping the fresh code (revoke called → single-use)", async () => {
    vi.useFakeTimers();
    const server = new FakeMatterServer();
    server.isCommissioned = true;
    const { sinks } = makeSinks();
    const controller = makeController(server, sinks);
    await controller.openPairingWindow(5);
    expect(controller.isWindowOpen).toBe(true);
    await vi.advanceTimersByTimeAsync(5000);
    expect(controller.isWindowOpen).toBe(false);
    expect(server.revokeCalls).toBe(1);
    controller.dispose();
  });
});

describe("CommissioningController — rotate", () => {
  it("on an UN-commissioned node with a window open, publishes NEW base codes, re-arms the window with them and restarts its expiry", async () => {
    vi.useFakeTimers();
    try {
      const server = new FakeMatterServer();
      const { sinks, states } = makeSinks();
      const controller = makeController(server, sinks);
      await controller.openPairingWindow();
      const opened = states.at(-1)!;
      const armedBefore = server.basicWindowCalls;

      await vi.advanceTimersByTimeAsync(60_000);
      await controller.rotateCodes();

      const rotated = states.at(-1)!;
      expect(rotated.windowOpen).toBe(true);
      expect(rotated.qrCodePayload).toBe("MT:ROTATED1");
      expect(rotated.qrCodePayload).not.toBe(opened.qrCodePayload);
      expect(rotated.manualPairingCode).not.toBe(opened.manualPairingCode);
      expect(rotated.windowKind).toBe("initial");
      expect(new Date(rotated.windowExpiresAtUtc!).getTime()).toBe(
        new Date(opened.windowExpiresAtUtc!).getTime() + 60_000,
      );
      expect(server.basicWindowCalls).toBeGreaterThan(armedBefore);
    } finally {
      vi.useRealTimers();
    }
  });

  it("stores the rotated base codes durably before re-arming the window with them", async () => {
    const server = new FakeMatterServer();
    const guard = new CredentialDurabilityGuard("/tmp/whatever", async () => {
      server.callLog.push("flush");
    });
    const { sinks } = makeSinks();
    const controller = makeController(server, sinks, guard);
    await controller.openPairingWindow();
    server.callLog.length = 0;

    await controller.rotateCodes();

    expect(server.callLog).toEqual(["rotate", "flush", "arm"]);
  });

  it("opens an enhanced window, not a basic one, when a first pairing completes while the window is re-armed", async () => {
    const server = new FakeMatterServer();
    const { sinks } = makeSinks();
    const controller = makeController(server, sinks);
    controller.attach();
    server.duringBasicWindow = () => {
      server.duringBasicWindow = undefined;
      server.isCommissioned = true;
      server.fire("commissioned");
    };

    const result = await controller.openPairingWindow();

    expect(result.qrPairingCode).toBe("MT:FRESH1");
    expect(controller.currentCommissioningState().windowKind).toBe("enhanced");
    controller.dispose();
  });

  it("opens nothing when a first pairing completes while rotate stores the new base codes", async () => {
    const server = new FakeMatterServer();
    let paired = false;
    const guard = new CredentialDurabilityGuard("/tmp/whatever", async () => {
      if (paired) return;
      paired = true;
      server.isCommissioned = true;
      server.fire("commissioned");
    });
    const { sinks } = makeSinks();
    const controller = makeController(server, sinks, guard);
    controller.attach();
    await controller.openPairingWindow();

    await controller.rotateCodes();

    expect(controller.currentCommissioningState().windowOpen).toBe(false);
    expect(server.freshCodesIssued).toEqual([]);
    controller.dispose();
  });

  it("on a COMMISSIONED node with a window open, publishes a NEW enhanced code and drops the old one", async () => {
    const server = new FakeMatterServer();
    server.isCommissioned = true;
    const { sinks, states } = makeSinks();
    const controller = makeController(server, sinks);
    await controller.openPairingWindow();
    const opened = states.at(-1)!;

    await controller.rotateCodes();

    const rotated = states.at(-1)!;
    expect(rotated.windowOpen).toBe(true);
    expect(rotated.windowKind).toBe("enhanced");
    expect(rotated.qrCodePayload).not.toBe(opened.qrCodePayload);
    expect(rotated.manualPairingCode).not.toBe(opened.manualPairingCode);
    expect(server.revokeCalls).toBe(1);
  });

  it("never publishes the old code again between the rotate request and the new code", async () => {
    const server = new FakeMatterServer();
    server.isCommissioned = true;
    const { sinks, states } = makeSinks();
    const controller = makeController(server, sinks);
    await controller.openPairingWindow();
    const opened = states.at(-1)!;
    const seen = states.length;

    await controller.rotateCodes();

    const published = states.slice(seen);
    expect(published.length).toBeGreaterThan(0);
    expect(published.every((s) => s.qrCodePayload !== opened.qrCodePayload)).toBe(true);
  });

  it("with no window open, publishes a closed state and mints nothing", async () => {
    const server = new FakeMatterServer();
    server.isCommissioned = true;
    const { sinks, states } = makeSinks();
    const controller = makeController(server, sinks);

    await controller.rotateCodes();

    const state = states.at(-1)!;
    expect(state.windowOpen).toBe(false);
    expect(state.qrCodePayload).toBeUndefined();
    expect(server.freshCodesIssued).toEqual([]);
    expect(server.rotateCalls).toBe(0);
  });

  it("re-opening on an UN-commissioned node re-arms the basic window instead of leaving it revoked", async () => {
    const server = new FakeMatterServer();
    const { sinks } = makeSinks();
    const controller = makeController(server, sinks);
    await controller.openPairingWindow();
    await controller.openPairingWindow();

    expect(server.basicWindowCalls).toBeGreaterThanOrEqual(2);
  });
});

describe("CommissioningController — fabric management", () => {
  it("removeFabric calls through + republishes the list", async () => {
    const server = new FakeMatterServer();
    server.fabricsList = [{ fabricIndex: 1, rootVendorId: 0x1349, nodeId: 1n }];
    const { sinks, lists } = makeSinks();
    const controller = makeController(server, sinks);

    const status = await controller.removeFabric(1);
    expect(status).toBe(0);
    expect(server.removeFabricCalls).toEqual([1]);
    expect(lists.at(-1)!.fabrics).toBeDefined();
  });

  it("ROTATES the codes on decommission BEFORE republishing", async () => {
    const server = new FakeMatterServer();
    const { sinks, states } = makeSinks();
    const controller = makeController(server, sinks);
    controller.attach();

    server.fire("decommissioned");
    await flush();

    expect(server.rotateCalls).toBe(1);
    expect(states.length).toBeGreaterThan(0);
    controller.dispose();
  });

  it("emits an 'added' fabric/event + list on fabricsChanged(added)", async () => {
    const server = new FakeMatterServer();
    const { sinks, events, lists } = makeSinks();
    const controller = makeController(server, sinks);
    controller.attach();

    server.fabricsList = [{ fabricIndex: 1, rootVendorId: 0x6006, nodeId: 5n }];
    server.fireFabricsChanged(1, "added");
    await flush();

    expect(events.map((e) => e.change)).toContain("added");
    expect(events.at(-1)!.fabric.label).toBe("Google");
    expect(lists.at(-1)!.fabrics.map((f) => f.fabricIndex)).toContain(1);
    controller.dispose();
  });

  it("emits a 'removed' fabric/event on fabricsChanged(deleted) using the prior descriptor", async () => {
    const server = new FakeMatterServer();
    server.fabricsList = [{ fabricIndex: 1, rootVendorId: 0x1349, nodeId: 5n }];
    const { sinks, events } = makeSinks();
    const controller = makeController(server, sinks);
    controller.attach();

    server.fabricsList = [];
    server.fireFabricsChanged(1, "deleted");
    await flush();

    const removed = events.find((e) => e.change === "removed");
    expect(removed).toBeDefined();
    expect(removed!.fabric).toMatchObject({ fabricIndex: 1, label: "Apple" });
    controller.dispose();
  });
});

describe("CommissioningController — durability flush on credential transitions", () => {
  it("flushes the durability guard after removeFabric", async () => {
    const server = new FakeMatterServer();
    const sync = vi.fn(async () => {});
    const guard = new CredentialDurabilityGuard("/tmp/whatever", sync);
    const { sinks } = makeSinks();
    const controller = makeController(server, sinks, guard);
    await controller.removeFabric(1);
    expect(sync).toHaveBeenCalled();
  });

  it("flushes the durability guard on commissioned (NOC persisted)", async () => {
    const server = new FakeMatterServer();
    const sync = vi.fn(async () => {});
    const guard = new CredentialDurabilityGuard("/tmp/whatever", sync);
    const { sinks } = makeSinks();
    const controller = makeController(server, sinks, guard);
    controller.attach();
    server.fire("commissioned");
    await flush();
    expect(sync).toHaveBeenCalled();
    controller.dispose();
  });
});
