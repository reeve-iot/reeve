export const FMP4_TIMESCALE = 90_000;
export const FMP4_FRAME_DURATION_TICKS = 3_000;
export const FMP4_SAMPLES_PER_FRAGMENT = 5;
export const FMP4_WIDTH = 1280;
export const FMP4_HEIGHT = 720;
export const FMP4_TRACK_ID = 1;

const KEY_FRAME_NAL_BYTES = 4_000;
const DELTA_FRAME_NAL_BYTES = 900;

export const FMP4_SPS = Uint8Array.from([0x67, 0x64, 0x00, 0x1f, 0xac, 0xd9, 0x40, 0x50, 0x05, 0xbb]);
export const FMP4_PPS = Uint8Array.from([0x68, 0xeb, 0xe3, 0xcb, 0x22, 0xc0]);

const PROFILE_IDC = 0x64;
const LEVEL_IDC = 0x1f;
const LENGTH_SIZE_MINUS_ONE = 3;

const ascii = new TextEncoder();

function concat(...parts) {
  let total = 0;
  for (const part of parts) {
    total += part.length;
  }
  const out = new Uint8Array(total);
  let at = 0;
  for (const part of parts) {
    out.set(part, at);
    at += part.length;
  }
  return out;
}

function u8(...values) {
  return Uint8Array.from(values);
}

function u16(value) {
  return Uint8Array.from([(value >>> 8) & 0xff, value & 0xff]);
}

function u32(value) {
  return Uint8Array.from([(value >>> 24) & 0xff, (value >>> 16) & 0xff, (value >>> 8) & 0xff, value & 0xff]);
}

function u64(value) {
  const big = BigInt(value);
  const out = new Uint8Array(8);
  for (let index = 7; index >= 0; index--) {
    out[index] = Number((big >> BigInt((7 - index) * 8)) & 0xffn);
  }
  return out;
}

function fourcc(type) {
  return ascii.encode(type);
}

function box(type, ...payload) {
  const body = concat(...payload);
  return concat(u32(body.length + 8), fourcc(type), body);
}

function fullBox(type, version, flags, ...payload) {
  return box(type, u8(version, (flags >>> 16) & 0xff, (flags >>> 8) & 0xff, flags & 0xff), ...payload);
}

function nalBody(frameIndex, byteCount, nalHeader) {
  const out = new Uint8Array(byteCount);
  out[0] = nalHeader;
  let state = (frameIndex * 2_654_435_761 + 1) >>> 0;
  for (let index = 1; index < byteCount; index++) {
    state = (Math.imul(state, 1_664_525) + 1_013_904_223) >>> 0;
    out[index] = ((state >>> 24) % 0xff) + 1;
  }
  return out;
}

function avccSample(frameIndex, isKeyFrame) {
  const nal = isKeyFrame
    ? nalBody(frameIndex, KEY_FRAME_NAL_BYTES, 0x65)
    : nalBody(frameIndex, DELTA_FRAME_NAL_BYTES, 0x41);
  return concat(u32(nal.length), nal);
}

function avcCBox() {
  return box(
    "avcC",
    u8(
      1,
      PROFILE_IDC,
      0xc0,
      LEVEL_IDC,
      0xfc | LENGTH_SIZE_MINUS_ONE,
      0xe0 | 1,
    ),
    u16(FMP4_SPS.length),
    FMP4_SPS,
    u8(1),
    u16(FMP4_PPS.length),
    FMP4_PPS,
  );
}

function avc1Box() {
  return box(
    "avc1",
    concat(u8(0, 0, 0, 0, 0, 0), u16(1)),
    concat(
      u16(0),
      u16(0),
      u32(0),
      u32(0),
      u32(0),
      u16(FMP4_WIDTH),
      u16(FMP4_HEIGHT),
      u32(0x00_48_00_00),
      u32(0x00_48_00_00),
      u32(0),
      u16(1),
      new Uint8Array(32),
      u16(0x0018),
      u16(0xffff),
    ),
    avcCBox(),
  );
}

function hdlrBox() {
  return fullBox(
    "hdlr",
    0,
    0,
    u32(0),
    fourcc("vide"),
    u32(0),
    u32(0),
    u32(0),
    ascii.encode("ReeveHarnessVideo\0"),
  );
}

function tkhdBox() {
  return fullBox(
    "tkhd",
    0,
    0x000007,
    u32(0),
    u32(0),
    u32(FMP4_TRACK_ID),
    u32(0),
    u32(0),
    new Uint8Array(8),
    u16(0),
    u16(0),
    u16(0),
    u16(0),
    new Uint8Array(36),
    u32(FMP4_WIDTH << 16),
    u32(FMP4_HEIGHT << 16),
  );
}

export function initSegment() {
  const trak = box(
    "trak",
    tkhdBox(),
    box(
      "mdia",
      fullBox("mdhd", 0, 0, u32(0), u32(0), u32(FMP4_TIMESCALE), u32(0), u16(0x55c4), u16(0)),
      hdlrBox(),
      box(
        "minf",
        box("vmhd", u8(0, 0, 0, 1), u16(0), u16(0), u16(0), u16(0)),
        box("dinf", box("dref", u8(0, 0, 0, 0), u32(1), box("url ", u8(0, 0, 0, 1)))),
        box("stbl", fullBox("stsd", 0, 0, u32(1), avc1Box())),
      ),
    ),
  );

  const mvex = box(
    "mvex",
    fullBox(
      "trex",
      0,
      0,
      u32(FMP4_TRACK_ID),
      u32(1),
      u32(FMP4_FRAME_DURATION_TICKS),
      u32(0),
      u32(0),
    ),
  );

  return concat(
    box("ftyp", fourcc("iso5"), u32(512), fourcc("iso5"), fourcc("iso6"), fourcc("mp41")),
    box("moov", fullBox("mvhd", 0, 0, new Uint8Array(100)), trak, mvex),
  );
}

export function fragment(sequenceNumber) {
  const firstFrame = (sequenceNumber - 1) * FMP4_SAMPLES_PER_FRAGMENT;
  const baseMediaDecodeTime = firstFrame * FMP4_FRAME_DURATION_TICKS;

  const samples = [];
  for (let index = 0; index < FMP4_SAMPLES_PER_FRAGMENT; index++) {
    samples.push(avccSample(firstFrame + index, index === 0));
  }
  const payload = concat(...samples);

  const trunFor = (dataOffset) => {
    const parts = [u32(samples.length), u32(dataOffset)];
    for (const sample of samples) {
      parts.push(u32(FMP4_FRAME_DURATION_TICKS), u32(sample.length));
    }
    return fullBox("trun", 0, 0x000301, ...parts);
  };

  const moofFor = (dataOffset) =>
    box(
      "moof",
      fullBox("mfhd", 0, 0, u32(sequenceNumber)),
      box(
        "traf",
        fullBox("tfhd", 0, 0x020000, u32(FMP4_TRACK_ID)),
        fullBox("tfdt", 1, 0, u64(baseMediaDecodeTime)),
        trunFor(dataOffset),
      ),
    );

  const probe = moofFor(0);
  const moof = moofFor(probe.length + 8);
  if (moof.length !== probe.length) {
    throw new Error("fmp4Source: the moof changed length between the two passes");
  }
  return concat(moof, box("mdat", payload));
}
