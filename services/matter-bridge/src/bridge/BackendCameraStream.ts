import type { MediaTicketSource } from "./MediaTicketSource.js";

export const MEDIA_TICKET_HEADER = "X-Reeve-Media-Ticket";

export interface CameraStreamHandle {
  readonly chunks: AsyncIterable<Uint8Array>;
  close(): void;
}

export interface CameraStreamPort {
  open(logicalDeviceId: string, fabricIndex: number, signal?: AbortSignal): Promise<CameraStreamHandle>;
}

export interface BackendCameraStreamOptions {
  readonly tickets: MediaTicketSource;
  readonly backendUrl: string | undefined;
  readonly gatewayToken: string;
  readonly fetchImpl?: typeof fetch;
}

export class BackendCameraStream implements CameraStreamPort {
  readonly #tickets: MediaTicketSource;
  readonly #backendUrl: string | undefined;
  readonly #gatewayToken: string;
  readonly #fetch: typeof fetch;

  constructor(opts: BackendCameraStreamOptions) {
    this.#tickets = opts.tickets;
    this.#backendUrl = opts.backendUrl;
    this.#gatewayToken = opts.gatewayToken;
    this.#fetch = opts.fetchImpl ?? fetch;
  }

  async open(logicalDeviceId: string, fabricIndex = 0, signal?: AbortSignal): Promise<CameraStreamHandle> {
    const backend = this.#requireBackendUrl();

    signal?.throwIfAborted();
    const ticket = await this.#tickets.request(logicalDeviceId, fabricIndex);
    signal?.throwIfAborted();
    const url = resolveStreamUrl(backend, ticket.streamPath);

    const abort = new AbortController();
    let response: Response;
    try {
      response = await this.#fetch(url.toString(), {
        method: "GET",
        headers: {
          authorization: `Bearer ${this.#gatewayToken}`,
          [MEDIA_TICKET_HEADER]: ticket.ticket,
          accept: "video/mp4",
        },
        signal: signal === undefined ? abort.signal : AbortSignal.any([signal, abort.signal]),
      });
    } catch (error) {
      throw new Error(
        `The backend did not answer the media request for ${logicalDeviceId}: ${describe(error)}`,
      );
    }

    if (!response.ok) {
      const reason = await readReason(response);
      abort.abort();
      throw new Error(
        `The backend refused the media request for ${logicalDeviceId}: ${response.status}${reason}`,
      );
    }

    if (response.body === null) {
      abort.abort();
      throw new Error(`The backend answered the media request for ${logicalDeviceId} with no body.`);
    }

    return new FetchedCameraStream(response.body.getReader(), abort);
  }

  #requireBackendUrl(): URL {
    if (this.#backendUrl === undefined || this.#backendUrl.length === 0) {
      throw new Error(
        "No backend URL is configured, so camera media cannot be fetched. Set REEVE_BACKEND_URL.",
      );
    }
    let parsed: URL;
    try {
      parsed = new URL(this.#backendUrl);
    } catch {
      throw new Error(`REEVE_BACKEND_URL is not a usable URL: '${this.#backendUrl}'.`);
    }
    if (parsed.protocol !== "http:" && parsed.protocol !== "https:") {
      throw new Error(
        `REEVE_BACKEND_URL must be http or https, not '${parsed.protocol}' — media is fetched over HTTP.`,
      );
    }
    return parsed;
  }
}

export function resolveStreamUrl(backend: URL, streamPath: string): URL {
  const rejected = (why: string): never => {
    throw new Error(`Refusing the backend's stream path '${streamPath}': ${why}.`);
  };

  if (streamPath.length === 0 || !streamPath.startsWith("/") || streamPath.startsWith("//")) {
    return rejected("it is not a rooted path within the backend's own origin");
  }
  if (hasUpwardSegment(streamPath)) {
    return rejected("it climbs out of the path it names");
  }

  let candidate: URL;
  try {
    candidate = new URL(streamPath, backend);
  } catch {
    return rejected("it is not a usable path");
  }
  if (candidate.origin !== backend.origin) {
    return rejected(`it resolves to ${candidate.origin} rather than ${backend.origin}`);
  }
  return candidate;
}

function hasUpwardSegment(path: string): boolean {
  return path
    .split("/")
    .some((segment) => segment === ".." || segment.toLowerCase() === "%2e%2e");
}

async function readReason(response: Response): Promise<string> {
  try {
    const text = (await response.text()).trim();
    return text.length === 0 ? "" : ` (${text.slice(0, 120)})`;
  } catch {
    return "";
  }
}

function describe(error: unknown): string {
  return error instanceof Error ? error.message : String(error);
}

class FetchedCameraStream implements CameraStreamHandle {
  readonly #reader: ReadableStreamDefaultReader<Uint8Array>;
  readonly #abort: AbortController;

  constructor(reader: ReadableStreamDefaultReader<Uint8Array>, abort: AbortController) {
    this.#reader = reader;
    this.#abort = abort;
  }

  get chunks(): AsyncIterable<Uint8Array> {
    const reader = this.#reader;
    return {
      async *[Symbol.asyncIterator](): AsyncIterator<Uint8Array> {
        try {
          for (;;) {
            const { done, value } = await reader.read();
            if (done) {
              return;
            }
            if (value !== undefined) {
              yield value;
            }
          }
        } finally {
          reader.releaseLock();
        }
      },
    };
  }

  close(): void {
    if (!this.#abort.signal.aborted) {
      this.#abort.abort();
    }
  }
}
