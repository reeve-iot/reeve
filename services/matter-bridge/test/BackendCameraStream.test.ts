import { createServer, type Server, type ServerResponse } from "node:http";
import type { AddressInfo } from "node:net";
import { setFlagsFromString } from "node:v8";
import { runInNewContext } from "node:vm";

import { describe, expect, it, vi } from "vitest";

import { BackendCameraStream } from "../src/bridge/BackendCameraStream.js";
import type { MediaTicket, MediaTicketSource } from "../src/bridge/MediaTicketSource.js";

const DEVICE = "2f7c1e90-0000-4000-8000-000000000001";
const BACKEND = "http://192.0.2.10:8080";
const TOKEN = "rwt_the-bridge-gateway-credential";

function ticketSource(ticket: Partial<MediaTicket> = {}): MediaTicketSource & { calls: number } {
  const source = {
    calls: 0,
    request: async (): Promise<MediaTicket> => {
      source.calls += 1;
      return {
        ticket: "a-signed-opaque-ticket",
        streamPath: "/media/matter-bridge/stream",
        expiresAtUtc: undefined,
        ...ticket,
      };
    },
  };
  return source;
}

function bodyOf(...chunks: string[]): ReadableStream<Uint8Array> {
  const encoder = new TextEncoder();
  return new ReadableStream<Uint8Array>({
    start(controller) {
      for (const chunk of chunks) {
        controller.enqueue(encoder.encode(chunk));
      }
      controller.close();
    },
  });
}

function okResponse(...chunks: string[]): Response {
  return new Response(bodyOf(...chunks), { status: 200, headers: { "content-type": "video/mp4" } });
}

async function collect(chunks: AsyncIterable<Uint8Array>): Promise<string> {
  const decoder = new TextDecoder();
  let text = "";
  for await (const chunk of chunks) {
    text += decoder.decode(chunk, { stream: true });
  }
  return text + decoder.decode();
}

describe("BackendCameraStream", () => {
  it("presents both credentials as headers and puts neither in the URL", async () => {
    const fetchImpl = vi.fn(async (_url: string, _init: RequestInit) => okResponse("moof"));
    const stream = new BackendCameraStream({
      tickets: ticketSource(),
      backendUrl: BACKEND,
      gatewayToken: TOKEN,
      fetchImpl: fetchImpl as unknown as typeof fetch,
    });

    const handle = await stream.open(DEVICE, 1);
    await collect(handle.chunks);

    const [url, init] = fetchImpl.mock.calls[0]!;
    const headers = new Headers(init.headers);
    expect(headers.get("authorization")).toBe(`Bearer ${TOKEN}`);
    expect(headers.get("x-reeve-media-ticket")).toBe("a-signed-opaque-ticket");
    expect(url).toBe(`${BACKEND}/media/matter-bridge/stream`);
    expect(url).not.toContain("ticket");
    expect(url).not.toContain("rwt_");
  });

  it("fetches the path the backend named rather than one composed here", async () => {
    const fetchImpl = vi.fn(async (_url: string, _init: RequestInit) => okResponse("moof"));
    const stream = new BackendCameraStream({
      tickets: ticketSource({ streamPath: "/media/matter-bridge/stream/v2" }),
      backendUrl: BACKEND,
      gatewayToken: TOKEN,
      fetchImpl: fetchImpl as unknown as typeof fetch,
    });

    await stream.open(DEVICE, 1);

    expect(fetchImpl.mock.calls[0]?.[0]).toBe(`${BACKEND}/media/matter-bridge/stream/v2`);
  });

  it.each([
    ["an absolute URL on another host", "http://192.0.2.99/steal"],
    ["a protocol-relative authority", "//192.0.2.99/steal"],
    ["a path that climbs out of the origin", "/media/../../steal"],
    ["a relative path with no root", "media/matter-bridge/stream"],
    ["an empty path", ""],
  ])("refuses %s without ever sending the bearer", async (_name, streamPath) => {
    const fetchImpl = vi.fn(async (_url: string, _init: RequestInit) => okResponse("moof"));
    const stream = new BackendCameraStream({
      tickets: ticketSource({ streamPath }),
      backendUrl: BACKEND,
      gatewayToken: TOKEN,
      fetchImpl: fetchImpl as unknown as typeof fetch,
    });

    await expect(stream.open(DEVICE, 1)).rejects.toThrow(/stream path/i);
    expect(fetchImpl).not.toHaveBeenCalled();
  });

  it("fails before minting a ticket when no backend URL is configured", async () => {
    const tickets = ticketSource();
    const fetchImpl = vi.fn(async (_url: string, _init: RequestInit) => okResponse("moof"));
    const stream = new BackendCameraStream({
      tickets,
      backendUrl: undefined,
      gatewayToken: TOKEN,
      fetchImpl: fetchImpl as unknown as typeof fetch,
    });

    await expect(stream.open(DEVICE, 1)).rejects.toThrow(/REEVE_BACKEND_URL/);
    expect(tickets.calls).toBe(0);
    expect(fetchImpl).not.toHaveBeenCalled();
  });

  it("surfaces a refusal from the route as an error naming the status", async () => {
    const fetchImpl = vi.fn(async (_url: string, _init: RequestInit) => new Response("ticket-invalid", { status: 403 }));
    const stream = new BackendCameraStream({
      tickets: ticketSource(),
      backendUrl: BACKEND,
      gatewayToken: TOKEN,
      fetchImpl: fetchImpl as unknown as typeof fetch,
    });

    await expect(stream.open(DEVICE, 1)).rejects.toThrow(/403/);
  });

  it("yields the body in the chunks it arrived in", async () => {
    const fetchImpl = vi.fn(async (_url: string, _init: RequestInit) => okResponse("ftyp", "moof", "mdat"));
    const stream = new BackendCameraStream({
      tickets: ticketSource(),
      backendUrl: BACKEND,
      gatewayToken: TOKEN,
      fetchImpl: fetchImpl as unknown as typeof fetch,
    });

    const handle = await stream.open(DEVICE, 1);
    await expect(collect(handle.chunks)).resolves.toBe("ftypmoofmdat");
  });

  it("aborts the request when the session is closed", async () => {
    let observed: AbortSignal | undefined;
    const fetchImpl = vi.fn(async (_url: string, init: RequestInit) => {
      observed = init.signal ?? undefined;
      return okResponse("moof");
    });
    const stream = new BackendCameraStream({
      tickets: ticketSource(),
      backendUrl: BACKEND,
      gatewayToken: TOKEN,
      fetchImpl: fetchImpl as unknown as typeof fetch,
    });

    const handle = await stream.open(DEVICE, 1);
    expect(observed?.aborted).toBe(false);
    handle.close();
    expect(observed?.aborted).toBe(true);
  });

  it("aborts a pending backend request when the session is revoked", async () => {
    const revoked = new AbortController();
    let notifyFetch!: () => void;
    const fetching = new Promise<void>((resolve) => (notifyFetch = resolve));
    const fetchImpl = vi.fn((_url: string, init: RequestInit) => new Promise<Response>((_resolve, reject) => {
      init.signal!.addEventListener("abort", () => reject(init.signal!.reason), { once: true });
      notifyFetch();
    }));
    const stream = new BackendCameraStream({
      tickets: ticketSource(),
      backendUrl: BACKEND,
      gatewayToken: TOKEN,
      fetchImpl: fetchImpl as unknown as typeof fetch,
    });

    const outcome = expect(stream.open(DEVICE, 1, revoked.signal)).rejects.toThrow(/abort/i);
    await fetching;
    revoked.abort();
    await outcome;
  });

  it("does not dial the backend when the ticket was refused", async () => {
    const fetchImpl = vi.fn(async (_url: string, _init: RequestInit) => okResponse("moof"));
    const stream = new BackendCameraStream({
      tickets: { request: () => Promise.reject(new Error("This device has no camera media.")) },
      backendUrl: BACKEND,
      gatewayToken: TOKEN,
      fetchImpl: fetchImpl as unknown as typeof fetch,
    });

    await expect(stream.open(DEVICE, 1)).rejects.toThrow("This device has no camera media.");
    expect(fetchImpl).not.toHaveBeenCalled();
  });

  it("refuses a backend URL that is not http(s)", async () => {
    const fetchImpl = vi.fn(async (_url: string, _init: RequestInit) => okResponse("moof"));
    const stream = new BackendCameraStream({
      tickets: ticketSource(),
      backendUrl: "ws://192.0.2.10:8080",
      gatewayToken: TOKEN,
      fetchImpl: fetchImpl as unknown as typeof fetch,
    });

    await expect(stream.open(DEVICE, 1)).rejects.toThrow(/http/i);
    expect(fetchImpl).not.toHaveBeenCalled();
  });
  it("keeps the pull alive while its body is unread, even after a garbage collection", async () => {
    let served: ServerResponse | undefined;
    const server: Server = createServer((_req, res) => {
      res.writeHead(200, { "content-type": "video/mp4" });
      res.flushHeaders();
      served = res;
    });
    const pushChunk = (): Promise<void> =>
      new Promise<void>((resolve) => served!.write(Buffer.alloc(512, 0x6d), () => resolve()));
    await new Promise<void>((resolve) => server.listen(0, "127.0.0.1", resolve));
    const { port } = server.address() as AddressInfo;
    setFlagsFromString("--expose-gc");
    const collectGarbage = runInNewContext("gc") as () => void;

    try {
      const stream = new BackendCameraStream({
        tickets: ticketSource(),
        backendUrl: `http://127.0.0.1:${port}`,
        gatewayToken: TOKEN,
      });
      const handle = await stream.open(DEVICE, 1);

      for (let round = 0; round < 3; round += 1) {
        collectGarbage();
        await pushChunk();
      }

      const reader = handle.chunks[Symbol.asyncIterator]();
      const first = await reader.next();
      handle.close();
      expect(first.done).toBe(false);
      expect(first.value?.length ?? 0).toBeGreaterThan(0);
    } finally {
      server.closeAllConnections();
      await new Promise<void>((resolve) => server.close(() => resolve()));
    }
  });
});
