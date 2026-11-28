import type { ServerNode } from "@matter/main";
import { Status, StatusResponseError } from "@matter/main/types";
import { FabricManager } from "@matter/protocol";
import { afterEach, describe, expect, it, vi } from "vitest";

import { MatterRequestorSignaller } from "../src/matter/RequestorSignaller.js";

const TARGET = { webRtcSessionId: 9, fabricIndex: 1, peerNodeId: 5n, peerEndpointId: 3 };

const REQUESTOR_COMMANDS = ["offer", "answer", "iceCandidates", "end"];

const script = vi.hoisted(() => ({
  calls: [] as string[],
  outcomes: {} as Record<string, Array<Error | undefined>>,
}));

vi.mock("@matter/protocol", async (importOriginal) => {
  const original = await importOriginal<typeof import("@matter/protocol")>();
  class ScriptedInteraction {
    async *invoke(request: { invokeRequests: Array<{ commandPath: { commandId: number } }> }) {
      const command = REQUESTOR_COMMANDS[request.invokeRequests[0]!.commandPath.commandId]!;
      script.calls.push(command);
      const outcome = script.outcomes[command]?.shift();
      if (outcome !== undefined) throw outcome;
      yield [{ kind: "cmd-status", status: 0 }];
    }
    async close() {}
  }
  return { ...original, ClientInteraction: ScriptedInteraction };
});

function scriptedNode(outcomes: Record<string, Array<Error | undefined>>) {
  script.calls.length = 0;
  script.outcomes = outcomes;
  const env = {
    get: (type: unknown) =>
      type === FabricManager ? { has: () => true } : { for: () => ({ exchangeProvider: {} }) },
  };
  return { node: { env } as unknown as ServerNode, calls: script.calls };
}

const unknownSession = () => new StatusResponseError("no such session", Status.NotFound);

describe("MatterRequestorSignaller", () => {
  afterEach(() => vi.restoreAllMocks());

  it("retries an Answer the controller refuses as NOT_FOUND until it knows the session", async () => {
    const { node, calls } = scriptedNode({ answer: [unknownSession(), unknownSession(), undefined] });
    const egress = new MatterRequestorSignaller({ node, notFoundBackoffMs: [0, 0, 0, 0] }).forSession(TARGET);

    await expect(egress.answer("v=0")).resolves.toBeUndefined();

    expect(calls).toEqual(["answer", "answer", "answer"]);
  });

  it("fails the Answer, with a log, when the controller still does not know the session after the backoff", async () => {
    const warn = vi.spyOn(console, "warn").mockImplementation(() => undefined);
    const { node, calls } = scriptedNode({ answer: [unknownSession(), unknownSession(), unknownSession()] });
    const egress = new MatterRequestorSignaller({ node, notFoundBackoffMs: [0, 0] }).forSession(TARGET);

    await expect(egress.answer("v=0")).rejects.toThrow(/no such session/);

    expect(calls).toEqual(["answer", "answer", "answer"]);
    expect(warn).toHaveBeenCalledWith(
      "[matter-bridge] bridge.webrtc_requestor_invoke_failed",
      expect.objectContaining({ command: "answer", attempts: 3 }),
    );
  });

  it("does not retry a refusal other than NOT_FOUND, and keeps swallowing it", async () => {
    vi.spyOn(console, "warn").mockImplementation(() => undefined);
    const { node, calls } = scriptedNode({ answer: [new StatusResponseError("busy", Status.Busy)] });
    const egress = new MatterRequestorSignaller({ node, notFoundBackoffMs: [0, 0] }).forSession(TARGET);

    await expect(egress.answer("v=0")).resolves.toBeUndefined();

    expect(calls).toEqual(["answer"]);
  });

  it("does not retry commands that follow the Answer, because the session is known by then", async () => {
    vi.spyOn(console, "warn").mockImplementation(() => undefined);
    const { node, calls } = scriptedNode({ iceCandidates: [unknownSession()] });
    const egress = new MatterRequestorSignaller({ node, notFoundBackoffMs: [0, 0] }).forSession(TARGET);

    await expect(egress.iceCandidates([{ candidate: "", sdpMid: null, sdpmLineIndex: null }])).resolves.toBeUndefined();

    expect(calls).toEqual(["iceCandidates"]);
  });

  it("does not retry the Answer to a re-offer, because the session was known by the first one", async () => {
    vi.spyOn(console, "warn").mockImplementation(() => undefined);
    const { node, calls } = scriptedNode({ answer: [undefined, unknownSession()] });
    const egress = new MatterRequestorSignaller({ node, notFoundBackoffMs: [0, 0] }).forSession(TARGET);

    await egress.answer("v=0");
    await expect(egress.answer("v=0 again")).resolves.toBeUndefined();

    expect(calls).toEqual(["answer", "answer"]);
  });

  it("stops retrying, and leaves no timer pending, once the session has ended", async () => {
    vi.spyOn(console, "warn").mockImplementation(() => undefined);
    const { node, calls } = scriptedNode({ answer: [unknownSession(), unknownSession()] });
    const ended = new AbortController();
    const egress = new MatterRequestorSignaller({ node, notFoundBackoffMs: [600_000, 600_000] }).forSession(
      TARGET,
      ended.signal,
    );

    const push = egress.answer("v=0");
    await vi.waitFor(() => expect(calls).toEqual(["answer"]));
    ended.abort();

    await expect(push).resolves.toBeUndefined();
    expect(calls).toEqual(["answer"]);
  });

  it("sends nothing for an Answer whose session had already ended, but still delivers End", async () => {
    const { node, calls } = scriptedNode({});
    const ended = new AbortController();
    ended.abort();
    const egress = new MatterRequestorSignaller({ node, notFoundBackoffMs: [0] }).forSession(TARGET, ended.signal);

    await egress.answer("v=0");
    await egress.end(1);

    expect(calls).toEqual(["end"]);
  });
});
