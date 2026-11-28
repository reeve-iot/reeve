import { mkdtempSync, rmSync } from "node:fs";
import { tmpdir } from "node:os";
import { join } from "node:path";

import "@matter/nodejs";
import { DeviceTypeConformanceService, Endpoint, Environment } from "@matter/main";
import { KeypadInput } from "@matter/main/clusters/keypad-input";
import { Status, StatusResponseError } from "@matter/main/types";
import { afterAll, beforeAll, beforeEach, describe, expect, it } from "vitest";

import { loadConfig } from "../src/config.js";
import { EndpointFactory } from "../src/matter/EndpointFactory.js";
import { resetEndpointRuntimes } from "../src/matter/EndpointRuntime.js";
import { MatterServer } from "../src/matter/MatterServer.js";
import { createDefaultMapperRegistry } from "../src/matter/registry.js";
import type { CapabilityAvailability, MatterBridgeExposeDevice } from "../src/protocol/index.js";
import { FakeCommandSink, FakeSceneSink, FakeSnapshotSource, createTestExposureStore } from "./fakes.js";

const TRANSPORT = ["play", "pause", "stop", "next", "previous"];

function cap(key: string, kind: CapabilityAvailability["kind"], controllable: boolean, allowedTokens?: string[]): CapabilityAvailability {
  return { key, kind, controllable, label: key, isCritical: false, ...(allowedTokens ? { allowedTokens } : {}) };
}

let serial = 0;
function player(capabilities: CapabilityAvailability[]): MatterBridgeExposeDevice {
  serial += 1;
  return {
    logicalDeviceId: `d1a70000-2222-3333-4444-${serial.toString(16).padStart(12, "0")}`,
    friendlyName: `Player ${serial}`,
    deviceType: "MediaPlayer",
    availability: "Online",
    availabilityDescriptor: { deviceType: "MediaPlayer", capabilities },
  };
}

type Agent = Record<string, Record<string, (...a: unknown[]) => unknown>>;
async function invoke(endpoint: Endpoint, cluster: string, command: string, request?: unknown): Promise<unknown> {
  let result: unknown;
  await endpoint.act(async (agent) => {
    result = await (agent as unknown as Agent)[cluster]![command]!(request);
  });
  return result;
}

describe("media player commands under strict endpoint validation", () => {
  let storageDir: string;
  let server: MatterServer;
  let factory: EndpointFactory;
  let sink: FakeCommandSink;

  beforeAll(async () => {
    storageDir = mkdtempSync(join(tmpdir(), "mb-media-"));
    const env = Environment.default;
    env.vars.set("storage.path", storageDir);
    env.vars.set("endpoint.validation", "strict");
    const config = loadConfig({
      REEVE_GATEWAY_URL: "wss://x/ws/workloads/matter-bridge-1",
      REEVE_WORKLOAD_TOKEN: "rwt_test",
      MATTER_BRIDGE_PORT: "0",
      MATTER_BRIDGE_UNIQUE_ID: "reeve-bridge-media",
    });
    server = await MatterServer.create({ config, environment: env });
    sink = new FakeCommandSink();
    factory = new EndpointFactory({
      exposureStore: createTestExposureStore(),
      aggregator: server.aggregator,
      registry: createDefaultMapperRegistry(),
      sink,
      sceneSink: new FakeSceneSink(),
      snapshotSource: new FakeSnapshotSource(),
      fabricIndex: 1,
    });
  });

  afterAll(async () => {
    await server?.close();
    resetEndpointRuntimes();
    rmSync(storageDir, { recursive: true, force: true });
  });

  beforeEach(() => {
    sink.published.length = 0;
  });

  async function expose(d: MatterBridgeExposeDevice): Promise<Endpoint> {
    const [built] = await factory.exposeDevice(d);
    return built!.endpoint as Endpoint;
  }

  function publishedCommands(): Array<string | undefined> {
    return sink.published.flatMap((c) => c.request.values).filter((v) => v.key === "mediaplayer.command").map((v) => v.tokenValue);
  }

  const sendKey = (ep: Endpoint, keyCode: KeypadInput.CecKeyCode) => invoke(ep, "keypadInput", "sendKey", { keyCode });

  it("builds a player with every optional cluster and meets its device type", async () => {
    const ep = await expose(
      player([
        cap("mediaplayer.volume", "Number", true),
        cap("mediaplayer.isMuted", "Toggle", true),
        cap("mediaplayer.command", "Enum", true, TRANSPORT),
        cap("mediaplayer.source", "OpenEnum", true, ["hdmi1", "spotify"]),
        cap("mediaplayer.soundMode", "OpenEnum", true, ["stereo", "surround"]),
      ]),
    );
    expect(ep.env.get(DeviceTypeConformanceService).violationsOf(ep)).toEqual([]);
  });

  it("a transport key publishes its mediaplayer.command token", async () => {
    const ep = await expose(player([cap("mediaplayer.command", "Enum", true, TRANSPORT)]));

    expect(await sendKey(ep, KeypadInput.CecKeyCode.Pause)).toEqual({ status: KeypadInput.Status.Success });
    expect(await sendKey(ep, KeypadInput.CecKeyCode.Forward)).toEqual({ status: KeypadInput.Status.Success });
    expect(publishedCommands()).toEqual(["pause", "next"]);
  });

  it("a key with no transport token answers UnsupportedKey and publishes nothing", async () => {
    const ep = await expose(player([cap("mediaplayer.command", "Enum", true, TRANSPORT)]));

    expect(await sendKey(ep, KeypadInput.CecKeyCode.Up)).toEqual({ status: KeypadInput.Status.UnsupportedKey });
    expect(sink.published).toEqual([]);
  });

  it("a key whose token the device does not declare answers UnsupportedKey", async () => {
    const ep = await expose(player([cap("mediaplayer.command", "Enum", true, ["play", "pause"])]));

    expect(await sendKey(ep, KeypadInput.CecKeyCode.Forward)).toEqual({ status: KeypadInput.Status.UnsupportedKey });
    expect(sink.published).toEqual([]);
  });

  it("a non-controllable mediaplayer.command refuses every key", async () => {
    const ep = await expose(player([cap("mediaplayer.command", "Enum", false, TRANSPORT)]));

    expect(await sendKey(ep, KeypadInput.CecKeyCode.Play)).toEqual({ status: KeypadInput.Status.UnsupportedKey });
    expect(sink.published).toEqual([]);
  });

  describe("MediaInput", () => {
    const SOURCES = ["hdmi1", "spotify"];

    it("SelectInput publishes the source at that index and makes it current", async () => {
      const ep = await expose(player([cap("mediaplayer.source", "OpenEnum", true, SOURCES)]));

      await invoke(ep, "mediaInput", "selectInput", { index: 1 });

      expect(sink.published.flatMap((c) => c.request.values)).toEqual([{ key: "mediaplayer.source", kind: "OpenEnum", textValue: "spotify" }]);
      expect((ep.state as unknown as { mediaInput: { currentInput: number } }).mediaInput.currentInput).toBe(1);
    });

    it("SelectInput on a non-controllable source is refused", async () => {
      const ep = await expose(player([cap("mediaplayer.source", "OpenEnum", false, SOURCES)]));

      await expect(invoke(ep, "mediaInput", "selectInput", { index: 1 })).rejects.toMatchObject({ code: Status.UnsupportedAccess });
      expect(sink.published).toEqual([]);
    });

    it.each(["showInputStatus", "hideInputStatus"])("%s answers UnsupportedCommand", async (command) => {
      const ep = await expose(player([cap("mediaplayer.source", "OpenEnum", true, SOURCES)]));

      const refusal = invoke(ep, "mediaInput", command);
      await expect(refusal).rejects.toBeInstanceOf(StatusResponseError);
      await expect(refusal).rejects.toMatchObject({ code: Status.UnsupportedCommand });
    });
  });
});
