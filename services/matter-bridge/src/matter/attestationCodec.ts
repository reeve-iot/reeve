export interface VidPid {
  readonly vendorId: number;
  readonly productId: number;
}

const MATTER_OID_PREFIX = [0x2b, 0x06, 0x01, 0x04, 0x01, 0x82, 0xa2, 0x7c, 0x02];
const VID_OID_TAIL = 0x01;
const PID_OID_TAIL = 0x02;

function toBytes(input: ArrayBufferLike | ArrayBufferView | Uint8Array): Uint8Array {
  if (input instanceof Uint8Array) {
    return input;
  }
  if (ArrayBuffer.isView(input)) {
    return new Uint8Array(input.buffer, input.byteOffset, input.byteLength);
  }
  return new Uint8Array(input);
}

function indexOfSeq(hay: Uint8Array, needle: number[], from = 0): number {
  outer: for (let i = from; i <= hay.length - needle.length; i++) {
    for (let j = 0; j < needle.length; j++) {
      if (hay[i + j] !== needle[j]) {
        continue outer;
      }
    }
    return i;
  }
  return -1;
}

function readOidHexValue(der: Uint8Array, oidTail: number): number | undefined {
  const oidContent = [...MATTER_OID_PREFIX, oidTail];
  let search = 0;
  for (;;) {
    const oidStart = indexOfSeq(der, oidContent, search);
    if (oidStart < 0) {
      return undefined;
    }
    const lenByte = der[oidStart - 1];
    const tagByte = der[oidStart - 2];
    if (tagByte === 0x06 && lenByte === oidContent.length) {
      const valTagIdx = oidStart + oidContent.length;
      const valTag = der[valTagIdx];
      if (valTag === 0x13 || valTag === 0x0c) {
        const valLen = der[valTagIdx + 1]!;
        const valBytes = der.slice(valTagIdx + 2, valTagIdx + 2 + valLen);
        const text = new TextDecoder("latin1").decode(valBytes).trim();
        if (/^[0-9a-fA-F]{1,4}$/.test(text)) {
          return Number.parseInt(text, 16);
        }
      }
    }
    search = oidStart + 1;
  }
}

export function vidPidFromDacSubject(dacDer: ArrayBufferLike | ArrayBufferView): VidPid {
  const der = toBytes(dacDer);
  const vendorId = readOidHexValue(der, VID_OID_TAIL);
  const productId = readOidHexValue(der, PID_OID_TAIL);
  if (vendorId === undefined || productId === undefined) {
    throw new Error(
      `DAC subject DN is missing the Matter VID/PID attributes (vid=${vendorId}, pid=${productId}).`,
    );
  }
  return { vendorId, productId };
}

const PKCS7_DATA_OID = [0x06, 0x09, 0x2a, 0x86, 0x48, 0x86, 0xf7, 0x0d, 0x01, 0x07, 0x01];

function readDerLength(der: Uint8Array, idx: number): { length: number; headerLen: number } | undefined {
  const first = der[idx];
  if (first === undefined) {
    return undefined;
  }
  if (first < 0x80) {
    return { length: first, headerLen: 1 };
  }
  const numBytes = first & 0x7f;
  if (numBytes === 0 || numBytes > 4 || idx + numBytes >= der.length) {
    return undefined;
  }
  let length = 0;
  for (let i = 1; i <= numBytes; i++) {
    length = (length << 8) | der[idx + i]!;
  }
  return { length, headerLen: 1 + numBytes };
}

function eContentSpan(der: Uint8Array): Uint8Array | undefined {
  const oidIdx = indexOfSeq(der, PKCS7_DATA_OID);
  if (oidIdx < 0) {
    return undefined;
  }
  let i = oidIdx + PKCS7_DATA_OID.length;
  if (der[i] !== 0xa0) {
    return undefined;
  }
  const a0 = readDerLength(der, i + 1);
  if (a0 === undefined) {
    return undefined;
  }
  i = i + 1 + a0.headerLen;
  if (der[i] !== 0x04) {
    return undefined;
  }
  const octet = readDerLength(der, i + 1);
  if (octet === undefined) {
    return undefined;
  }
  const start = i + 1 + octet.headerLen;
  const end = start + octet.length;
  if (end > der.length) {
    return undefined;
  }
  return der.subarray(start, end);
}

export function vidPidFromCertificationDeclaration(cdBytes: ArrayBufferLike | ArrayBufferView): VidPid {
  const der = toBytes(cdBytes);
  const scan = eContentSpan(der) ?? der;
  let vendorId: number | undefined;
  let productId: number | undefined;

  const vIdx = indexOfSeq(scan, [0x25, 0x01]);
  if (vIdx >= 0 && vIdx + 3 < scan.length) {
    vendorId = scan[vIdx + 2]! | (scan[vIdx + 3]! << 8);
  }
  const arrIdx = indexOfSeq(scan, [0x36, 0x02]);
  if (arrIdx >= 0) {
    const elemIdx = indexOfSeq(scan, [0x04], arrIdx + 2);
    if (elemIdx >= 0 && elemIdx + 2 < scan.length) {
      productId = scan[elemIdx + 1]! | (scan[elemIdx + 2]! << 8);
    }
  }
  if (vendorId === undefined || productId === undefined) {
    throw new Error(
      `Certification Declaration is missing VID/PID TLV (vid=${vendorId}, pid=${productId}).`,
    );
  }
  return { vendorId, productId };
}

export function pemToDer(pem: string, label: string | RegExp): Uint8Array {
  const labelRe = typeof label === "string" ? new RegExp(label) : label;
  const body = pem
    .split(/\r?\n/)
    .filter((line) => !line.includes("-----BEGIN") && !line.includes("-----END") && line.trim() !== "")
    .join("");
  if (body === "") {
    const matched = labelRe;
    void matched;
    throw new Error("PEM body is empty after stripping armor.");
  }
  return Uint8Array.from(Buffer.from(body, "base64"));
}
