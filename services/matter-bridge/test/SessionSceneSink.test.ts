import { describe, expect, it } from "vitest";

import { SessionSceneSink } from "../src/bridge/SessionSceneSink.js";
import { MatterBridgeDataKinds } from "../src/session/frames.js";
import { SessionProtocol } from "@reeve-iot/workload-client";
import type { MatterBridgeSceneActivate } from "../src/protocol/index.js";
import { FakeSessionPublisher } from "./sessionFakes.js";

const SCENE = "cccccccc-0000-0000-0000-000000000009";

describe("SessionSceneSink — activation", () => {
  it("activate() sends DATA dataKind='matterBridgeSceneActivate' carrying the scene + fabric", () => {
    const publisher = new FakeSessionPublisher();
    const sink = new SessionSceneSink({ publisher });

    sink.activate(SCENE, 2);

    const sent = publisher.withDataKind(MatterBridgeDataKinds.SceneActivate);
    expect(sent).toHaveLength(1);
    const read = SessionProtocol.tryReadData<MatterBridgeSceneActivate>(
      sent[0]!,
      MatterBridgeDataKinds.SceneActivate,
    );
    expect(read.isSuccess).toBe(true);
    expect(read.payload?.sceneId).toBe(SCENE);
    expect(read.payload?.fabricIndex).toBe(2);
    expect(read.payload?.correlationId).toMatch(/[0-9a-f-]{36}/);
  });

  it("fills a fresh correlationId per activation", () => {
    const publisher = new FakeSessionPublisher();
    const sink = new SessionSceneSink({ publisher });
    sink.activate(SCENE, 1);
    sink.activate(SCENE, 1);
    const sent = publisher.withDataKind(MatterBridgeDataKinds.SceneActivate);
    const a = SessionProtocol.tryReadData<MatterBridgeSceneActivate>(sent[0]!, MatterBridgeDataKinds.SceneActivate);
    const b = SessionProtocol.tryReadData<MatterBridgeSceneActivate>(sent[1]!, MatterBridgeDataKinds.SceneActivate);
    expect(a.payload?.correlationId).not.toBe(b.payload?.correlationId);
  });

  it("never throws when the publisher drops the frame (queue full / no session)", () => {
    const publisher = new FakeSessionPublisher();
    publisher.accept = false;
    const sink = new SessionSceneSink({ publisher });
    expect(() => sink.activate(SCENE, 1)).not.toThrow();
  });
});
