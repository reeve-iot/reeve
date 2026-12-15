import { mkdtempSync, rmSync } from "node:fs";
import { tmpdir } from "node:os";
import { join } from "node:path";

import "@matter/nodejs";
import { Endpoint, Environment } from "@matter/main";
import { OperationalState } from "@matter/main/clusters/operational-state";
import { LaundryWasherMode } from "@matter/main/clusters/laundry-washer-mode";
import { DishwasherMode } from "@matter/main/clusters/dishwasher-mode";
import { ModeBase } from "@matter/main/clusters/mode-base";
import { afterAll, beforeAll, beforeEach, describe, expect, it } from "vitest";

import { loadConfig } from "../src/config.js";
import { EndpointFactory } from "../src/matter/EndpointFactory.js";
import { resetEndpointRuntimes } from "../src/matter/EndpointRuntime.js";
import { MatterServer } from "../src/matter/MatterServer.js";
import { singleRef } from "../src/matter/identifiers.js";
import { createDefaultMapperRegistry } from "../src/matter/registry.js";
import type {
  CanonicalCapabilityStateValue,
  CapabilityAvailability,
  DeviceCommandValue,
  MatterBridgeExposeDevice,
} from "../src/protocol/index.js";
import { FakeCommandSink, createTestExposureStore } from "./fakes.js";

const { Stopped, Running, Paused, Error: ErrorState } = OperationalState.OperationalStateEnum;
const { NoError, UnableToStartOrResume, UnableToCompleteOperation, CommandInvalidInState } = OperationalState.ErrorState;

const OPCODES = { pause: 0x00, stop: 0x01, start: 0x02, resume: 0x03 } as const;
type Verb = keyof typeof OPCODES;

function cap(key: string, kind: CapabilityAvailability["kind"], extra: Partial<CapabilityAvailability> = {}): CapabilityAvailability {
  return { key, kind, controllable: true, label: key, isCritical: false, ...extra };
}

const CLASS = (deviceClass: string) => cap("appliance.deviceClass", "Enum", { controllable: false, allowedTokens: [deviceClass] });
const STATE = cap("appliance.operationalState", "Enum", { controllable: false, allowedTokens: ["stopped", "running", "paused", "error"] });
const COMMAND = (verbs: readonly string[]) => cap("appliance.command", "Enum", { allowedTokens: verbs });
const ALL_VERBS = ["start", "pause", "resume", "stop"];

let serial = 0;
function appliance(capabilities: CapabilityAvailability[]): MatterBridgeExposeDevice {
  serial += 1;
  return {
    logicalDeviceId: `a99e${serial.toString(16).padStart(4, "0")}-2222-3333-4444-555566667777`,
    friendlyName: `Appliance ${serial}`,
    deviceType: "Appliance",
    availability: "Online",
    availabilityDescriptor: { deviceType: "Appliance", capabilities },
  };
}

type Agent = Record<string, Record<string, (...a: unknown[]) => Promise<unknown>>>;

function stateOf<T>(ep: Endpoint, cluster: string): T {
  return (ep.state as unknown as Record<string, T>)[cluster]!;
}

describe("a bridged appliance follows the Matter Operational State and mode cluster rules", () => {
  let storageDir: string;
  let server: MatterServer;
  let factory: EndpointFactory;
  let sink: FakeCommandSink;

  beforeAll(async () => {
    storageDir = mkdtempSync(join(tmpdir(), "mb-appliance-"));
    const env = Environment.default;
    env.vars.set("storage.path", storageDir);
    const config = loadConfig({
      REEVE_GATEWAY_URL: "wss://x/ws/workloads/matter-bridge-1",
      REEVE_WORKLOAD_TOKEN: "rwt_test",
      MATTER_BRIDGE_PORT: "0",
      MATTER_BRIDGE_UNIQUE_ID: "reeve-bridge-appliance",
    });
    server = await MatterServer.create({ config, environment: env });
    sink = new FakeCommandSink();
    factory = new EndpointFactory({
      exposureStore: createTestExposureStore(),
      aggregator: server.aggregator,
      registry: createDefaultMapperRegistry(),
      sink,
      fabricIndex: 1,
    });
  });

  afterAll(async () => {
    await server?.close();
    resetEndpointRuntimes();
    rmSync(storageDir, { recursive: true, force: true });
  });

  beforeEach(() => {
    sink.awaited.length = 0;
    sink.published.length = 0;
    sink.nextResponse = { success: true };
  });

  async function expose(d: MatterBridgeExposeDevice): Promise<Endpoint> {
    const built = await factory.exposeDevice(d);
    expect(built).toHaveLength(1);
    return built[0]!.endpoint as Endpoint;
  }

  async function push(ep: Endpoint, d: MatterBridgeExposeDevice, state: Record<string, CanonicalCapabilityStateValue | null>): Promise<void> {
    const projection = createDefaultMapperRegistry()
      .forType("Appliance")!
      .stateToAttributes(singleRef(d.logicalDeviceId), state, d.availabilityDescriptor);
    await factory.translatorForEndpointId(ep.id)!.applyProjection(ep, projection);
  }

  async function invoke(ep: Endpoint, cluster: string, command: string, request?: unknown): Promise<unknown> {
    let result: unknown;
    await ep.act(async (agent) => {
      result = await (agent as unknown as Agent)[cluster]![command]!(request);
    });
    return result;
  }

  async function operational(ep: Endpoint, verb: Verb): Promise<number> {
    const response = (await invoke(ep, "operationalState", verb)) as OperationalState.OperationalCommandResponse;
    return response.commandResponseState.errorStateId;
  }

  function awaitedValues(): DeviceCommandValue[][] {
    return sink.awaited.map((c) => [...c.request.values]);
  }

  const verbValue = (verb: string): DeviceCommandValue[] => [{ key: "appliance.command", kind: "Enum", tokenValue: verb }];
  const programme = (text: string): Record<string, CanonicalCapabilityStateValue> => ({
    "appliance.operationalState": { kind: "Enum", text },
  });

  describe("Operational State commands against the reported state", () => {
    const d = appliance([CLASS("laundry_washer"), STATE, COMMAND(ALL_VERBS)]);
    let ep: Endpoint;
    const completions: unknown[] = [];

    beforeAll(async () => {
      ep = await expose(d);
      (ep.events as unknown as { operationalState: { operationCompletion: { on(cb: (p: unknown) => void): void } } })
        .operationalState.operationCompletion.on((payload) => completions.push(payload));
    });

    beforeEach(() => {
      completions.length = 0;
    });

    it("Start from Stopped reaches the appliance, and the state waits for the appliance to report it", async () => {
      await push(ep, d, programme("stopped"));
      expect(await operational(ep, "start")).toBe(NoError);
      expect(awaitedValues()).toEqual([verbValue("start")]);
      expect(stateOf<{ operationalState: number }>(ep, "operationalState").operationalState).toBe(Stopped);
      await push(ep, d, programme("stopped"));
      expect(completions).toEqual([]);
      await push(ep, d, programme("running"));
      expect(stateOf<{ operationalState: number }>(ep, "operationalState").operationalState).toBe(Running);
    });

    it("Start, Resume, Pause and Stop in the state they lead to answer NoError and do nothing", async () => {
      await push(ep, d, programme("running"));
      expect(await operational(ep, "start")).toBe(NoError);
      expect(await operational(ep, "resume")).toBe(NoError);
      await push(ep, d, programme("paused"));
      expect(await operational(ep, "pause")).toBe(NoError);
      await push(ep, d, programme("stopped"));
      expect(await operational(ep, "stop")).toBe(NoError);
      expect(sink.awaited).toEqual([]);
    });

    it("Pause and Resume outside their compatible states answer CommandInvalidInState and do nothing", async () => {
      await push(ep, d, programme("stopped"));
      expect(await operational(ep, "pause")).toBe(CommandInvalidInState);
      expect(await operational(ep, "resume")).toBe(CommandInvalidInState);
      await push(ep, d, programme("error"));
      expect(await operational(ep, "pause")).toBe(CommandInvalidInState);
      expect(await operational(ep, "resume")).toBe(CommandInvalidInState);
      expect(sink.awaited).toEqual([]);
    });

    it("Start from Paused or Error answers UnableToStartOrResume and does nothing", async () => {
      await push(ep, d, programme("paused"));
      expect(await operational(ep, "start")).toBe(UnableToStartOrResume);
      await push(ep, d, programme("error"));
      expect(await operational(ep, "start")).toBe(UnableToStartOrResume);
      expect(sink.awaited).toEqual([]);
    });

    it("Pause, Resume and Stop walk a running programme and the reported stop completes the operation", async () => {
      await push(ep, d, programme("running"));
      expect(await operational(ep, "pause")).toBe(NoError);
      await push(ep, d, programme("paused"));
      expect(await operational(ep, "resume")).toBe(NoError);
      await push(ep, d, programme("running"));
      expect(await operational(ep, "stop")).toBe(NoError);
      expect(completions).toEqual([]);
      await push(ep, d, programme("stopped"));
      expect(awaitedValues()).toEqual([verbValue("pause"), verbValue("resume"), verbValue("stop")]);
      expect(completions).toEqual([expect.objectContaining({ completionErrorCode: NoError })]);
    });

    it("a programme the appliance finishes by itself completes the operation once", async () => {
      await push(ep, d, programme("running"));
      await push(ep, d, programme("paused"));
      await push(ep, d, programme("stopped"));
      expect(completions).toHaveLength(1);
    });

    it("a command the appliance refuses answers the error the cluster names for that command", async () => {
      sink.nextResponse = { success: false };
      await push(ep, d, programme("stopped"));
      expect(await operational(ep, "start")).toBe(UnableToStartOrResume);
      await push(ep, d, programme("running"));
      expect(await operational(ep, "pause")).toBe(CommandInvalidInState);
      expect(await operational(ep, "stop")).toBe(CommandInvalidInState);
      await push(ep, d, programme("paused"));
      expect(await operational(ep, "resume")).toBe(UnableToStartOrResume);
      expect(stateOf<{ operationalState: number }>(ep, "operationalState").operationalState).toBe(Paused);
    });
  });

  it("Stop before the appliance has reported its state reaches the appliance instead of assuming it is stopped", async () => {
    const ep = await expose(appliance([CLASS("dishwasher"), STATE, COMMAND(ALL_VERBS)]));
    expect(await operational(ep, "stop")).toBe(NoError);
    expect(awaitedValues()).toEqual([verbValue("stop")]);
  });

  it("Stop after the appliance reported an unknown state reaches the appliance", async () => {
    const d = appliance([CLASS("dishwasher"), STATE, COMMAND(ALL_VERBS)]);
    const ep = await expose(d);
    await push(ep, d, programme("stopped"));
    await push(ep, d, { "appliance.operationalState": null });
    expect(await operational(ep, "stop")).toBe(NoError);
    expect(awaitedValues()).toEqual([verbValue("stop")]);
  });

  describe("the accepted commands follow the declared verbs and the cluster's pairing rules", () => {
    async function accepted(verbs: readonly string[]): Promise<number[]> {
      const ep = await expose(appliance([CLASS("laundry_washer"), STATE, COMMAND(verbs)]));
      return [...stateOf<{ acceptedCommandList: number[] }>(ep, "operationalState").acceptedCommandList]
        .filter((id) => Object.values(OPCODES).includes(id as never))
        .sort();
    }

    it("all four verbs are accepted when the appliance declares them", async () => {
      expect(await accepted(ALL_VERBS)).toEqual([0x00, 0x01, 0x02, 0x03]);
    });

    it("Start is accepted only together with Stop", async () => {
      expect(await accepted(["start", "stop"])).toEqual([OPCODES.stop, OPCODES.start]);
      expect(await accepted(["start"])).toEqual([]);
      expect(await accepted(["stop"])).toEqual([OPCODES.stop]);
    });

    it("Pause and Resume are accepted only as a pair", async () => {
      expect(await accepted(["pause", "resume"])).toEqual([OPCODES.pause, OPCODES.resume]);
      expect(await accepted(["pause", "stop"])).toEqual([OPCODES.stop]);
    });

    it("an appliance whose command is not writable accepts none", async () => {
      const ep = await expose(appliance([CLASS("dishwasher"), cap("appliance.command", "Enum", { controllable: false, allowedTokens: ALL_VERBS })]));
      const ids = stateOf<{ acceptedCommandList: number[] }>(ep, "operationalState").acceptedCommandList;
      expect(ids.filter((id) => Object.values(OPCODES).includes(id as never))).toEqual([]);
    });
  });

  describe("reported state", () => {
    const d = appliance([
      CLASS("laundry_washer"),
      STATE,
      cap("appliance.error", "Text", { controllable: false }),
      cap("appliance.remainingTime", "Number", { controllable: false }),
    ]);
    let ep: Endpoint;

    beforeAll(async () => {
      ep = await expose(d);
    });

    it("an error carries the appliance's error text as the operational error, and clears when the programme runs again", async () => {
      await push(ep, d, { ...programme("error"), "appliance.error": { kind: "Text", text: "Door open" } });
      const failed = stateOf<{ operationalState: number; operationalError: OperationalState.ErrorStateStruct }>(ep, "operationalState");
      expect(failed.operationalState).toBe(ErrorState);
      expect(failed.operationalError).toEqual(
        expect.objectContaining({ errorStateId: UnableToCompleteOperation, errorStateDetails: "Door open" }),
      );

      await push(ep, d, programme("running"));
      const running = stateOf<{ operationalState: number; operationalError: OperationalState.ErrorStateStruct }>(ep, "operationalState");
      expect(running.operationalState).toBe(Running);
      expect(running.operationalError.errorStateId).toBe(NoError);
    });

    it("an error text longer than the cluster allows is cut to 64 bytes", async () => {
      await push(ep, d, { ...programme("error"), "appliance.error": { kind: "Text", text: "é".repeat(40) } });
      const details = stateOf<{ operationalError: OperationalState.ErrorStateStruct }>(ep, "operationalState").operationalError
        .errorStateDetails!;
      expect(Buffer.byteLength(details, "utf8")).toBeLessThanOrEqual(64);
      expect(details).toBe("é".repeat(32));
    });

    it("the time left becomes the countdown in seconds, and a cleared time left clears it", async () => {
      await push(ep, d, { ...programme("running"), "appliance.remainingTime": { kind: "Number", number: 1860 } });
      expect(stateOf<{ countdownTime: number | null }>(ep, "operationalState").countdownTime).toBe(1860);
      await push(ep, d, { ...programme("stopped"), "appliance.remainingTime": null });
      expect(stateOf<{ countdownTime: number | null }>(ep, "operationalState").countdownTime).toBeNull();
    });
  });

  describe("programmes", () => {
    type Modes = { supportedModes: Array<{ label: string; mode: number; modeTags: Array<{ value: number }> }>; currentMode: number };
    const tagsOf = (modes: Modes, label: string) => modes.supportedModes.find((m) => m.label === label)!.modeTags.map((t) => t.value);

    it("a washer's programmes become Laundry Washer modes tagged by what their names say", async () => {
      const d = appliance([CLASS("laundry_washer"), cap("appliance.mode", "OpenEnum", { allowedTokens: ["cotton", "delicates", "quick_wash", "eco_40_60"] })]);
      const ep = await expose(d);
      const modes = stateOf<Modes>(ep, "laundryWasherMode");
      expect(modes.supportedModes.map((m) => m.label)).toEqual(["cotton", "delicates", "quick_wash", "eco_40_60"]);
      expect(tagsOf(modes, "cotton")).toEqual([LaundryWasherMode.ModeTag.Normal]);
      expect(tagsOf(modes, "delicates")).toEqual([LaundryWasherMode.ModeTag.Delicate]);
      expect(tagsOf(modes, "quick_wash")).toEqual([ModeBase.ModeTag.Quick]);
      expect(tagsOf(modes, "eco_40_60")).toEqual([ModeBase.ModeTag.LowEnergy]);

      await push(ep, d, { "appliance.mode": { kind: "OpenEnum", text: "delicates" } });
      expect(stateOf<Modes>(ep, "laundryWasherMode").currentMode).toBe(1);
    });

    it("a programme list without a normal programme marks the first one Normal, as the cluster requires", async () => {
      const ep = await expose(appliance([CLASS("laundry_dryer"), cap("appliance.mode", "OpenEnum", { allowedTokens: ["synthetics", "wool"] })]));
      const modes = stateOf<Modes>(ep, "laundryWasherMode");
      expect(tagsOf(modes, "synthetics")).toEqual([LaundryWasherMode.ModeTag.Normal]);
      expect(tagsOf(modes, "wool")).toEqual([LaundryWasherMode.ModeTag.Delicate]);
    });

    it("a dishwasher's programmes become Dishwasher modes", async () => {
      const ep = await expose(appliance([CLASS("dishwasher"), cap("appliance.mode", "OpenEnum", { allowedTokens: ["auto", "intensive", "glass"] })]));
      const modes = stateOf<Modes>(ep, "dishwasherMode");
      expect(tagsOf(modes, "auto")).toEqual([DishwasherMode.ModeTag.Normal, ModeBase.ModeTag.Auto]);
      expect(tagsOf(modes, "intensive")).toEqual([DishwasherMode.ModeTag.Heavy]);
      expect(tagsOf(modes, "glass")).toEqual([DishwasherMode.ModeTag.Light]);
    });

    it("ChangeToMode sends the programme to the appliance and follows it once accepted", async () => {
      const ep = await expose(appliance([CLASS("laundry_washer"), cap("appliance.mode", "OpenEnum", { allowedTokens: ["cotton", "wool"] })]));
      const response = (await invoke(ep, "laundryWasherMode", "changeToMode", { newMode: 1 })) as ModeBase.ChangeToModeResponse;
      expect(response.status).toBe(ModeBase.ModeChangeStatus.Success);
      expect(awaitedValues()).toEqual([[{ key: "appliance.mode", kind: "OpenEnum", textValue: "wool" }]]);
      expect(stateOf<Modes>(ep, "laundryWasherMode").currentMode).toBe(1);
    });

    it("ChangeToMode to the current programme answers Success and sends nothing", async () => {
      const ep = await expose(appliance([CLASS("laundry_washer"), cap("appliance.mode", "OpenEnum", { allowedTokens: ["cotton", "wool"] })]));
      const response = (await invoke(ep, "laundryWasherMode", "changeToMode", { newMode: 0 })) as ModeBase.ChangeToModeResponse;
      expect(response.status).toBe(ModeBase.ModeChangeStatus.Success);
      expect(sink.awaited).toEqual([]);
    });

    it("ChangeToMode answers GenericFailure and keeps the mode when the appliance refuses", async () => {
      const ep = await expose(appliance([CLASS("laundry_washer"), cap("appliance.mode", "OpenEnum", { allowedTokens: ["cotton", "wool"] })]));
      sink.nextResponse = { success: false };
      const response = (await invoke(ep, "laundryWasherMode", "changeToMode", { newMode: 1 })) as ModeBase.ChangeToModeResponse;
      expect(response.status).toBe(ModeBase.ModeChangeStatus.GenericFailure);
      expect(stateOf<Modes>(ep, "laundryWasherMode").currentMode).toBe(0);
    });

    it("ChangeToMode on a read-only programme answers InvalidInMode and sends nothing", async () => {
      const ep = await expose(
        appliance([CLASS("dishwasher"), cap("appliance.mode", "OpenEnum", { controllable: false, allowedTokens: ["eco", "intensive"] })]),
      );
      const response = (await invoke(ep, "dishwasherMode", "changeToMode", { newMode: 1 })) as ModeBase.ChangeToModeResponse;
      expect(response.status).toBe(ModeBase.ModeChangeStatus.InvalidInMode);
      expect(sink.awaited).toEqual([]);
    });

    it("a single programme cannot form a mode list and stays a raw reading", async () => {
      const d = appliance([CLASS("laundry_washer"), cap("appliance.mode", "OpenEnum", { allowedTokens: ["cotton"] })]);
      const ep = await expose(d);
      expect(Object.keys(ep.state)).not.toContain("laundryWasherMode");
    });
  });

  describe("power", () => {
    it("a declared power switch is an On/Off cluster with dead-front behaviour that switches the appliance", async () => {
      const ep = await expose(appliance([CLASS("laundry_washer"), cap("appliance.isOn", "Toggle")]));
      const onOff = stateOf<{ featureMap: Record<string, boolean> }>(ep, "onOff");
      expect(onOff.featureMap["deadFrontBehavior"]).toBe(true);

      await invoke(ep, "onOff", "on");
      expect(awaitedValues()).toEqual([[{ key: "appliance.isOn", kind: "Toggle", boolValue: true }]]);
      expect(stateOf<{ onOff: boolean }>(ep, "onOff").onOff).toBe(true);
    });
  });
});
