import { ValidationDatatypeMismatchError, ValidationOutOfBoundsError } from "@matter/types";
import { describe, expect, it, vi } from "vitest";

import { CommandTranslator } from "../src/bridge/CommandTranslator.js";
import { CommandTimeoutError } from "../src/bridge/CommandSink.js";
import { FakeCommandSink } from "./fakes.js";

const DEVICE_ID = "aaaa1111-2222-3333-4444-555566667777";

function makeTranslator(sink: FakeCommandSink): CommandTranslator {
  return new CommandTranslator({
    logicalDeviceId: DEVICE_ID,
    deviceType: "Light",
    sink,
    fabricIndex: 1,
  });
}

describe("CommandTranslator — optimistic publish", () => {
  it("publishes a canonical command with correlationId, fabricIndex, and the assignment", () => {
    const sink = new FakeCommandSink();
    const t = makeTranslator(sink);
    t.publishOptimistic([{ key: "light.brightness", kind: "Number", numberValue: 50 }]);

    expect(sink.published).toHaveLength(1);
    const cmd = sink.published[0]!;
    expect(cmd.logicalDeviceId).toBe(DEVICE_ID);
    expect(cmd.fabricIndex).toBe(1);
    expect(cmd.correlationId).toMatch(/[0-9a-f-]{36}/);
    expect(cmd.request.deviceType).toBe("Light");
    expect(cmd.request.values).toEqual([{ key: "light.brightness", kind: "Number", numberValue: 50 }]);
  });

  it("does not publish an empty assignment list", () => {
    const sink = new FakeCommandSink();
    makeTranslator(sink).publishOptimistic([]);
    expect(sink.published).toHaveLength(0);
  });
});

describe("CommandTranslator — await-accept + rollback", () => {
  it("resolves true when the backend accepts", async () => {
    const sink = new FakeCommandSink();
    sink.nextResponse = { success: true };
    const accepted = await makeTranslator(sink).publishAndAwait([
      { key: "light.isOn", kind: "Toggle", boolValue: true },
    ]);
    expect(accepted).toBe(true);
    expect(sink.awaited).toHaveLength(1);
  });

  it("resolves false when the backend rejects (success:false)", async () => {
    const sink = new FakeCommandSink();
    sink.nextResponse = { success: false, status: "Rejected" };
    const accepted = await makeTranslator(sink).publishAndAwait([
      { key: "light.isOn", kind: "Toggle", boolValue: true },
    ]);
    expect(accepted).toBe(false);
  });

  it("re-derives accept from a raw status in the accepted set when success is falsy", async () => {
    const sink = new FakeCommandSink();
    sink.nextResponse = { success: false, status: "Queued" };
    const accepted = await makeTranslator(sink).publishAndAwait([
      { key: "light.isOn", kind: "Toggle", boolValue: true },
    ]);
    expect(accepted).toBe(true);
  });

  it("REJECTS with CommandTimeoutError on the timeout (so a Behavior override can roll back)", async () => {
    const sink = new FakeCommandSink();
    sink.nextResponse = "timeout";
    await expect(
      makeTranslator(sink).publishAndAwait([{ key: "light.isOn", kind: "Toggle", boolValue: true }]),
    ).rejects.toBeInstanceOf(CommandTimeoutError);
  });
});

describe("CommandTranslator — echo suppression", () => {
  it("suppresses a $Changed for a value Direction A just applied (one-shot)", () => {
    const t = makeTranslator(new FakeCommandSink());
    const fakeEndpoint = { set: async () => {} } as unknown as import("@matter/main").Endpoint;
    void t.applyState(fakeEndpoint, { levelControl: { currentLevel: 200 } }, [
      { clusterId: "levelControl", attributeName: "currentLevel", value: 200 },
    ]);
    expect(t.isEcho("levelControl", "currentLevel", 200)).toBe(true);
    expect(t.isEcho("levelControl", "currentLevel", 200)).toBe(false);
  });

  it("does not suppress a genuine controller change to a different value", () => {
    const t = makeTranslator(new FakeCommandSink());
    const fakeEndpoint = { set: async () => {} } as unknown as import("@matter/main").Endpoint;
    void t.applyState(fakeEndpoint, {}, [
      { clusterId: "onOff", attributeName: "onOff", value: true },
    ]);
    expect(t.isEcho("onOff", "onOff", false)).toBe(false);
    expect(t.isEcho("onOff", "onOff", true)).toBe(true);
  });
});

describe("CommandTranslator — applyProjection (FIX 2a: set + applied in one return)", () => {
  it("bounds repeated cluster and empty-frame reports when failures have distinct messages", async () => {
    const warn = vi.spyOn(console, "warn").mockImplementation(() => {});
    const error = vi.spyOn(console, "error").mockImplementation(() => {});
    const translator = makeTranslator(new FakeCommandSink());
    let errorNumber = 0;
    const endpoint = { set: async () => { throw new Error(`failure-${errorNumber++}`); } } as unknown as import("@matter/main").Endpoint;
    try {
      for (let i = 0; i < 1_000; i++) {
        await translator.applyProjection(endpoint, { set: { onOff: { onOff: true } }, applied: [] });
      }
      expect(warn.mock.calls.length).toBeLessThan(20);
      expect(error.mock.calls.length).toBeLessThan(20);
    } finally {
      warn.mockRestore();
      error.mockRestore();
    }
  });

  it("tells matter.js failure classes apart, although every one of them reports the name Error", async () => {
    const warn = vi.spyOn(console, "warn").mockImplementation(() => {});
    const error = vi.spyOn(console, "error").mockImplementation(() => {});
    const translator = makeTranslator(new FakeCommandSink());
    let failure: Error = new ValidationOutOfBoundsError("too big", "level");
    expect(failure.name).toBe(new ValidationDatatypeMismatchError("wrong type", "level").name);
    const endpoint = { set: async () => { throw failure; } } as unknown as import("@matter/main").Endpoint;
    try {
      const frame = { set: { onOff: { onOff: true } }, applied: [] };
      await translator.applyProjection(endpoint, frame);
      await translator.applyProjection(endpoint, frame);
      await translator.applyProjection(endpoint, frame);
      failure = new ValidationDatatypeMismatchError("wrong type", "level");
      await translator.applyProjection(endpoint, frame);
      expect(warn.mock.calls.map(([, detail]) => (detail as { occurrences: number }).occurrences)).toEqual([1, 2, 1]);
    } finally {
      warn.mockRestore();
      error.mockRestore();
    }
  });

  it("a non-Error throw is reported under its own kind", async () => {
    const warn = vi.spyOn(console, "warn").mockImplementation(() => {});
    const error = vi.spyOn(console, "error").mockImplementation(() => {});
    const translator = makeTranslator(new FakeCommandSink());
    let failure: unknown = new ValidationOutOfBoundsError("too big", "level");
    const endpoint = { set: async () => { throw failure; } } as unknown as import("@matter/main").Endpoint;
    try {
      const frame = { set: { onOff: { onOff: true } }, applied: [] };
      await translator.applyProjection(endpoint, frame);
      failure = "plain string";
      await translator.applyProjection(endpoint, frame);
      expect(warn.mock.calls.map(([, detail]) => (detail as { occurrences: number }).occurrences)).toEqual([1, 1]);
    } finally {
      warn.mockRestore();
      error.mockRestore();
    }
  });

  it("reports an empty frame again after a successful one", async () => {
    const error = vi.spyOn(console, "error").mockImplementation(() => {});
    const warn = vi.spyOn(console, "warn").mockImplementation(() => {});
    const translator = makeTranslator(new FakeCommandSink());
    let failing = true;
    const endpoint = {
      set: async () => {
        if (failing) {
          throw new Error("rejected");
        }
      },
    } as unknown as import("@matter/main").Endpoint;
    const frame = { set: { onOff: { onOff: true } }, applied: [] };
    try {
      await translator.applyProjection(endpoint, frame);
      await translator.applyProjection(endpoint, frame);
      failing = false;
      await translator.applyProjection(endpoint, frame);
      failing = true;
      await translator.applyProjection(endpoint, frame);
      expect(error.mock.calls).toHaveLength(3);
    } finally {
      error.mockRestore();
      warn.mockRestore();
    }
  });
  it("a frame that only partly applies does not reset the empty-frame rate limit", async () => {
    const error = vi.spyOn(console, "error").mockImplementation(() => {});
    const warn = vi.spyOn(console, "warn").mockImplementation(() => {});
    const translator = makeTranslator(new FakeCommandSink());
    const endpoint = {
      id: "dev-partial",
      state: {},
      set: async (v: unknown) => {
        if ("thermostat" in (v as Record<string, unknown>)) {
          throw new Error("rejected");
        }
      },
    } as unknown as import("@matter/main").Endpoint;
    const lost = { set: { thermostat: { localTemperature: 1 } }, applied: [] };
    const partial = { set: { thermostat: { localTemperature: 1 }, onOff: { onOff: true } }, applied: [] };
    try {
      for (let i = 0; i < 4; i++) {
        await translator.applyProjection(endpoint, lost);
        await translator.applyProjection(endpoint, partial);
      }
      expect(error.mock.calls).toHaveLength(3);
    } finally {
      error.mockRestore();
      warn.mockRestore();
    }
  });

  it("applies the set payload AND seeds echo suppression from the projection's applied tuples", async () => {
    const t = makeTranslator(new FakeCommandSink());
    let setArg: unknown;
    const fakeEndpoint = {
      set: async (v: unknown) => {
        setArg = v;
      },
    } as unknown as import("@matter/main").Endpoint;

    await t.applyProjection(fakeEndpoint, {
      set: { onOff: { onOff: true }, levelControl: { currentLevel: 128 } },
      applied: [
        { clusterId: "onOff", attributeName: "onOff", value: true },
        { clusterId: "levelControl", attributeName: "currentLevel", value: 128 },
      ],
    });

    expect(setArg).toEqual({ onOff: { onOff: true }, levelControl: { currentLevel: 128 } });
    expect(t.isEcho("onOff", "onOff", true)).toBe(true);
    expect(t.isEcho("levelControl", "currentLevel", 128)).toBe(true);
  });

  it("a no-op projection (empty set) skips the transaction entirely", async () => {
    const t = makeTranslator(new FakeCommandSink());
    let called = false;
    const fakeEndpoint = {
      set: async () => {
        called = true;
      },
    } as unknown as import("@matter/main").Endpoint;
    await t.applyProjection(fakeEndpoint, { set: {}, applied: [] });
    expect(called).toBe(false);
  });
});

describe("CommandTranslator — applyProjection resilience", () => {
  function endpointRejecting(cluster: string): {
    endpoint: import("@matter/main").Endpoint;
    writes: Record<string, unknown>[];
  } {
    const writes: Record<string, unknown>[] = [];
    const endpoint = {
      id: "dev-test",
      state: {},
      set: async (v: unknown) => {
        const payload = v as Record<string, unknown>;
        if (cluster in payload) {
          throw new Error(`Behavior "${cluster}" is not present on this endpoint`);
        }
        writes.push(payload);
      },
    } as unknown as import("@matter/main").Endpoint;
    return { endpoint, writes };
  }

  it("the happy path is still ONE atomic transaction (no per-cluster split)", async () => {
    const t = makeTranslator(new FakeCommandSink());
    const writes: Record<string, unknown>[] = [];
    const endpoint = {
      id: "dev-ok",
      state: {},
      set: async (v: unknown) => {
        writes.push(v as Record<string, unknown>);
      },
    } as unknown as import("@matter/main").Endpoint;

    const outcome = await t.applyProjection(endpoint, {
      set: { thermostat: { localTemperature: 2650 }, fanControl: { fanMode: 3 } },
      applied: [
        { clusterId: "thermostat", attributeName: "localTemperature", value: 2650 },
        { clusterId: "fanControl", attributeName: "fanMode", value: 3 },
      ],
    });

    expect(writes).toHaveLength(1);
    expect(writes[0]).toEqual({ thermostat: { localTemperature: 2650 }, fanControl: { fanMode: 3 } });
    expect(outcome.dropped).toEqual([]);
    expect(outcome.applied).toEqual(["thermostat", "fanControl"]);
  });

  it("one unwritable cluster no longer costs the frame its OTHER clusters", async () => {
    const t = makeTranslator(new FakeCommandSink());
    const { endpoint, writes } = endpointRejecting("reeveRaw");

    const outcome = await t.applyProjection(endpoint, {
      set: {
        thermostat: { occupiedCoolingSetpoint: 2200, localTemperature: 2650 },
        reeveRaw: { entries: [{ key: "swingMode", value: "auto" }] },
      },
      applied: [
        { clusterId: "thermostat", attributeName: "occupiedCoolingSetpoint", value: 2200 },
        { clusterId: "thermostat", attributeName: "localTemperature", value: 2650 },
      ],
    });

    expect(writes).toEqual([{ thermostat: { occupiedCoolingSetpoint: 2200, localTemperature: 2650 } }]);
    expect(outcome.applied).toEqual(["thermostat"]);
    expect(outcome.dropped.map((d) => d.cluster)).toEqual(["reeveRaw"]);
    expect(outcome.dropped[0]!.error).toContain("reeveRaw");
  });

  it("the echo guard is NOT left armed for a cluster whose write was dropped", async () => {
    const t = makeTranslator(new FakeCommandSink());
    const { endpoint } = endpointRejecting("fanControl");

    await t.applyProjection(endpoint, {
      set: { thermostat: { localTemperature: 2650 }, fanControl: { fanMode: 3 } },
      applied: [
        { clusterId: "thermostat", attributeName: "localTemperature", value: 2650 },
        { clusterId: "fanControl", attributeName: "fanMode", value: 3 },
      ],
    });

    expect(t.isEcho("thermostat", "localTemperature", 2650)).toBe(true);
    expect(t.isEcho("fanControl", "fanMode", 3)).toBe(false);
  });

  it("reports a dropped cluster LOUDLY and then rate-limits the repeat (1st, 2nd, 4th …)", async () => {
    const warnings: unknown[][] = [];
    const original = console.warn;
    console.warn = (...args: unknown[]) => {
      warnings.push(args);
    };
    try {
      const t = makeTranslator(new FakeCommandSink());
      const { endpoint } = endpointRejecting("reeveRaw");
      const projection = {
        set: { thermostat: { localTemperature: 2650 }, reeveRaw: { entries: [{ key: "swingMode", value: "on" }] } },
        applied: [{ clusterId: "thermostat", attributeName: "localTemperature", value: 2650 }],
      };
      for (let i = 0; i < 5; i++) {
        await t.applyProjection(endpoint, projection);
      }
      const dropLines = warnings.filter((w) => String(w[0]).includes("bridge.state_cluster_dropped"));
      expect(dropLines.map((w) => (w[1] as { occurrences: number }).occurrences)).toEqual([1, 2, 4]);
    } finally {
      console.warn = original;
    }
  });

  it("a frame where NOTHING could be applied is an ERROR, not a warning", async () => {
    const errors: unknown[][] = [];
    const originalError = console.error;
    const originalWarn = console.warn;
    console.error = (...args: unknown[]) => {
      errors.push(args);
    };
    console.warn = () => {};
    try {
      const t = makeTranslator(new FakeCommandSink());
      const { endpoint } = endpointRejecting("reeveRaw");
      const outcome = await t.applyProjection(endpoint, {
        set: { reeveRaw: { entries: [{ key: "swingMode", value: "on" }] } },
        applied: [],
      });
      expect(outcome.applied).toEqual([]);
      expect(outcome.dropped.map((d) => d.cluster)).toEqual(["reeveRaw"]);
      expect(errors.filter((e) => String(e[0]).includes("bridge.state_apply_empty"))).toHaveLength(1);
    } finally {
      console.error = originalError;
      console.warn = originalWarn;
    }
  });

  it("a cluster that starts working again reports afresh on a later relapse (no permanent silence)", async () => {
    const warnings: unknown[][] = [];
    const original = console.warn;
    console.warn = (...args: unknown[]) => {
      warnings.push(args);
    };
    try {
      const t = makeTranslator(new FakeCommandSink());
      let broken = true;
      const endpoint = {
        id: "dev-flap",
        state: {},
        set: async (v: unknown) => {
          if (broken && "reeveRaw" in (v as Record<string, unknown>)) {
            throw new Error('Behavior "reeveRaw" is not present on this endpoint');
          }
        },
      } as unknown as import("@matter/main").Endpoint;
      const projection = {
        set: { thermostat: { localTemperature: 2650 }, reeveRaw: { entries: [{ key: "swingMode", value: "on" }] } },
        applied: [{ clusterId: "thermostat", attributeName: "localTemperature", value: 2650 }],
      };

      await t.applyProjection(endpoint, projection);
      broken = false;
      await t.applyProjection(endpoint, projection);
      broken = true;
      await t.applyProjection(endpoint, projection);

      const dropLines = warnings.filter((w) => String(w[0]).includes("bridge.state_cluster_dropped"));
      expect(dropLines.map((w) => (w[1] as { occurrences: number }).occurrences)).toEqual([1, 1]);
    } finally {
      console.warn = original;
    }
  });
});
