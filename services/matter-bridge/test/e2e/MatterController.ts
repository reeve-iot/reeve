import { WebSocket } from "ws";

interface Pending {
  resolve: (value: unknown) => void;
  reject: (reason: Error) => void;
}

export class MatterController {
  #ws: WebSocket | undefined;
  #seq = 0;
  readonly #pending = new Map<string, Pending>();
  #serverInfo: Record<string, unknown> | undefined;
  readonly #url: string;

  constructor(url = "ws://127.0.0.1:5580/ws") {
    this.#url = url;
  }

  async connect(timeoutMs = 60_000): Promise<void> {
    const ws = new WebSocket(this.#url);
    this.#ws = ws;
    await new Promise<void>((resolve, reject) => {
      const timer = setTimeout(() => reject(new Error(`ws connect timeout ${this.#url}`)), timeoutMs);
      ws.on("open", () => {
        clearTimeout(timer);
        resolve();
      });
      ws.on("error", (e) => {
        clearTimeout(timer);
        reject(e instanceof Error ? e : new Error(String(e)));
      });
    });

    ws.on("message", (data) => this.#onMessage(data.toString()));
    await new Promise<void>((resolve) => {
      const check = (): void => {
        if (this.#serverInfo !== undefined) {
          resolve();
          return;
        }
        setTimeout(check, 50);
      };
      check();
    });
  }

  get serverInfo(): Record<string, unknown> | undefined {
    return this.#serverInfo;
  }

  #onMessage(raw: string): void {
    let msg: Record<string, unknown>;
    try {
      msg = JSON.parse(raw) as Record<string, unknown>;
    } catch {
      return;
    }
    if (this.#serverInfo === undefined && "fabric_id" in msg && !("message_id" in msg)) {
      this.#serverInfo = msg;
      return;
    }
    const id = msg["message_id"] as string | undefined;
    if (id === undefined) {
      return;
    }
    const pending = this.#pending.get(id);
    if (pending === undefined) {
      return;
    }
    this.#pending.delete(id);
    if ("error_code" in msg) {
      pending.reject(new Error(`matter-server error ${String(msg["error_code"])}: ${JSON.stringify(msg["details"])}`));
    } else {
      pending.resolve(msg["result"]);
    }
  }

  async send<T = unknown>(command: string, args: Record<string, unknown> = {}, timeoutMs = 120_000): Promise<T> {
    const ws = this.#ws;
    if (ws === undefined) {
      throw new Error("not connected");
    }
    const message_id = String(++this.#seq);
    const promise = new Promise<unknown>((resolve, reject) => {
      const timer = setTimeout(() => {
        this.#pending.delete(message_id);
        reject(new Error(`command '${command}' timed out after ${timeoutMs}ms`));
      }, timeoutMs);
      this.#pending.set(message_id, {
        resolve: (v) => {
          clearTimeout(timer);
          resolve(v);
        },
        reject: (e) => {
          clearTimeout(timer);
          reject(e);
        },
      });
    });
    ws.send(JSON.stringify({ message_id, command, args }));
    return (await promise) as T;
  }

  async commissionWithCode(code: string): Promise<number> {
    const result = await this.send<{ node_id: number } | number>("commission_with_code", {
      code,
      network_only: true,
    });
    if (typeof result === "number") {
      return result;
    }
    const nodeId = (result as { node_id?: number })?.node_id;
    if (typeof nodeId !== "number") {
      throw new Error(`commission_with_code returned no node_id: ${JSON.stringify(result)}`);
    }
    return nodeId;
  }

  async openCommissioningWindow(nodeId: number): Promise<{ setupManualCode?: string; setupPinCode?: number } | unknown> {
    return this.send("open_commissioning_window", { node_id: nodeId });
  }

  async readAttribute(nodeId: number, attributePath: string): Promise<unknown> {
    const result = await this.send<Record<string, unknown> | unknown>("read_attribute", {
      node_id: nodeId,
      attribute_path: attributePath,
    });
    if (result !== null && typeof result === "object" && attributePath in (result as Record<string, unknown>)) {
      return (result as Record<string, unknown>)[attributePath];
    }
    return result;
  }

  async writeAttribute(nodeId: number, attributePath: string, value: unknown): Promise<unknown> {
    return this.send("write_attribute", { node_id: nodeId, attribute_path: attributePath, value });
  }

  async sendDeviceCommand(
    nodeId: number,
    endpointId: number,
    clusterId: number,
    commandName: string,
    payload: Record<string, unknown> = {},
    timedRequestTimeoutMs?: number,
  ): Promise<unknown> {
    return this.send("device_command", {
      node_id: nodeId,
      endpoint_id: endpointId,
      cluster_id: clusterId,
      command_name: commandName,
      payload,
      ...(timedRequestTimeoutMs !== undefined ? { timed_request_timeout_ms: timedRequestTimeoutMs } : {}),
    });
  }

  async getNode(nodeId: number): Promise<unknown> {
    return this.send("get_node", { node_id: nodeId });
  }

  async removeNode(nodeId: number): Promise<unknown> {
    return this.send("remove_node", { node_id: nodeId });
  }

  close(): void {
    this.#ws?.close();
    this.#ws = undefined;
  }
}
