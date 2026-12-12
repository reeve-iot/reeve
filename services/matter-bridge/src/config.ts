import { readFileSync } from "node:fs";

export interface SecretFileWaiter {
  readFile(path: string): string;
  now(): number;
  wait(milliseconds: number): void;
}

const SECRET_FILE_TIMEOUT_MS = 30_000;
const secretFileWaiter: SecretFileWaiter = {
  readFile: (path) => readFileSync(path, "utf8"),
  now: () => Date.now(),
  wait: (milliseconds) => Atomics.wait(new Int32Array(new SharedArrayBuffer(4)), 0, 0, milliseconds),
};

function isMissingFile(error: unknown): boolean {
  return typeof error === "object" && error !== null && "code" in error && error.code === "ENOENT";
}

function readSecretFile(file: string, key: string, waiter: SecretFileWaiter): string {
  const deadline = waiter.now() + SECRET_FILE_TIMEOUT_MS;
  for (;;) {
    try {
      return waiter.readFile(file);
    } catch (error) {
      if (!isMissingFile(error) || waiter.now() >= deadline) {
        throw new Error(`${key}_FILE could not be read.`);
      }
      waiter.wait(Math.min(100, deadline - waiter.now()));
    }
  }
}

function secretValue(
  env: NodeJS.ProcessEnv,
  key: string,
  waiter: SecretFileWaiter,
): string | undefined {
  const direct = env[key];
  const file = env[`${key}_FILE`];
  if (direct && file) throw new Error(`${key} and ${key}_FILE cannot both be set.`);
  if (file) {
    let value = readSecretFile(file, key, waiter);
    if (value.endsWith("\r\n")) value = value.slice(0, -2);
    else if (value.endsWith("\n")) value = value.slice(0, -1);
    if (!value.trim()) throw new Error(`${key}_FILE is empty.`);
    return value;
  }
  return direct?.trim();
}

export const DEFAULT_VENDOR_ID = 0xfff1;
export const DEFAULT_PRODUCT_ID = 0x8000;
export const DEFAULT_MATTER_PORT = 5540;
export const DEFAULT_MEDIA_PORT = 5541;
export const DEFAULT_BRIDGE_UNIQUE_ID = "reeve-bridge";
export const DEFAULT_DEVICE_NAME = "Reeve Bridge";
export const DEFAULT_STORAGE_PATH = "/data/matter-bridge";
export const DEFAULT_HEALTH_PORT = 8080;
export const DEFAULT_SUPPORTED_FABRICS = 254;

export interface MatterBridgeOptions {
  readonly gatewayUrl: string;
  readonly gatewayToken: string;
  readonly backendUrl?: string;
  readonly specHash: string;
  readonly appVersion: string;
  readonly instanceId: string;
  readonly bridgeUniqueId: string;
  readonly deviceName: string;
  readonly networkInterface?: string;
  readonly matterPort: number;
  readonly mediaPort: number;
  readonly vendorId: number;
  readonly productId: number;
  readonly storagePath: string;
  readonly healthPort: number;
  readonly supportedFabrics: number;

  readonly prodVendorId?: number;
  readonly prodProductId?: number;
  readonly dacPem?: string;
  readonly paiPem?: string;
  readonly cdDer?: string;
  readonly dacKey?: string;
}

function parseIntEnv(raw: string | undefined, fallback: number, name: string): number {
  if (raw === undefined || raw.trim() === "") {
    return fallback;
  }
  const parsed = raw.trim().toLowerCase().startsWith("0x")
    ? Number.parseInt(raw.trim(), 16)
    : Number.parseInt(raw.trim(), 10);
  if (!Number.isInteger(parsed)) {
    throw new TypeError(`Invalid integer for ${name}: '${raw}'.`);
  }
  return parsed;
}

export function instanceIdFromGatewayUrl(gatewayUrl: string): string {
  let pathname: string;
  try {
    pathname = new URL(gatewayUrl).pathname;
  } catch {
    throw new Error(
      `REEVE_GATEWAY_URL is not a valid URL: '${gatewayUrl}'. Expected ws(s)://…/ws/workloads/{instanceId}.`,
    );
  }
  const lastSegment = pathname.split("/").findLast((segment) => segment.length > 0);
  if (lastSegment === undefined) {
    throw new Error(
      `REEVE_GATEWAY_URL has no {instanceId} path segment: '${gatewayUrl}'. ` +
        "Expected ws(s)://…/ws/workloads/{instanceId} (the GUID the per-instance token is bound to).",
    );
  }
  return decodeURIComponent(lastSegment);
}

export function normaliseBackendUrl(raw: string | undefined): string | undefined {
  const value = raw?.trim();
  if (value === undefined || value.length === 0) {
    return undefined;
  }
  let parsed: URL;
  try {
    parsed = new URL(value);
  } catch {
    throw new Error(
      `REEVE_BACKEND_URL is not a valid URL: '${value}'. Expected the backend's HTTP origin, e.g. http://reeve-backend.reeve.svc:8080.`,
    );
  }
  if (parsed.protocol !== "http:" && parsed.protocol !== "https:") {
    throw new Error(
      `REEVE_BACKEND_URL must be http(s), got '${parsed.protocol}' in '${value}'. ` +
        "This is an ordinary HTTP origin, not the ws(s) session plane — REEVE_GATEWAY_URL is the other one.",
    );
  }
  return withoutTrailingSlashes(value);
}

/** Drops trailing slashes in one pass; a `/\/+$/` replace is quadratic on a long run of slashes. */
function withoutTrailingSlashes(value: string): string {
  let end = value.length;
  while (end > 0 && value.codePointAt(end - 1) === 0x2f) end--;
  return value.slice(0, end);
}

export function loadConfig(
  env: NodeJS.ProcessEnv = process.env,
  fileWaiter: SecretFileWaiter = secretFileWaiter,
): MatterBridgeOptions {
  const gatewayUrl = env["REEVE_GATEWAY_URL"]?.trim();
  if (!gatewayUrl) {
    throw new Error(
      "REEVE_GATEWAY_URL is required (e.g. wss://reeve.example/ws/workloads/matter-bridge-1). " +
        "Set it to the Reeve backend's WS workload-gateway URL for this bridge instance.",
    );
  }
  const gatewayToken = secretValue(env, "REEVE_WORKLOAD_TOKEN", fileWaiter);
  if (!gatewayToken) {
    throw new Error(
      "REEVE_WORKLOAD_TOKEN is required — the per-instance gateway bearer token the backend minted for this bridge.",
    );
  }
  const dacKey = secretValue(env, "MATTER_DAC_KEY", fileWaiter);

  const instanceId = instanceIdFromGatewayUrl(gatewayUrl);

  return {
    gatewayUrl,
    gatewayToken,
    ...(normaliseBackendUrl(env["REEVE_BACKEND_URL"]) === undefined
      ? {}
      : { backendUrl: normaliseBackendUrl(env["REEVE_BACKEND_URL"]) as string }),
    specHash: env["REEVE_SPEC_HASH"]?.trim() || "",
    appVersion: env["REEVE_APP_VERSION"]?.trim() || "",
    instanceId,
    bridgeUniqueId: env["MATTER_BRIDGE_UNIQUE_ID"]?.trim() || DEFAULT_BRIDGE_UNIQUE_ID,
    deviceName: env["MATTER_BRIDGE_DEVICE_NAME"]?.trim() || DEFAULT_DEVICE_NAME,
    ...(env["MATTER_BRIDGE_NETWORK_INTERFACE"]
      ? { networkInterface: env["MATTER_BRIDGE_NETWORK_INTERFACE"] }
      : {}),
    matterPort: parseIntEnv(env["MATTER_BRIDGE_PORT"], DEFAULT_MATTER_PORT, "MATTER_BRIDGE_PORT"),
    mediaPort: parseIntEnv(env["MATTER_BRIDGE_MEDIA_PORT"], DEFAULT_MEDIA_PORT, "MATTER_BRIDGE_MEDIA_PORT"),
    vendorId: parseIntEnv(env["MATTER_BRIDGE_VENDOR_ID"], DEFAULT_VENDOR_ID, "MATTER_BRIDGE_VENDOR_ID"),
    productId: parseIntEnv(
      env["MATTER_BRIDGE_PRODUCT_ID"],
      DEFAULT_PRODUCT_ID,
      "MATTER_BRIDGE_PRODUCT_ID",
    ),
    storagePath: env["MATTER_BRIDGE_STORAGE_PATH"]?.trim() || DEFAULT_STORAGE_PATH,
    healthPort: parseIntEnv(env["MATTER_BRIDGE_HEALTH_PORT"], DEFAULT_HEALTH_PORT, "MATTER_BRIDGE_HEALTH_PORT"),
    supportedFabrics: parseIntEnv(
      env["MATTER_BRIDGE_SUPPORTED_FABRICS"],
      DEFAULT_SUPPORTED_FABRICS,
      "MATTER_BRIDGE_SUPPORTED_FABRICS",
    ),
    ...(env["MATTER_VENDOR_ID"]
      ? { prodVendorId: parseIntEnv(env["MATTER_VENDOR_ID"], 0, "MATTER_VENDOR_ID") }
      : {}),
    ...(env["MATTER_PRODUCT_ID"]
      ? { prodProductId: parseIntEnv(env["MATTER_PRODUCT_ID"], 0, "MATTER_PRODUCT_ID") }
      : {}),
    ...(env["MATTER_DAC_PEM"] ? { dacPem: env["MATTER_DAC_PEM"] } : {}),
    ...(env["MATTER_PAI_PEM"] ? { paiPem: env["MATTER_PAI_PEM"] } : {}),
    ...(env["MATTER_CD_DER"] ? { cdDer: env["MATTER_CD_DER"] } : {}),
    ...(dacKey ? { dacKey } : {}),
  };
}
