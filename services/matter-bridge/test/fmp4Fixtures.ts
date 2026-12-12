export const ascii = new TextEncoder();

export function fourcc(type: string): Uint8Array {
  const bytes = ascii.encode(type);
  if (bytes.length !== 4) {
    throw new Error(`fixture: a box type is exactly four bytes, got "${type}"`);
  }
  return bytes;
}

export function u8(...values: number[]): Uint8Array {
  return Uint8Array.from(values);
}

export function u16(value: number): Uint8Array {
  return Uint8Array.from([(value >>> 8) & 0xff, value & 0xff]);
}

export function u32(value: number): Uint8Array {
  const v = value >>> 0;
  return Uint8Array.from([(v >>> 24) & 0xff, (v >>> 16) & 0xff, (v >>> 8) & 0xff, v & 0xff]);
}

export function u64(value: number): Uint8Array {
  return concat(u32(Math.floor(value / 0x1_00_00_00_00)), u32(value % 0x1_00_00_00_00));
}

export function concat(...parts: readonly Uint8Array[]): Uint8Array {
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

export function box(type: string, ...payload: readonly Uint8Array[]): Uint8Array {
  const body = concat(...payload);
  return concat(u32(body.length + 8), fourcc(type), body);
}

export function largeBox(type: string, ...payload: readonly Uint8Array[]): Uint8Array {
  const body = concat(...payload);
  return concat(u32(1), fourcc(type), u64(body.length + 16), body);
}

export function fullBox(type: string, version: number, flags: number, ...payload: readonly Uint8Array[]): Uint8Array {
  return box(type, u8(version, (flags >>> 16) & 0xff, (flags >>> 8) & 0xff, flags & 0xff), ...payload);
}

export function nal(type: number, length: number, fill: number): Uint8Array {
  const out = new Uint8Array(length);
  out[0] = 0x60 | (type & 0x1f);
  out.fill(fill, 1);
  return out;
}

export function avcc(lengthSizeMinusOne: number, ...nals: readonly Uint8Array[]): Uint8Array {
  const width = lengthSizeMinusOne + 1;
  const parts: Uint8Array[] = [];
  for (const unit of nals) {
    const prefix = new Uint8Array(width);
    let remaining = unit.length;
    for (let k = width - 1; k >= 0; k -= 1) {
      prefix[k] = remaining & 0xff;
      remaining = Math.floor(remaining / 256);
    }
    parts.push(prefix, unit);
  }
  return concat(...parts);
}

export function avccNalTypes(data: Uint8Array, lengthSize: number): number[] {
  const types: number[] = [];
  let at = 0;
  while (at + lengthSize <= data.length) {
    let length = 0;
    for (let k = 0; k < lengthSize; k += 1) {
      length = length * 256 + data[at + k]!;
    }
    at += lengthSize;
    if (length === 0 || at + length > data.length) {
      throw new Error(`AVCC length prefix ${length} overruns the sample at ${at}/${data.length}`);
    }
    types.push(data[at]! & 0x1f);
    at += length;
  }
  if (at !== data.length) {
    throw new Error(`AVCC walk stopped at ${at} of ${data.length} — the slice is not a whole access unit`);
  }
  return types;
}

export const DEFAULT_SPS = Uint8Array.from([0x67, 0x64, 0x00, 0x1f, 0xac, 0xd9, 0x40, 0x50, 0x05, 0xbb]);
export const DEFAULT_PPS = Uint8Array.from([0x68, 0xeb, 0xe3, 0xcb, 0x22, 0xc0]);
export const DEFAULT_TIMESCALE = 90_000;
export const DEFAULT_TRACK_ID = 1;

export const FLAGS_KEY_FRAME = 0x02_00_00_00;
export const FLAGS_DELTA_FRAME = 0x01_01_00_00;

export const SAMPLE_ENTRY_BODY = concat(u8(0, 0, 0, 0, 0, 0), u16(1));
export const VISUAL_SAMPLE_ENTRY_BODY = concat(
  u16(0),
  u16(0),
  u32(0),
  u32(0),
  u32(0),
  u16(1920),
  u16(1080),
  u32(0x00_48_00_00),
  u32(0x00_48_00_00),
  u32(0),
  u16(1),
  new Uint8Array(32),
  u16(0x0018),
  u16(0xffff),
);

export interface AvcCSpec {
  readonly profileIdc?: number | undefined;
  readonly levelIdc?: number | undefined;
  readonly lengthSizeMinusOne?: number | undefined;
  readonly sps?: readonly Uint8Array[] | undefined;
  readonly pps?: readonly Uint8Array[] | undefined;
}

export function avcCBox(spec: AvcCSpec = {}): Uint8Array {
  const sps = spec.sps ?? [DEFAULT_SPS];
  const pps = spec.pps ?? [DEFAULT_PPS];
  const parts: Uint8Array[] = [
    u8(
      1,
      spec.profileIdc ?? 0x64,
      0xc0,
      spec.levelIdc ?? 0x1f,
      0xfc | (spec.lengthSizeMinusOne ?? 3),
      0xe0 | sps.length,
    ),
  ];
  for (const unit of sps) {
    parts.push(u16(unit.length), unit);
  }
  parts.push(u8(pps.length));
  for (const unit of pps) {
    parts.push(u16(unit.length), unit);
  }
  return box("avcC", ...parts);
}

export function avc1Box(spec: AvcCSpec = {}): Uint8Array {
  return box("avc1", SAMPLE_ENTRY_BODY, VISUAL_SAMPLE_ENTRY_BODY, avcCBox(spec));
}

export interface TrexSpec {
  readonly trackId: number;
  readonly defaultSampleDuration: number;
  readonly defaultSampleSize: number;
  readonly defaultSampleFlags: number;
}

export type MdhdVersion = 0 | 1;

export interface InitSpec {
  readonly timescale?: number | undefined;
  readonly trackId?: number | undefined;
  readonly avcC?: AvcCSpec | undefined;
  readonly mdhdVersion?: MdhdVersion | undefined;
  readonly trex?: TrexSpec | undefined;
  readonly withAudioTrackFirst?: boolean | undefined;
}

export function mdhdBox(timescale: number, version: MdhdVersion): Uint8Array {
  return version === 1
    ? fullBox("mdhd", 1, 0, u64(0), u64(0), u32(timescale), u64(0), u16(0x55c4), u16(0))
    : fullBox("mdhd", 0, 0, u32(0), u32(0), u32(timescale), u32(0), u16(0x55c4), u16(0));
}

export function tkhdBox(trackId: number): Uint8Array {
  return fullBox(
    "tkhd",
    0,
    0x000007,
    u32(0),
    u32(0),
    u32(trackId),
    u32(0),
    u32(0),
    new Uint8Array(8),
    u16(0),
    u16(0),
    u16(0),
    u16(0),
    new Uint8Array(36),
    u32(1920 << 16),
    u32(1080 << 16),
  );
}

export function trakBox(trackId: number, timescale: number, version: MdhdVersion, sampleEntry: Uint8Array): Uint8Array {
  return box(
    "trak",
    tkhdBox(trackId),
    box(
      "mdia",
      mdhdBox(timescale, version),
      box("hdlr", new Uint8Array(24)),
      box("minf", box("dinf", box("dref", new Uint8Array(8))), box("stbl", fullBox("stsd", 0, 0, u32(1), sampleEntry))),
    ),
  );
}

export function initSegment(spec: InitSpec = {}): Uint8Array {
  const trackId = spec.trackId ?? DEFAULT_TRACK_ID;
  const timescale = spec.timescale ?? DEFAULT_TIMESCALE;
  const traks: Uint8Array[] = [];
  if (spec.withAudioTrackFirst === true) {
    traks.push(trakBox(trackId + 1, 48_000, 0, box("mp4a", SAMPLE_ENTRY_BODY, new Uint8Array(20))));
  }
  traks.push(trakBox(trackId, timescale, spec.mdhdVersion ?? 0, avc1Box(spec.avcC ?? {})));

  const mvex: Uint8Array[] = [];
  if (spec.trex !== undefined) {
    mvex.push(
      fullBox(
        "trex",
        0,
        0,
        u32(spec.trex.trackId),
        u32(1),
        u32(spec.trex.defaultSampleDuration),
        u32(spec.trex.defaultSampleSize),
        u32(spec.trex.defaultSampleFlags),
      ),
    );
  }

  return concat(
    box("ftyp", fourcc("iso5"), u32(512), fourcc("iso5"), fourcc("iso6"), fourcc("mp41")),
    box("moov", fullBox("mvhd", 0, 0, new Uint8Array(100)), ...traks, ...(mvex.length > 0 ? [box("mvex", ...mvex)] : [])),
  );
}

export interface SampleSpec {
  readonly data: Uint8Array;
  readonly duration?: number | undefined;
  readonly flags?: number | undefined;
  readonly compositionOffset?: number | undefined;
}

export interface TrafSpec {
  readonly trackId?: number | undefined;
  readonly baseMediaDecodeTime?: number | undefined;
  readonly tfdtVersion?: MdhdVersion | undefined;
  readonly baseDataOffset?: number | undefined;
  readonly sampleDescriptionIndex?: number | undefined;
  readonly defaultSampleDuration?: number | undefined;
  readonly defaultSampleSize?: number | undefined;
  readonly defaultSampleFlags?: number | undefined;
  readonly firstSampleFlags?: number | undefined;
  readonly withDataOffset?: boolean | undefined;
  readonly withSampleDurations?: boolean | undefined;
  readonly withSampleSizes?: boolean | undefined;
  readonly withSampleFlags?: boolean | undefined;
  readonly withCompositionOffsets?: boolean | undefined;
  readonly trunVersion?: MdhdVersion | undefined;
  readonly samples: readonly SampleSpec[];
}

export interface FragmentSpec {
  readonly sequenceNumber?: number | undefined;
  readonly largeMdat?: boolean | undefined;
  readonly leadingPad?: number | undefined;
  readonly trafs: readonly TrafSpec[];
}

export interface BuiltFragment {
  readonly bytes: Uint8Array;
  readonly moofLength: number;
  readonly mdatHeaderLength: number;
  readonly sampleDataOffsets: readonly number[];
}

interface TrunColumns {
  readonly withDataOffset: boolean;
  readonly withDurations: boolean;
  readonly withSizes: boolean;
  readonly withFlags: boolean;
  readonly withCto: boolean;
}

function trunFlags(traf: TrafSpec, columns: TrunColumns): number {
  let flags = 0;
  if (columns.withDataOffset) flags |= 0x000001;
  if (traf.firstSampleFlags !== undefined) flags |= 0x000004;
  if (columns.withDurations) flags |= 0x000100;
  if (columns.withSizes) flags |= 0x000200;
  if (columns.withFlags) flags |= 0x000400;
  if (columns.withCto) flags |= 0x000800;
  return flags;
}

function trunSampleParts(sample: SampleSpec, columns: TrunColumns): Uint8Array[] {
  const parts: Uint8Array[] = [];
  if (columns.withDurations) parts.push(u32(sample.duration ?? 0));
  if (columns.withSizes) parts.push(u32(sample.data.length));
  if (columns.withFlags) parts.push(u32(sample.flags ?? 0));
  if (columns.withCto) parts.push(u32(sample.compositionOffset ?? 0));
  return parts;
}

export function trunBox(traf: TrafSpec, dataOffset: number): Uint8Array {
  const columns: TrunColumns = {
    withDataOffset: traf.withDataOffset ?? true,
    withDurations: traf.withSampleDurations ?? true,
    withSizes: traf.withSampleSizes ?? true,
    withFlags: traf.withSampleFlags ?? false,
    withCto: traf.withCompositionOffsets ?? false,
  };

  const parts: Uint8Array[] = [u32(traf.samples.length)];
  if (columns.withDataOffset) parts.push(u32(dataOffset));
  if (traf.firstSampleFlags !== undefined) parts.push(u32(traf.firstSampleFlags));
  for (const sample of traf.samples) {
    parts.push(...trunSampleParts(sample, columns));
  }
  return fullBox("trun", traf.trunVersion ?? 0, trunFlags(traf, columns), ...parts);
}

export function tfhdBox(traf: TrafSpec): Uint8Array {
  let flags = traf.baseDataOffset === undefined ? 0x020000 : 0x000000;
  const parts: Uint8Array[] = [u32(traf.trackId ?? DEFAULT_TRACK_ID)];
  if (traf.baseDataOffset !== undefined) {
    flags |= 0x000001;
    parts.push(u64(traf.baseDataOffset));
  }
  if (traf.sampleDescriptionIndex !== undefined) {
    flags |= 0x000002;
    parts.push(u32(traf.sampleDescriptionIndex));
  }
  if (traf.defaultSampleDuration !== undefined) {
    flags |= 0x000008;
    parts.push(u32(traf.defaultSampleDuration));
  }
  if (traf.defaultSampleSize !== undefined) {
    flags |= 0x000010;
    parts.push(u32(traf.defaultSampleSize));
  }
  if (traf.defaultSampleFlags !== undefined) {
    flags |= 0x000020;
    parts.push(u32(traf.defaultSampleFlags));
  }
  return fullBox("tfhd", 0, flags, ...parts);
}

export function trafBox(traf: TrafSpec, dataOffset: number): Uint8Array {
  const children: Uint8Array[] = [tfhdBox(traf)];
  if (traf.baseMediaDecodeTime !== undefined) {
    children.push(
      (traf.tfdtVersion ?? 0) === 1
        ? fullBox("tfdt", 1, 0, u64(traf.baseMediaDecodeTime))
        : fullBox("tfdt", 0, 0, u32(traf.baseMediaDecodeTime)),
    );
  }
  children.push(trunBox(traf, dataOffset));
  return box("traf", ...children);
}

export function buildFragment(spec: FragmentSpec): BuiltFragment {
  const pad = spec.leadingPad ?? 0;
  const mdatHeaderLength = spec.largeMdat === true ? 16 : 8;

  const payloadParts: Uint8Array[] = [new Uint8Array(pad).fill(0x5a)];
  const trafPayloadOffsets: number[] = [];
  let cursor = pad;
  for (const traf of spec.trafs) {
    trafPayloadOffsets.push(cursor);
    for (const sample of traf.samples) {
      payloadParts.push(sample.data);
      cursor += sample.data.length;
    }
  }
  const payload = concat(...payloadParts);

  const assemble = (dataOffsets: readonly number[]): Uint8Array =>
    box(
      "moof",
      fullBox("mfhd", 0, 0, u32(spec.sequenceNumber ?? 1)),
      ...spec.trafs.map((traf, index) => trafBox(traf, dataOffsets[index]!)),
    );

  const probe = assemble(spec.trafs.map(() => 0));
  const moofLength = probe.length;
  const sampleDataOffsets = trafPayloadOffsets.map((offset) => moofLength + mdatHeaderLength + offset);
  const moof = assemble(sampleDataOffsets);
  if (moof.length !== moofLength) {
    throw new Error("fixture: the moof changed length between the two passes");
  }

  const mdat = spec.largeMdat === true ? largeBox("mdat", payload) : box("mdat", payload);
  return { bytes: concat(moof, mdat), moofLength, mdatHeaderLength, sampleDataOffsets };
}

export function avccSample(nalBytes: readonly number[]): Uint8Array {
  return avcc(3, Uint8Array.from(nalBytes));
}

export interface MediaFragmentSpec {
  readonly baseMediaDecodeTime: number;
  readonly samples: readonly Uint8Array[];
  readonly sampleDurationTicks: number;
  readonly sequenceNumber?: number | undefined;
}

export function mediaFragment(spec: MediaFragmentSpec): Uint8Array {
  return buildFragment({
    ...(spec.sequenceNumber === undefined ? {} : { sequenceNumber: spec.sequenceNumber }),
    trafs: [
      {
        baseMediaDecodeTime: spec.baseMediaDecodeTime,
        samples: spec.samples.map((data) => ({ data, duration: spec.sampleDurationTicks })),
      },
    ],
  }).bytes;
}
