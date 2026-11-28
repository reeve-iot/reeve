import { createServer } from "node:http";
import { randomUUID } from "node:crypto";
import { WebSocketServer } from "ws";

import { fragment, initSegment } from "./fmp4Source.mjs";

const CommandKinds = {
  ExposeSnapshot: "matterBridge.expose.snapshot",
  ExposeAdd: "matterBridge.expose.add",
  ExposeRemove: "matterBridge.expose.remove",
  State: "matterBridge.state",
  CommissioningRequest: "matterBridge.commissioning.request",
  CommandResponse: "matterBridge.command.response",
  SceneResponse: "matterBridge.scene.response",
  SnapshotResponse: "matterBridge.snapshot.response",
  MediaTicketResponse: "matterBridge.mediaTicket.response",
};

const DataKinds = {
  Commissioning: "matterBridgeCommissioning",
  FabricList: "matterBridgeFabricList",
  FabricEvent: "matterBridgeFabricEvent",
  CanonicalCommand: "matterBridgeCanonicalCommand",
  SceneActivate: "matterBridgeSceneActivate",
  SnapshotRequest: "matterBridgeSnapshotRequest",
  MediaTicketRequest: "matterBridgeMediaTicketRequest",
};

const ONE_PIXEL_JPEG_BASE64 =
  "/9j/4AAQSkZJRgABAQEAYABgAAD/2wBDAAgGBgcGBQgHBwcJCQgKDBQNDAsLDBkSEw8UHRofHh0a" +
  "HBwgJC4nICIsIxwcKDcpLDAxNDQ0Hyc5PTgyPC4zNDL/wAALCAABAAEBAREA/8QAFAABAAAAAAAA" +
  "AAAAAAAAAAAACf/EABQQAQAAAAAAAAAAAAAAAAAAAAD/2gAIAQEAAD8AKp//2Q==";

const MEDIA_STREAM_PATH = "/media/matter-bridge/stream";
const MEDIA_TICKET_HEADER = "x-reeve-media-ticket";
const MEDIA_TICKET_LIFETIME_MS = 10 * 60 * 1000;
const MEDIA_FRAGMENT_INTERVAL_MS = 100;

const ID = {
  light: "11110000-2222-3333-4444-555566660001",
  dimmable: "11110000-2222-3333-4444-555566660002",
  sensor: "11110000-2222-3333-4444-555566660003",
  lock: "11110000-2222-3333-4444-555566660004",
  cover: "11110000-2222-3333-4444-555566660005",
  camera: "11110000-2222-3333-4444-555566660006",
};

const cap = (key, kind, controllable = true, extra = {}) => ({
  key,
  kind,
  controllable,
  label: key,
  ...extra,
});

function initialState() {
  return {
    [ID.light]: { "light.isOn": { kind: "Toggle", toggle: false } },
    [ID.dimmable]: {
      "light.isOn": { kind: "Toggle", toggle: true },
      "light.brightness": { kind: "Number", number: 40 },
    },
    [ID.sensor]: { "sensor.temperature": { kind: "Number", number: 21.5 } },
    [ID.lock]: { "lock.lockState": { kind: "Enum", text: "unlocked" } },
    [ID.cover]: { "cover.position": { kind: "Number", number: 0 } },
    [ID.camera]: {
      "camera.streamState": { kind: "Text", text: "idle" },
      "camera.motion": { kind: "Toggle", toggle: false },
    },
  };
}

const DEVICE_TYPE = {
  [ID.light]: "Light",
  [ID.dimmable]: "Light",
  [ID.sensor]: "Sensor",
  [ID.lock]: "Lock",
  [ID.cover]: "Cover",
  [ID.camera]: "Camera",
};

const DESCRIPTOR = {
  [ID.light]: { deviceType: "Light", capabilities: [cap("light.isOn", "Toggle")] },
  [ID.dimmable]: {
    deviceType: "Light",
    capabilities: [
      cap("light.isOn", "Toggle"),
      cap("light.brightness", "Number", true, { unit: "percent", min: 0, max: 100 }),
    ],
  },
  [ID.sensor]: {
    deviceType: "Sensor",
    capabilities: [cap("sensor.temperature", "Number", false, { unit: "celsius" })],
  },
  [ID.lock]: {
    deviceType: "Lock",
    capabilities: [cap("lock.lockState", "Enum", true, { allowedTokens: ["locked", "unlocked"] })],
  },
  [ID.cover]: {
    deviceType: "Cover",
    capabilities: [
      cap("cover.position", "Number", true, { unit: "percent", min: 0, max: 100 }),
      cap("cover.state", "Enum", false, { allowedTokens: ["opening", "closing", "stopped"] }),
    ],
  },
  [ID.camera]: {
    deviceType: "Camera",
    capabilities: [cap("camera.streamState", "Text", false), cap("camera.motion", "Toggle", false)],
  },
};

const FRIENDLY_NAME = {
  [ID.light]: "E2E On/Off Light",
  [ID.dimmable]: "E2E Dimmable Light",
  [ID.sensor]: "E2E Temperature Sensor",
  [ID.lock]: "E2E Door Lock",
  [ID.cover]: "E2E Window Cover",
  [ID.camera]: "E2E Camera",
};

const frame = (type, payload) => ({ messageId: randomUUID(), type, payload });

const helloAck = (heartbeatSeconds) =>
  frame("helloAck", {
    protocol: { version: "1", minSupported: "1" },
    heartbeatSeconds,
    sessionId: randomUUID(),
  });

const command = (commandKind, record) =>
  frame("command", {
    commandKind,
    correlationId: randomUUID(),
    payloadJson: JSON.stringify(record),
  });

const ack = (ackedMessageId) => frame("ack", { ackedMessageId });

/**
 * Start the fake backend.
 *
 * @param {object} options
 * @param {string} options.instanceId  The `{instanceId}` path segment the bridge must connect to.
 * @param {string} options.token       The bearer token the bridge must present.
 * @param {number} [options.wsPort]    Gateway WS port (0 = ephemeral, for in-process tests).
 * @param {number} [options.httpPort]  Control-plane HTTP port (0 = ephemeral).
 * @param {number} [options.heartbeatSeconds] Negotiated heartbeat cadence sent in HELLO_ACK.
 * @returns {Promise<import("./fake-backend.d.mts").FakeBackend>}
 */
export async function startFakeBackend(options) {
  const instanceId = options.instanceId;
  const token = options.token;
  const heartbeatSeconds = options.heartbeatSeconds ?? 10;

  const state = initialState();
  const availability = Object.fromEntries(Object.values(ID).map((id) => [id, "Online"]));
  const recorded = [];
  const helloFrames = [];
  const snapshots = [];
  /** @type {Set<import("ws").WebSocket>} */
  const sessions = new Set();
  let rejectedConnections = 0;
  let framesSent = 0;
  let revision = 1;
  let sequence = 1;
  let commissioning;
  let fabrics = [];
  const mediaTicketRequests = [];
  const liveTickets = new Map();
  const mediaStreamRequests = [];
  const openStreams = new Set();
  let ticketSequence = 0;

  const log = (...args) => {
    if (process.env["MATTER_E2E_QUIET"] !== "1") {
      console.log("[fake-backend]", ...args);
    }
  };

  function sendTo(socket, envelope) {
    if (socket.readyState === socket.OPEN) {
      framesSent += 1;
      socket.send(JSON.stringify(envelope));
    }
  }

  function broadcast(envelope) {
    for (const socket of sessions) {
      sendTo(socket, envelope);
    }
  }

  function exposeSnapshotRecord() {
    return {
      devices: Object.values(ID).map((id) => ({
        logicalDeviceId: id,
        friendlyName: FRIENDLY_NAME[id],
        deviceType: DEVICE_TYPE[id],
        availability: availability[id],
        availabilityDescriptor: DESCRIPTOR[id],
        canonicalState: state[id],
      })),
      revision: revision++,
    };
  }

  function pushExposeSnapshot(socket) {
    const envelope = command(CommandKinds.ExposeSnapshot, exposeSnapshotRecord());
    if (socket === undefined) {
      broadcast(envelope);
    } else {
      sendTo(socket, envelope);
    }
  }

  function pushState(logicalDeviceId) {
    broadcast(
      command(CommandKinds.State, {
        logicalDeviceId,
        canonicalState: state[logicalDeviceId],
        timestamp: new Date().toISOString(),
        sequenceNumber: sequence++,
        availability: availability[logicalDeviceId],
      }),
    );
  }

  function applyCommand(logicalDeviceId, request) {
    for (const value of request?.values ?? []) {
      const current = (state[logicalDeviceId] ||= {});
      if (value.kind === "Toggle") {
        current[value.key] = { kind: "Toggle", toggle: value.boolValue ?? false };
      } else if (value.kind === "Number") {
        current[value.key] = { kind: "Number", number: value.numberValue ?? 0 };
      } else if (value.kind === "Enum" || value.kind === "OpenEnum" || value.kind === "Text") {
        current[value.key] = { kind: value.kind, text: value.tokenValue ?? value.textValue ?? "" };
      }
    }
  }

  function onData(socket, dataKind, payload) {
    switch (dataKind) {
      case DataKinds.CanonicalCommand: {
        const { correlationId, logicalDeviceId, fabricIndex, request } = payload ?? {};
        recorded.push({ kind: "canonical", correlationId, logicalDeviceId, fabricIndex, request });
        log(`canonical command device=${logicalDeviceId} ${JSON.stringify(request?.values)}`);
        applyCommand(logicalDeviceId, request);
        sendTo(
          socket,
          command(CommandKinds.CommandResponse, {
            correlationId,
            success: true,
            status: "Accepted",
            durationMs: 1,
          }),
        );
        pushState(logicalDeviceId);
        return;
      }
      case DataKinds.SceneActivate: {
        const { correlationId, sceneId, fabricIndex } = payload ?? {};
        recorded.push({ kind: "scene", correlationId, sceneId, fabricIndex });
        sendTo(
          socket,
          command(CommandKinds.SceneResponse, {
            correlationId,
            success: true,
            status: "Accepted",
            durationMs: 1,
          }),
        );
        return;
      }
      case DataKinds.SnapshotRequest: {
        const { correlationId, logicalDeviceId, fabricIndex } = payload ?? {};
        recorded.push({ kind: "snapshot", correlationId, logicalDeviceId, fabricIndex });
        sendTo(
          socket,
          command(CommandKinds.SnapshotResponse, {
            correlationId,
            success: true,
            dataBase64: ONE_PIXEL_JPEG_BASE64,
          }),
        );
        return;
      }
      case DataKinds.MediaTicketRequest: {
        const { correlationId, logicalDeviceId, fabricIndex } = payload ?? {};
        const ticket = `harness-media-ticket-${++ticketSequence}-${randomUUID()}`;
        const expiresAtUtc = new Date(Date.now() + MEDIA_TICKET_LIFETIME_MS).toISOString();
        liveTickets.set(ticket, { logicalDeviceId, fabricIndex, expiresAtUtc });
        mediaTicketRequests.push({ correlationId, logicalDeviceId, fabricIndex, ticket });
        recorded.push({ kind: "mediaTicket", correlationId, logicalDeviceId, fabricIndex });
        log(`media ticket issued device=${logicalDeviceId} fabric=${fabricIndex}`);
        sendTo(
          socket,
          command(CommandKinds.MediaTicketResponse, {
            correlationId,
            success: true,
            ticket,
            streamPath: MEDIA_STREAM_PATH,
            expiresAtUtc,
          }),
        );
        return;
      }
      case DataKinds.Commissioning:
        commissioning = payload;
        log(`commissioning windowOpen=${payload?.windowOpen} code=${payload?.manualPairingCode ?? "-"}`);
        return;
      case DataKinds.FabricList:
        fabrics = Array.isArray(payload?.fabrics) ? payload.fabrics : [];
        log(`fabric list length=${fabrics.length}`);
        return;
      case DataKinds.FabricEvent:
        recorded.push({ kind: "fabricEvent", change: payload?.change, fabric: payload?.fabric });
        return;
      default:
        return;
    }
  }

  function onFrame(socket, envelope) {
    switch (envelope.type) {
      case "hello": {
        helloFrames.push(envelope.payload);
        sessions.add(socket);
        sendTo(socket, helloAck(heartbeatSeconds));
        log(`session established instance=${envelope.payload?.instanceId}`);
        return;
      }
      case "snapshot": {
        snapshots.push(envelope.payload);
        pushExposeSnapshot(socket);
        for (const id of Object.values(ID)) {
          pushState(id);
        }
        return;
      }
      case "data": {
        sendTo(socket, ack(envelope.messageId));
        onData(socket, envelope.dataKind, envelope.payload);
        return;
      }
      case "heartbeat":
        return;
      case "commandResponse":
      case "ack":
        return;
      default:
        log(`unhandled frame type=${envelope.type}`);
        return;
    }
  }

  const wsHttp = createServer();
  const wss = new WebSocketServer({ noServer: true });
  const expectedPath = `/ws/workloads/${instanceId}`;

  wsHttp.on("upgrade", (request, socket, head) => {
    const authorization = request.headers["authorization"];
    const path = (request.url ?? "").split("?")[0];
    if (authorization !== `Bearer ${token}` || path !== expectedPath) {
      rejectedConnections += 1;
      log(`rejected upgrade path=${path} authorized=${authorization === `Bearer ${token}`}`);
      socket.write("HTTP/1.1 401 Unauthorized\r\nConnection: close\r\n\r\n");
      socket.destroy();
      return;
    }
    wss.handleUpgrade(request, socket, head, (ws) => {
      ws.on("message", (raw) => {
        let envelope;
        try {
          envelope = JSON.parse(raw.toString());
        } catch {
          console.error("[fake-backend] non-JSON session frame");
          return;
        }
        if (envelope === null || typeof envelope !== "object" || typeof envelope.messageId !== "string") {
          console.error("[fake-backend] malformed session frame");
          return;
        }
        try {
          onFrame(ws, envelope);
        } catch (error) {
          console.error("[fake-backend] frame handling failed", error);
        }
      });
      ws.on("close", () => {
        sessions.delete(ws);
        log("session closed");
      });
      ws.on("error", (error) => console.error("[fake-backend] socket error", error));
    });
  });

  function handleControl(payload) {
    const action = payload?.action;
    if (action === "open-window") {
      broadcast(command(CommandKinds.CommissioningRequest, { action: "open-window" }));
      log("forwarded open-window commissioning request");
      return { forwarded: "open-window" };
    }
    if (action === "remove-fabric") {
      broadcast(
        command(CommandKinds.CommissioningRequest, {
          action: "remove-fabric",
          fabricIndex: payload.fabricIndex,
        }),
      );
      log(`forwarded remove-fabric fabricIndex=${payload.fabricIndex}`);
      return { forwarded: "remove-fabric", fabricIndex: payload.fabricIndex };
    }
    if (action === "set-availability") {
      availability[payload.logicalDeviceId] = payload.availability;
      pushExposeSnapshot();
      pushState(payload.logicalDeviceId);
      log(`reachability flip ${payload.logicalDeviceId} -> ${payload.availability}`);
      return { forwarded: "set-availability" };
    }
    return { error: `unknown control action: ${String(action)}` };
  }

  function handleMediaStream(request, response) {
    const [path, query] = (request.url ?? "").split("?");
    const presented = request.headers[MEDIA_TICKET_HEADER];
    const authorization = request.headers["authorization"];
    const record = {
      path,
      queryString: query ?? "",
      bearerValid: authorization === `Bearer ${token}`,
      ticketPresented: typeof presented === "string" ? presented : null,
      accept: request.headers["accept"] ?? null,
      logicalDeviceId: null,
      status: 0,
      reason: "",
      bytesServed: 0,
      fragmentsServed: 0,
      closed: false,
    };
    mediaStreamRequests.push(record);

    const refuse = (status, reason) => {
      record.status = status;
      record.reason = reason;
      record.closed = true;
      response.writeHead(status, { "content-type": "text/plain" });
      response.end(reason);
      log(`media stream refused ${status} ${reason}`);
    };

    if (authorization === undefined) {
      return refuse(401, "missing-credential");
    }
    if (!record.bearerValid) {
      return refuse(401, "invalid-credential");
    }
    if (record.ticketPresented === null) {
      return refuse(403, "ticket-missing");
    }
    const grant = liveTickets.get(record.ticketPresented);
    if (grant === undefined) {
      return refuse(403, "ticket-invalid");
    }
    record.logicalDeviceId = grant.logicalDeviceId;
    record.status = 200;
    record.reason = "streaming";

    response.writeHead(200, { "content-type": "video/mp4", "cache-control": "no-store" });

    let sequenceNumber = 0;
    const stream = { record, stop: () => {} };
    openStreams.add(stream);

    const write = (bytes) => {
      record.bytesServed += bytes.length;
      response.write(bytes);
    };

    write(initSegment());

    const timer = setInterval(() => {
      if (response.writableNeedDrain === true) {
        return;
      }
      sequenceNumber += 1;
      record.fragmentsServed = sequenceNumber;
      write(fragment(sequenceNumber));
    }, MEDIA_FRAGMENT_INTERVAL_MS);
    timer.unref?.();

    const finish = (why) => {
      if (record.closed) {
        return;
      }
      record.closed = true;
      record.reason = why;
      clearInterval(timer);
      openStreams.delete(stream);
      log(`media stream ended (${why}) bytes=${record.bytesServed} fragments=${record.fragmentsServed}`);
    };
    stream.stop = () => {
      finish("harness-shutdown");
      response.end();
    };

    response.on("close", () => finish("client-closed"));
    response.on("error", () => finish("socket-error"));
    log(`media stream opened device=${grant.logicalDeviceId}`);
  }

  function readBody(request) {
    return new Promise((resolve) => {
      let body = "";
      request.on("data", (chunk) => (body += chunk));
      request.on("end", () => {
        try {
          resolve(body ? JSON.parse(body) : {});
        } catch {
          resolve({});
        }
      });
    });
  }

  const controlHttp = createServer(async (request, response) => {
    const send = (status, body) => {
      response.writeHead(status, { "content-type": "application/json" });
      response.end(JSON.stringify(body));
    };
    try {
      const path = (request.url ?? "").split("?")[0];
      if (path === MEDIA_STREAM_PATH) {
        if (request.method !== "GET") {
          return send(405, { error: "method not allowed" });
        }
        return handleMediaStream(request, response);
      }
      if (request.method === "GET" && path === "/media") {
        return send(200, {
          ticketRequests: mediaTicketRequests,
          streamRequests: mediaStreamRequests,
          openStreams: openStreams.size,
        });
      }
      if (request.method === "GET" && path === "/ready") {
        return send(200, { ready: true, devices: Object.values(ID), sessions: sessions.size });
      }
      if (request.method === "GET" && path === "/state") {
        return send(200, {
          sessions: sessions.size,
          commissioning: commissioning ?? null,
          fabrics,
          recordedCount: recorded.length,
        });
      }
      if (request.method === "GET" && path === "/recorded") {
        return send(200, { count: recorded.length, commands: recorded });
      }
      if (request.method === "POST" && path === "/control") {
        const result = handleControl(await readBody(request));
        return send(result.error ? 400 : 200, result);
      }
      return send(404, { error: "not found" });
    } catch (error) {
      return send(500, { error: String(error?.message ?? error) });
    }
  });

  const listen = (server, port) =>
    new Promise((resolve, reject) => {
      server.once("error", reject);
      server.listen(port, "0.0.0.0", () => resolve(server.address().port));
    });

  const wsPort = await listen(wsHttp, options.wsPort ?? 0);
  const httpPort = await listen(controlHttp, options.httpPort ?? 0);
  log(`gateway ws://127.0.0.1:${wsPort}${expectedPath} — control http://127.0.0.1:${httpPort}`);

  return {
    wsUrl: `ws://127.0.0.1:${wsPort}`,
    httpUrl: `http://127.0.0.1:${httpPort}`,
    wsPort,
    httpPort,
    deviceIds: () => Object.values(ID),
    sessionCount: () => sessions.size,
    rejectedConnections: () => rejectedConnections,
    framesSent: () => framesSent,
    helloFrames: () => [...helloFrames],
    snapshots: () => [...snapshots],
    recorded: () => [...recorded],
    commissioning: () => commissioning,
    fabrics: () => [...fabrics],
    mediaTicketRequests: () => [...mediaTicketRequests],
    mediaStreamRequests: () => [...mediaStreamRequests],
    openStreamCount: () => openStreams.size,
    async close() {
      for (const stream of [...openStreams]) {
        stream.stop();
      }
      for (const socket of sessions) {
        socket.close(1000, "harness shutting down");
      }
      sessions.clear();
      wss.close();
      await Promise.all([
        new Promise((resolve) => wsHttp.close(() => resolve(undefined))),
        new Promise((resolve) => controlHttp.close(() => resolve(undefined))),
      ]);
    },
  };
}

if (process.argv[1] !== undefined && import.meta.url === `file://${process.argv[1]}`) {
  const instanceId = process.env["MATTER_E2E_INSTANCE_ID"];
  const token = process.env["MATTER_E2E_WORKLOAD_TOKEN"];
  if (!instanceId || !token) {
    console.error(
      "[fake-backend] MATTER_E2E_INSTANCE_ID and MATTER_E2E_WORKLOAD_TOKEN are required " +
        "(they must match the sidecar's REEVE_GATEWAY_URL + REEVE_WORKLOAD_TOKEN).",
    );
    process.exit(2);
  }
  const backend = await startFakeBackend({
    instanceId,
    token,
    wsPort: Number(process.env["MATTER_E2E_GATEWAY_PORT"] ?? 8188),
    httpPort: Number(process.env["MATTER_E2E_CONTROL_PORT"] ?? 8189),
  });
  const shutdown = () => {
    void backend.close().then(() => process.exit(0));
  };
  process.on("SIGTERM", shutdown);
  process.on("SIGINT", shutdown);
}
