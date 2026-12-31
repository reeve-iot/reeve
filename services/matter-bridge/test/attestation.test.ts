import { generateKeyPairSync } from "node:crypto";

import { describe, expect, it, vi } from "vitest";

import {
  pemToDer,
  vidPidFromCertificationDeclaration,
  vidPidFromDacSubject,
} from "../src/matter/attestationCodec.js";
import {
  AttestationMismatchError,
  buildProductionCertification,
  readProductionCredentials,
  resolveCommissioningIdentity,
  type AttestationLogger,
  type ProductionCredentials,
} from "../src/matter/AttestationProvider.js";
import { DEFAULT_PRODUCT_ID, DEFAULT_VENDOR_ID, loadConfig } from "../src/config.js";

const MATTER_OID_PREFIX = [0x2b, 0x06, 0x01, 0x04, 0x01, 0x82, 0xa2, 0x7c, 0x02];

function oidTlv(tail: number): number[] {
  const content = [...MATTER_OID_PREFIX, tail];
  return [0x06, content.length, ...content];
}
function strTlv(s: string): number[] {
  const bytes = [...Buffer.from(s, "latin1")];
  return [0x13, bytes.length, ...bytes];
}

function syntheticDacDer(vid: number, pid: number): Uint8Array {
  const v = vid.toString(16).toUpperCase().padStart(4, "0");
  const p = pid.toString(16).toUpperCase().padStart(4, "0");
  return Uint8Array.from([
    0x30, 0x10,
    ...oidTlv(0x01), ...strTlv(v),
    ...oidTlv(0x02), ...strTlv(p),
  ]);
}

function syntheticCdDer(vid: number, pid: number): Uint8Array {
  return Uint8Array.from([
    0x15,
    0x25, 0x01, vid & 0xff, (vid >> 8) & 0xff,
    0x36, 0x02, 0x04, pid & 0xff, (pid >> 8) & 0xff, 0x18,
    0x18,
  ]);
}

function derLen(n: number): number[] {
  return n < 0x80 ? [n] : [0x81, n & 0xff];
}

function cmsWrappedCd(tlv: Uint8Array, stray: number[] = []): Uint8Array {
  const PKCS7_DATA_OID = [0x06, 0x09, 0x2a, 0x86, 0x48, 0x86, 0xf7, 0x0d, 0x01, 0x07, 0x01];
  const octet = [0x04, ...derLen(tlv.length), ...tlv];
  const a0 = [0xa0, ...derLen(octet.length), ...octet];
  return Uint8Array.from([...stray, ...PKCS7_DATA_OID, ...a0]);
}

function toPem(der: Uint8Array, label: string): string {
  const b64 = Buffer.from(der).toString("base64");
  const lines = b64.match(/.{1,64}/g) ?? [b64];
  return `-----BEGIN ${label}-----\n${lines.join("\n")}\n-----END ${label}-----\n`;
}

function fullCreds(vid: number, pid: number, cdVid = vid, cdPid = pid): ProductionCredentials {
  const { privateKey } = generateKeyPairSync("ec", { namedCurve: "prime256v1" });
  return {
    vendorId: vid,
    productId: pid,
    dacPem: toPem(syntheticDacDer(vid, pid), "CERTIFICATE"),
    paiPem: toPem(syntheticDacDer(vid, pid), "CERTIFICATE"),
    cdDer: Buffer.from(syntheticCdDer(cdVid, cdPid)).toString("base64"),
    dacKey: privateKey.export({ type: "sec1", format: "pem" }) as string,
  };
}

const silentLogger = (): AttestationLogger & { warns: unknown[]; infos: unknown[] } => {
  const warns: unknown[] = [];
  const infos: unknown[] = [];
  return {
    warns,
    infos,
    warn: (event, detail) => warns.push({ event, detail }),
    info: (event, detail) => infos.push({ event, detail }),
  };
};

const baseConfig = () => loadConfig({ REEVE_GATEWAY_URL: "wss://x/ws/workloads/matter-bridge-1", REEVE_WORKLOAD_TOKEN: "rwt_test" });

describe("attestationCodec — VID/PID extraction", () => {
  it("reads VID/PID from a DAC subject DN", () => {
    expect(vidPidFromDacSubject(syntheticDacDer(0xfff1, 0x8001))).toEqual({
      vendorId: 0xfff1,
      productId: 0x8001,
    });
  });

  it("reads VID/PID from a CD TLV payload", () => {
    expect(vidPidFromCertificationDeclaration(syntheticCdDer(0x1349, 0x0042))).toEqual({
      vendorId: 0x1349,
      productId: 0x0042,
    });
  });

  it("pemToDer strips armor and base64-decodes", () => {
    const der = syntheticDacDer(0xfff1, 0x8001);
    expect([...pemToDer(toPem(der, "CERTIFICATE"))]).toEqual([...der]);
  });

  it("anchors the VID/PID scan to the CMS eContent OCTET STRING (FIX 3 — ignores stray signer bytes)", () => {
    const tlv = syntheticCdDer(0x1349, 0x8005);
    const decoy = [0x25, 0x01, 0x99, 0x99, 0x36, 0x02, 0x04, 0x77, 0x77];
    const wrapped = cmsWrappedCd(tlv, decoy);
    expect(vidPidFromCertificationDeclaration(wrapped)).toEqual({ vendorId: 0x1349, productId: 0x8005 });
  });

  it("a bare (un-wrapped) CD TLV still scans whole (no CMS structure to anchor)", () => {
    expect(vidPidFromCertificationDeclaration(syntheticCdDer(0xfff1, 0x8001))).toEqual({
      vendorId: 0xfff1,
      productId: 0x8001,
    });
  });
});

describe("resolveCommissioningIdentity — default", () => {
  it("no production creds → test VID 0xFFF1 / PID default, usingTestVid", () => {
    const id = resolveCommissioningIdentity(baseConfig(), silentLogger());
    expect(id.usingTestVid).toBe(true);
    expect(id.vendorId).toBe(DEFAULT_VENDOR_ID);
    expect(id.productId).toBe(DEFAULT_PRODUCT_ID);
    expect(id.certification).toBeUndefined();
  });
});

describe("readProductionCredentials", () => {
  it("none set → none", () => {
    expect(readProductionCredentials({} as never)).toEqual({ none: true });
  });

  it("some-but-not-all → partial with the missing keys", () => {
    const r = readProductionCredentials({ prodVendorId: 0x1234, dacPem: "x" } as never);
    expect(r).toHaveProperty("partial");
    expect((r as { partial: string[] }).partial).toContain("MATTER_PRODUCT_ID");
    expect((r as { partial: string[] }).partial).toContain("MATTER_DAC_KEY");
  });
});

describe("resolveCommissioningIdentity — fail closed", () => {
  it("PARTIAL production creds → falls back to test VID + warns", () => {
    const logger = silentLogger();
    const cfg = { ...baseConfig(), prodVendorId: 0x1234, dacPem: "x" };
    const id = resolveCommissioningIdentity(cfg, logger);
    expect(id.usingTestVid).toBe(true);
    expect(id.vendorId).toBe(DEFAULT_VENDOR_ID);
    expect(logger.warns).toContainEqual(
      expect.objectContaining({ event: "bridge.identity.fell_back_to_test_vid" }),
    );
  });

  it("CD VID/PID mismatching the DAC → buildProductionCertification THROWS", () => {
    expect(() => buildProductionCertification(fullCreds(0xfff1, 0x8001, 0x1349, 0x8001))).toThrowError(
      AttestationMismatchError,
    );
  });

  it("declared VID/PID mismatching the DAC → THROWS", () => {
    const creds = fullCreds(0xfff1, 0x8001);
    expect(() => buildProductionCertification({ ...creds, vendorId: 0x9999 })).toThrowError(
      AttestationMismatchError,
    );
  });

  it("a VID/PID mismatch in full creds → resolveCommissioningIdentity falls back to test VID + warns", () => {
    const logger = silentLogger();
    const creds = fullCreds(0xfff1, 0x8001, 0x1349, 0x8001);
    const cfg = {
      ...baseConfig(),
      prodVendorId: creds.vendorId,
      prodProductId: creds.productId,
      dacPem: creds.dacPem,
      paiPem: creds.paiPem,
      cdDer: creds.cdDer,
      dacKey: creds.dacKey,
    };
    const id = resolveCommissioningIdentity(cfg, logger);
    expect(id.usingTestVid).toBe(true);
    expect(logger.warns).toContainEqual(
      expect.objectContaining({
        event: "bridge.identity.fell_back_to_test_vid",
        detail: expect.objectContaining({ reason: "vid_pid_mismatch" }),
      }),
    );
  });
});

describe("resolveCommissioningIdentity — test chain", () => {
  it("announces the configured vendor and product ids", () => {
    const id = resolveCommissioningIdentity({ ...baseConfig(), vendorId: 0xfff2, productId: 0x8005 }, silentLogger());

    expect(id).toMatchObject({ vendorId: 0xfff2, productId: 0x8005, usingTestVid: true });
  });
});

describe("resolveCommissioningIdentity — production path", () => {
  it("complete + matching creds → real VID/PID + a certification definition (not test VID)", () => {
    const creds = fullCreds(0x1349, 0x1234);
    const cfg = {
      ...baseConfig(),
      prodVendorId: creds.vendorId,
      prodProductId: creds.productId,
      dacPem: creds.dacPem,
      paiPem: creds.paiPem,
      cdDer: creds.cdDer,
      dacKey: creds.dacKey,
    };
    const logger = silentLogger();
    const id = resolveCommissioningIdentity(cfg, logger);
    expect(id.usingTestVid).toBe(false);
    expect(id.vendorId).toBe(0x1349);
    expect(id.productId).toBe(0x1234);
    expect(id.certification).toBeDefined();
    expect(logger.infos).toContainEqual(
      expect.objectContaining({ event: "bridge.identity.using_production_vid" }),
    );
  });
});

vi.spyOn(console, "warn").mockImplementation(() => {});
vi.spyOn(console, "info").mockImplementation(() => {});
