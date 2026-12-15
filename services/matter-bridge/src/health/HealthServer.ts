import { createServer, type IncomingMessage, type Server, type ServerResponse } from "node:http";

import { nativeFootprintBytes, readMemoryFootprint } from "./memoryFootprint.js";

export interface HealthStatusProvider {
  sessionConnected(): boolean;
  nodeStarted(): boolean;
  fabricCount(): number;
  bridgedEndpointCount(): number;
  devicesWithoutEndpointsCount(): number;
}

export interface HealthInputs {
  readonly sessionConnected: boolean;
  readonly nodeStarted: boolean;
}

export interface HealthStatus {
  readonly httpStatus: 200 | 503;
  readonly reason: string;
}

export function computeReadyStatus(inputs: HealthInputs): HealthStatus {
  if (!inputs.sessionConnected) {
    return { httpStatus: 503, reason: "session-disconnected" };
  }
  if (!inputs.nodeStarted) {
    return { httpStatus: 503, reason: "node-not-started" };
  }
  return { httpStatus: 200, reason: "ok" };
}

export function computeLiveStatus(): HealthStatus {
  return { httpStatus: 200, reason: "ok" };
}

function memoryMetricLines(): string[] {
  const footprint = readMemoryFootprint();
  const lines = [
    "# HELP matter_bridge_rss_bytes Resident set size. From cgroup v2 memory.current where available (the figure the pod limit is enforced against), else process.memoryUsage().rss.",
    "# TYPE matter_bridge_rss_bytes gauge",
    `matter_bridge_rss_bytes ${footprint.rssBytes}`,
    "# HELP matter_bridge_rss_from_cgroup 1 when matter_bridge_rss_bytes came from the cgroup rather than from the process.",
    "# TYPE matter_bridge_rss_from_cgroup gauge",
    `matter_bridge_rss_from_cgroup ${footprint.fromCgroup ? 1 : 0}`,
    "# HELP matter_bridge_process_rss_bytes process.memoryUsage().rss. Reported alongside the cgroup figure because the two disagree; it counts shared file-backed pages the container accounting attributes elsewhere.",
    "# TYPE matter_bridge_process_rss_bytes gauge",
    `matter_bridge_process_rss_bytes ${footprint.processRssBytes}`,
    "# HELP matter_bridge_heap_used_bytes V8 heap in use.",
    "# TYPE matter_bridge_heap_used_bytes gauge",
    `matter_bridge_heap_used_bytes ${footprint.heapUsedBytes}`,
    "# HELP matter_bridge_external_bytes V8-attributed off-heap memory (ArrayBuffers and friends).",
    "# TYPE matter_bridge_external_bytes gauge",
    `matter_bridge_external_bytes ${footprint.externalBytes}`,
    "# HELP matter_bridge_native_bytes RSS minus everything V8 accounts for. This is where the native media library allocates, and it is invisible to heap metrics.",
    "# TYPE matter_bridge_native_bytes gauge",
    `matter_bridge_native_bytes ${nativeFootprintBytes(footprint)}`,
  ];
  if (footprint.peakRssBytes >= 0) {
    lines.push(
      "# HELP matter_bridge_peak_rss_bytes cgroup v2 memory.peak — the kernel's high-water mark for this container.",
      "# TYPE matter_bridge_peak_rss_bytes gauge",
      `matter_bridge_peak_rss_bytes ${footprint.peakRssBytes}`,
    );
  }
  if (footprint.limitBytes >= 0) {
    lines.push(
      "# HELP matter_bridge_memory_limit_bytes The container's configured memory limit (cgroup v2 memory.max).",
      "# TYPE matter_bridge_memory_limit_bytes gauge",
      `matter_bridge_memory_limit_bytes ${footprint.limitBytes}`,
    );
  }
  return lines;
}

export class HealthServer {
  readonly #provider: HealthStatusProvider;
  readonly #port: number;
  #server: Server | undefined;

  constructor(provider: HealthStatusProvider, port: number) {
    this.#provider = provider;
    this.#port = port;
  }

  async start(): Promise<void> {
    if (this.#server !== undefined) {
      return;
    }
    const server = createServer((req, res) => this.#handle(req, res));
    this.#server = server;
    await new Promise<void>((resolve, reject) => {
      const onError = (error: Error): void => {
        this.#server = undefined;
        reject(error);
      };
      server.once("error", onError);
      server.listen(this.#port, () => {
        server.removeListener("error", onError);
        server.unref?.();
        resolve();
      });
    });
  }

  async stop(): Promise<void> {
    const server = this.#server;
    if (server === undefined) {
      return;
    }
    this.#server = undefined;
    await new Promise<void>((resolve) => server.close(() => resolve()));
  }

  #handle(req: IncomingMessage, res: ServerResponse): void {
    const path = (req.url ?? "/").split("?", 1)[0];
    if (path === "/healthz") {
      this.#writeStatus(res, computeLiveStatus());
      return;
    }
    if (path === "/readyz") {
      this.#writeStatus(
        res,
        computeReadyStatus({
          sessionConnected: this.#provider.sessionConnected(),
          nodeStarted: this.#provider.nodeStarted(),
        }),
      );
      return;
    }
    if (path === "/metrics") {
      this.#writeMetrics(res);
      return;
    }
    res.writeHead(404, { "content-type": "text/plain; charset=utf-8" });
    res.end("not found\n");
  }

  #writeStatus(res: ServerResponse, status: HealthStatus): void {
    res.writeHead(status.httpStatus, { "content-type": "application/json; charset=utf-8" });
    res.end(`${JSON.stringify({ status: status.httpStatus === 200 ? "ok" : "unavailable", reason: status.reason })}\n`);
  }

  #writeMetrics(res: ServerResponse): void {
    const ready = computeReadyStatus({
      sessionConnected: this.#provider.sessionConnected(),
      nodeStarted: this.#provider.nodeStarted(),
    });
    const lines = [
      "# HELP matter_bridge_ready 1 when the bridge is ready (gateway session connected AND node started), else 0.",
      "# TYPE matter_bridge_ready gauge",
      `matter_bridge_ready ${ready.httpStatus === 200 ? 1 : 0}`,
      "# HELP matter_bridge_session_connected 1 when the WS workload-gateway session is connected.",
      "# TYPE matter_bridge_session_connected gauge",
      `matter_bridge_session_connected ${this.#provider.sessionConnected() ? 1 : 0}`,
      "# HELP matter_bridge_node_started 1 when the matter.js ServerNode has started.",
      "# TYPE matter_bridge_node_started gauge",
      `matter_bridge_node_started ${this.#provider.nodeStarted() ? 1 : 0}`,
      "# HELP matter_bridge_fabrics The number of commissioned Matter fabrics.",
      "# TYPE matter_bridge_fabrics gauge",
      `matter_bridge_fabrics ${this.#provider.fabricCount()}`,
      "# HELP matter_bridge_bridged_endpoints The number of bridged Matter endpoints currently exposed.",
      "# TYPE matter_bridge_bridged_endpoints gauge",
      `matter_bridge_bridged_endpoints ${this.#provider.bridgedEndpointCount()}`,
      "# HELP matter_bridge_devices_without_endpoints Devices the backend exposed that produced no Matter endpoint. A defect when non-zero, unless the device is an appliance class the bridge does not expose.",
      "# TYPE matter_bridge_devices_without_endpoints gauge",
      `matter_bridge_devices_without_endpoints ${this.#provider.devicesWithoutEndpointsCount()}`,
      ...memoryMetricLines(),
      "",
    ];
    res.writeHead(200, { "content-type": "text/plain; version=0.0.4; charset=utf-8" });
    res.end(lines.join("\n"));
  }
}
