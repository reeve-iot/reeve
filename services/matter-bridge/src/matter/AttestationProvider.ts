import { createPrivateKey } from "node:crypto";

import { Bytes, PrivateKey } from "@matter/main";
import type { DeviceCertification } from "@matter/main/protocol";

import { DEFAULT_PRODUCT_ID, DEFAULT_VENDOR_ID, type MatterBridgeOptions } from "../config.js";
import {
  pemToDer,
  vidPidFromCertificationDeclaration,
  vidPidFromDacSubject,
  type VidPid,
} from "./attestationCodec.js";

export interface AttestationLogger {
  warn(event: string, detail: Record<string, unknown>): void;
  info(event: string, detail: Record<string, unknown>): void;
}

const consoleLogger: AttestationLogger = {
  warn(event, detail) {
    console.warn(`[matter-bridge] ${event}`, detail);
  },
  info(event, detail) {
    console.info(`[matter-bridge] ${event}`, detail);
  },
};

export interface ProductionCredentials {
  readonly vendorId: number;
  readonly productId: number;
  readonly dacPem: string;
  readonly paiPem: string;
  readonly cdDer: string;
  readonly dacKey: string;
}

export interface CommissioningIdentity {
  readonly vendorId: number;
  readonly productId: number;
  readonly usingTestVid: boolean;
  readonly certification?: DeviceCertification.Definition;
}

export function readProductionCredentials(
  options: Pick<
    MatterBridgeOptions,
    "prodVendorId" | "prodProductId" | "dacPem" | "paiPem" | "cdDer" | "dacKey"
  >,
): { complete: ProductionCredentials } | { partial: string[] } | { none: true } {
  const present = {
    MATTER_VENDOR_ID: options.prodVendorId !== undefined,
    MATTER_PRODUCT_ID: options.prodProductId !== undefined,
    MATTER_DAC_PEM: !!options.dacPem,
    MATTER_PAI_PEM: !!options.paiPem,
    MATTER_CD_DER: !!options.cdDer,
    MATTER_DAC_KEY: !!options.dacKey,
  };
  const setKeys = Object.entries(present).filter(([, v]) => v).map(([k]) => k);
  if (setKeys.length === 0) {
    return { none: true };
  }
  const missing = Object.entries(present).filter(([, v]) => !v).map(([k]) => k);
  if (missing.length > 0) {
    return { partial: missing };
  }
  return {
    complete: {
      vendorId: options.prodVendorId!,
      productId: options.prodProductId!,
      dacPem: options.dacPem!,
      paiPem: options.paiPem!,
      cdDer: options.cdDer!,
      dacKey: options.dacKey!,
    },
  };
}

function equalsVidPid(a: VidPid, b: VidPid): boolean {
  return a.vendorId === b.vendorId && a.productId === b.productId;
}

export function buildProductionCertification(
  creds: ProductionCredentials,
): { definition: DeviceCertification.Definition; vidPid: VidPid } {
  const dacDer = pemToDer(creds.dacPem, "CERTIFICATE");
  const paiDer = pemToDer(creds.paiPem, "CERTIFICATE");
  const cdDer = Bytes.fromHex(
    creds.cdDer.trim().startsWith("0x")
      ? creds.cdDer.trim().slice(2)
      : isHex(creds.cdDer)
        ? creds.cdDer.trim()
        : Bytes.toHex(Bytes.fromBase64(creds.cdDer.trim())),
  );

  const dacVidPid = vidPidFromDacSubject(dacDer);
  const cdVidPid = vidPidFromCertificationDeclaration(cdDer);
  const declared: VidPid = { vendorId: creds.vendorId, productId: creds.productId };

  if (!equalsVidPid(dacVidPid, cdVidPid)) {
    throw new AttestationMismatchError(
      `CD VID/PID (0x${cdVidPid.vendorId.toString(16)}/0x${cdVidPid.productId.toString(16)}) ` +
        `does not match DAC VID/PID (0x${dacVidPid.vendorId.toString(16)}/0x${dacVidPid.productId.toString(16)}).`,
    );
  }
  if (!equalsVidPid(dacVidPid, declared)) {
    throw new AttestationMismatchError(
      `Declared MATTER_VENDOR_ID/PRODUCT_ID (0x${declared.vendorId.toString(16)}/0x${declared.productId.toString(16)}) ` +
        `does not match the DAC's VID/PID (0x${dacVidPid.vendorId.toString(16)}/0x${dacVidPid.productId.toString(16)}).`,
    );
  }

  const privateScalar = creds.dacKey.includes("-----BEGIN")
    ? extractRawEcPrivateKey(creds.dacKey)
    : Bytes.fromHex(creds.dacKey.trim().replace(/^0x/, ""));

  const definition: DeviceCertification.Configuration = {
    privateKey: PrivateKey(privateScalar),
    certificate: dacDer,
    intermediateCertificate: paiDer,
    declaration: cdDer,
  };
  return { definition, vidPid: declared };
}

function extractRawEcPrivateKey(pem: string): Uint8Array {
  const jwk = createPrivateKey(pem).export({ format: "jwk" }) as { d?: string };
  if (!jwk.d) {
    throw new Error("DAC private key PEM is not an EC private key (no 'd' parameter).");
  }
  return Uint8Array.from(Buffer.from(jwk.d, "base64url"));
}

function isHex(s: string): boolean {
  return /^[0-9a-fA-F]+$/.test(s.trim());
}

export function resolveCommissioningIdentity(
  options: MatterBridgeOptions,
  logger: AttestationLogger = consoleLogger,
): CommissioningIdentity {
  const testIdentity: CommissioningIdentity = {
    vendorId: options.vendorId || DEFAULT_VENDOR_ID,
    productId: options.productId || DEFAULT_PRODUCT_ID,
    usingTestVid: true,
  };

  const creds = readProductionCredentials(options);
  if ("none" in creds) {
    return testIdentity;
  }
  if ("partial" in creds) {
    logger.warn("bridge.identity.fell_back_to_test_vid", {
      reason: "partial_production_credentials",
      missing: creds.partial,
      vendorId: testIdentity.vendorId,
      productId: testIdentity.productId,
    });
    return testIdentity;
  }

  try {
    const { definition, vidPid } = buildProductionCertification(creds.complete);
    logger.info("bridge.identity.using_production_vid", {
      vendorId: vidPid.vendorId,
      productId: vidPid.productId,
    });
    return {
      vendorId: vidPid.vendorId,
      productId: vidPid.productId,
      usingTestVid: false,
      certification: definition,
    };
  } catch (error) {
    logger.warn("bridge.identity.fell_back_to_test_vid", {
      reason: error instanceof AttestationMismatchError ? "vid_pid_mismatch" : "invalid_production_credentials",
      error: error instanceof Error ? error.message : String(error),
      vendorId: testIdentity.vendorId,
      productId: testIdentity.productId,
    });
    return testIdentity;
  }
}

export class AttestationMismatchError extends Error {
  constructor(message: string) {
    super(message);
    this.name = "AttestationMismatchError";
  }
}
