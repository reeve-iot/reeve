import type { MatterBridgeCommissioningState, MatterBridgeFabricDescriptor } from "../../src/protocol/index.js";

const wait = (ms: number): Promise<void> => new Promise((r) => setTimeout(r, ms));

interface ReadyBody {
  ready: boolean;
  devices: string[];
  sessions: number;
}

interface StateBody {
  sessions: number;
  commissioning: MatterBridgeCommissioningState | null;
  fabrics: MatterBridgeFabricDescriptor[];
  recordedCount: number;
}

interface RecordedBody {
  count: number;
  commands: Array<Record<string, unknown>>;
}

export interface HarnessMediaTicket {
  correlationId?: string;
  logicalDeviceId?: string;
  fabricIndex?: number;
  ticket: string;
}

export interface HarnessMediaStream {
  path: string;
  queryString: string;
  bearerValid: boolean;
  ticketPresented: string | null;
  accept: string | null;
  logicalDeviceId: string | null;
  status: number;
  reason: string;
  bytesServed: number;
  fragmentsServed: number;
  closed: boolean;
}

export interface MediaBody {
  ticketRequests: HarnessMediaTicket[];
  streamRequests: HarnessMediaStream[];
  openStreams: number;
}

export class HarnessBackend {
  readonly #baseUrl: string;
  #devices: string[] = [];
  #fabrics: MatterBridgeFabricDescriptor[] = [];

  constructor(baseUrl = process.env["MATTER_E2E_CONTROL_URL"] || "http://127.0.0.1:8189") {
    this.#baseUrl = baseUrl.replace(/\/+$/, "");
  }

  async #get<T>(path: string): Promise<T> {
    const response = await fetch(`${this.#baseUrl}${path}`);
    if (!response.ok) {
      throw new Error(`GET ${path} → ${response.status}`);
    }
    return (await response.json()) as T;
  }

  async control(payload: Record<string, unknown>): Promise<void> {
    const response = await fetch(`${this.#baseUrl}/control`, {
      method: "POST",
      headers: { "content-type": "application/json" },
      body: JSON.stringify(payload),
    });
    if (!response.ok) {
      throw new Error(`POST /control ${JSON.stringify(payload)} → ${response.status}`);
    }
  }

  async waitForReady(timeoutMs = 60_000): Promise<void> {
    await this.#until(
      async () => {
        try {
          const body = await this.#get<ReadyBody>("/ready");
          this.#devices = body.devices ?? [];
          return body.ready === true && body.sessions > 0;
        } catch {
          return false;
        }
      },
      timeoutMs,
      "the fake backend and an established sidecar session",
    );
  }

  deviceIds(): string[] {
    return [...this.#devices];
  }

  async openWindowAndGetCode(opts: { freshAfter?: string; timeoutMs?: number } = {}): Promise<string> {
    const timeoutMs = opts.timeoutMs ?? 60_000;
    await this.control({ action: "open-window" });
    let code: string | undefined;
    let reAsked = 0;
    await this.#until(
      async () => {
        const state = (await this.#get<StateBody>("/state")).commissioning;
        const candidate = state?.manualPairingCode;
        if (state?.windowOpen === true && typeof candidate === "string" && candidate.length > 0) {
          if (opts.freshAfter !== undefined && candidate === opts.freshAfter) {
            if (reAsked++ % 8 === 0) {
              await this.control({ action: "open-window" });
            }
            return false;
          }
          code = candidate;
          return true;
        }
        return false;
      },
      timeoutMs,
      "a manualPairingCode in the bridge's commissioning state",
    );
    return code as string;
  }

  fabricCount(): number {
    return this.#fabrics.length;
  }

  async refresh(): Promise<void> {
    const state = await this.#get<StateBody>("/state");
    this.#fabrics = state.fabrics ?? [];
  }

  async waitForFabricCount(target: number, timeoutMs = 60_000): Promise<void> {
    await this.#until(
      async () => {
        await this.refresh();
        return this.#fabrics.length === target;
      },
      timeoutMs,
      `fabric list length=${target}`,
    );
  }

  async dumpRecorded(): Promise<Array<Record<string, unknown>>> {
    return (await this.#get<RecordedBody>("/recorded")).commands ?? [];
  }

  async waitForRecorded(
    pred: (cmd: Record<string, unknown>) => boolean,
    timeoutMs = 30_000,
  ): Promise<Array<Record<string, unknown>>> {
    const deadline = Date.now() + timeoutMs;
    let last: Array<Record<string, unknown>> = [];
    while (Date.now() < deadline) {
      last = await this.dumpRecorded();
      if (last.some(pred)) {
        return last;
      }
      await wait(500);
    }
    return last;
  }

  async media(): Promise<MediaBody> {
    const body = await this.#get<MediaBody>("/media");
    return {
      ticketRequests: body.ticketRequests ?? [],
      streamRequests: body.streamRequests ?? [],
      openStreams: body.openStreams ?? 0,
    };
  }

  async waitForMedia(pred: (media: MediaBody) => boolean, timeoutMs = 30_000): Promise<MediaBody> {
    const deadline = Date.now() + timeoutMs;
    let last: MediaBody = { ticketRequests: [], streamRequests: [], openStreams: 0 };
    while (Date.now() < deadline) {
      last = await this.media();
      if (pred(last)) {
        return last;
      }
      await wait(250);
    }
    return last;
  }

  async #until(pred: () => Promise<boolean>, timeoutMs: number, what: string): Promise<void> {
    const deadline = Date.now() + timeoutMs;
    while (Date.now() < deadline) {
      if (await pred()) {
        return;
      }
      await wait(250);
    }
    throw new Error(`timeout waiting for ${what} (${timeoutMs}ms)`);
  }
}
