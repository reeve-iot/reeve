export interface H264Parameters {
  readonly sps: readonly Uint8Array[];
  readonly pps: readonly Uint8Array[];
  readonly lengthSizeMinusOne: number;
  readonly profileIdc: number;
  readonly levelIdc: number;
}

export interface H264Sample {
  readonly data: Uint8Array;
  readonly timestampTicks: number;
  readonly durationTicks: number;
  readonly compositionOffsetTicks: number;
  readonly isKeyFrame: boolean;
}

const BOX_HEADER_BYTES = 8;
const LARGE_BOX_HEADER_BYTES = 16;

const MAX_BOX_BYTES = 256 * 1024 * 1024;

const MAX_SAMPLES_PER_RUN = 100_000;

const INITIAL_CAPACITY_BYTES = 64 * 1024;
const IDLE_SHRINK_BYTES = 1024 * 1024;

const VISUAL_SAMPLE_ENTRY_PREAMBLE_BYTES = 78;

const AVC_SAMPLE_ENTRY_TYPES = new Set(["avc1", "avc3"]);

const NAL_UNIT_TYPE_IDR = 5;

const NO_SAMPLES: readonly H264Sample[] = [];

function readU16(data: Uint8Array, at: number): number {
  return (data[at]! << 8) | data[at + 1]!;
}

function readU24(data: Uint8Array, at: number): number {
  return (data[at]! << 16) | (data[at + 1]! << 8) | data[at + 2]!;
}

function readU32(data: Uint8Array, at: number): number {
  return data[at]! * 0x1_00_00_00 + ((data[at + 1]! << 16) | (data[at + 2]! << 8) | data[at + 3]!);
}

function readI32(data: Uint8Array, at: number): number {
  return readU32(data, at) | 0;
}

function readU64(data: Uint8Array, at: number): number {
  return readU32(data, at) * 0x1_00_00_00_00 + readU32(data, at + 4);
}

function readFourCc(data: Uint8Array, at: number): string {
  return String.fromCodePoint(data[at]!, data[at + 1]!, data[at + 2]!, data[at + 3]!);
}

interface BoxView {
  readonly type: string;
  readonly body: Uint8Array;
}

function* eachBox(data: Uint8Array, from = 0): Generator<BoxView> {
  let at = from;
  while (at + BOX_HEADER_BYTES <= data.length) {
    const declared = readU32(data, at);
    let size = declared;
    let header = BOX_HEADER_BYTES;
    if (declared === 1) {
      if (at + LARGE_BOX_HEADER_BYTES > data.length) {
        return;
      }
      size = readU64(data, at + 8);
      header = LARGE_BOX_HEADER_BYTES;
    } else if (declared === 0) {
      size = data.length - at;
    }
    if (size < header || at + size > data.length) {
      return;
    }
    yield { type: readFourCc(data, at + 4), body: data.subarray(at + header, at + size) };
    at += size;
  }
}

function findBox(data: Uint8Array, type: string, from = 0): Uint8Array | undefined {
  for (const child of eachBox(data, from)) {
    if (child.type === type) {
      return child.body;
    }
  }
  return undefined;
}

function* eachBoxOfType(data: Uint8Array, type: string, from = 0): Generator<Uint8Array> {
  for (const child of eachBox(data, from)) {
    if (child.type === type) {
      yield child.body;
    }
  }
}

function readAvcConfiguration(record: Uint8Array): H264Parameters | undefined {
  if (record.length < 7 || record[0] !== 1) {
    return undefined;
  }
  const profileIdc = record[1]!;
  const levelIdc = record[3]!;
  const lengthSizeMinusOne = record[4]! & 0x03;

  const readSets = (count: number, at: number): { sets: Uint8Array[]; next: number } | undefined => {
    const sets: Uint8Array[] = [];
    let cursor = at;
    for (let i = 0; i < count; i += 1) {
      if (cursor + 2 > record.length) {
        return undefined;
      }
      const length = readU16(record, cursor);
      cursor += 2;
      if (cursor + length > record.length) {
        return undefined;
      }
      sets.push(record.slice(cursor, cursor + length));
      cursor += length;
    }
    return { sets, next: cursor };
  };

  const spsResult = readSets(record[5]! & 0x1f, 6);
  if (spsResult === undefined || spsResult.next >= record.length) {
    return undefined;
  }
  const ppsResult = readSets(record[spsResult.next]!, spsResult.next + 1);
  if (ppsResult === undefined) {
    return undefined;
  }
  return { sps: spsResult.sets, pps: ppsResult.sets, lengthSizeMinusOne, profileIdc, levelIdc };
}

function readSampleDescriptionAvc(stsd: Uint8Array): H264Parameters | undefined {
  for (const entry of eachBox(stsd, 8)) {
    if (!AVC_SAMPLE_ENTRY_TYPES.has(entry.type)) {
      continue;
    }
    const record = findBox(entry.body, "avcC", VISUAL_SAMPLE_ENTRY_PREAMBLE_BYTES);
    const parameters = record === undefined ? undefined : readAvcConfiguration(record);
    if (parameters !== undefined) {
      return parameters;
    }
  }
  return undefined;
}

function readMediaTimescale(mdhd: Uint8Array): number | undefined {
  const at = mdhd[0] === 1 ? 20 : 12;
  return at + 4 <= mdhd.length ? readU32(mdhd, at) : undefined;
}

function readTrackId(tkhd: Uint8Array): number | undefined {
  const at = tkhd[0] === 1 ? 20 : 12;
  return at + 4 <= tkhd.length ? readU32(tkhd, at) : undefined;
}

interface TrackExtendsDefaults {
  readonly durationTicks: number;
  readonly sizeBytes: number;
  readonly flags: number;
}

interface TrackFragmentHeader {
  readonly trackId: number;
  readonly baseDataOffset: number | undefined;
  readonly defaultSampleDuration: number | undefined;
  readonly defaultSampleSize: number | undefined;
  readonly defaultSampleFlags: number | undefined;
}

function readTrackFragmentHeader(tfhd: Uint8Array): TrackFragmentHeader | undefined {
  if (tfhd.length < 8) {
    return undefined;
  }
  const flags = readU24(tfhd, 1);
  const trackId = readU32(tfhd, 4);
  let at = 8;

  let baseDataOffset: number | undefined;
  if ((flags & 0x000001) !== 0) {
    if (at + 8 > tfhd.length) {
      return undefined;
    }
    baseDataOffset = readU64(tfhd, at);
    at += 8;
  }
  if ((flags & 0x000002) !== 0) {
    if (at + 4 > tfhd.length) {
      return undefined;
    }
    at += 4;
  }
  let defaultSampleDuration: number | undefined;
  if ((flags & 0x000008) !== 0) {
    if (at + 4 > tfhd.length) {
      return undefined;
    }
    defaultSampleDuration = readU32(tfhd, at);
    at += 4;
  }
  let defaultSampleSize: number | undefined;
  if ((flags & 0x000010) !== 0) {
    if (at + 4 > tfhd.length) {
      return undefined;
    }
    defaultSampleSize = readU32(tfhd, at);
    at += 4;
  }
  let defaultSampleFlags: number | undefined;
  if ((flags & 0x000020) !== 0) {
    if (at + 4 > tfhd.length) {
      return undefined;
    }
    defaultSampleFlags = readU32(tfhd, at);
  }
  return { trackId, baseDataOffset, defaultSampleDuration, defaultSampleSize, defaultSampleFlags };
}

function readBaseMediaDecodeTime(tfdt: Uint8Array): number | undefined {
  if (tfdt.length < 8) {
    return undefined;
  }
  if (tfdt[0] === 1) {
    return tfdt.length >= 12 ? readU64(tfdt, 4) : undefined;
  }
  return readU32(tfdt, 4);
}

interface RunSample {
  readonly durationTicks: number | undefined;
  readonly sizeBytes: number | undefined;
  readonly flags: number | undefined;
  readonly compositionOffsetTicks: number | undefined;
}

interface TrackRun {
  readonly dataOffset: number | undefined;
  readonly firstSampleFlags: number | undefined;
  readonly samples: readonly RunSample[];
}

function readTrackRun(trun: Uint8Array): TrackRun | undefined {
  if (trun.length < 8) {
    return undefined;
  }
  const version = trun[0]!;
  const flags = readU24(trun, 1);
  const sampleCount = readU32(trun, 4);
  let at = 8;

  let dataOffset: number | undefined;
  if ((flags & 0x000001) !== 0) {
    if (at + 4 > trun.length) {
      return undefined;
    }
    dataOffset = readI32(trun, at);
    at += 4;
  }
  let firstSampleFlags: number | undefined;
  if ((flags & 0x000004) !== 0) {
    if (at + 4 > trun.length) {
      return undefined;
    }
    firstSampleFlags = readU32(trun, at);
    at += 4;
  }

  const hasDuration = (flags & 0x000100) !== 0;
  const hasSize = (flags & 0x000200) !== 0;
  const hasFlags = (flags & 0x000400) !== 0;
  const hasCompositionOffset = (flags & 0x000800) !== 0;
  const perSampleBytes =
    (hasDuration ? 4 : 0) + (hasSize ? 4 : 0) + (hasFlags ? 4 : 0) + (hasCompositionOffset ? 4 : 0);

  if (sampleCount > MAX_SAMPLES_PER_RUN) {
    return undefined;
  }
  if (perSampleBytes > 0 && at + sampleCount * perSampleBytes > trun.length) {
    return undefined;
  }

  const samples: RunSample[] = [];
  for (let i = 0; i < sampleCount; i += 1) {
    let durationTicks: number | undefined;
    let sizeBytes: number | undefined;
    let sampleFlags: number | undefined;
    let compositionOffsetTicks: number | undefined;
    if (hasDuration) {
      durationTicks = readU32(trun, at);
      at += 4;
    }
    if (hasSize) {
      sizeBytes = readU32(trun, at);
      at += 4;
    }
    if (hasFlags) {
      sampleFlags = readU32(trun, at);
      at += 4;
    }
    if (hasCompositionOffset) {
      compositionOffsetTicks = version === 0 ? readU32(trun, at) : readI32(trun, at);
      at += 4;
    }
    samples.push({ durationTicks, sizeBytes, flags: sampleFlags, compositionOffsetTicks });
  }
  return { dataOffset, firstSampleFlags, samples };
}

function syncFromSampleFlags(flags: number): boolean | undefined {
  const dependsOn = (flags >>> 24) & 0x03;
  const isNonSync = (flags >>> 16) & 0x01;
  if (isNonSync === 1) {
    return false;
  }
  if (dependsOn === 2) {
    return true;
  }
  if (dependsOn === 1) {
    return false;
  }
  return undefined;
}

function containsIdrNal(sample: Uint8Array, lengthSize: number): boolean {
  let at = 0;
  while (at + lengthSize <= sample.length) {
    let length = 0;
    for (let k = 0; k < lengthSize; k += 1) {
      length = length * 256 + sample[at + k]!;
    }
    at += lengthSize;
    if (length === 0 || at + length > sample.length) {
      return false;
    }
    if ((sample[at]! & 0x1f) === NAL_UNIT_TYPE_IDR) {
      return true;
    }
    at += length;
  }
  return false;
}

interface PlannedSample {
  readonly offset: number;
  readonly sizeBytes: number;
  readonly durationTicks: number;
  readonly timestampTicks: number;
  readonly compositionOffsetTicks: number;
  readonly syncByFlags: boolean | undefined;
}

export class Fmp4Demuxer {
  #buf: Uint8Array = new Uint8Array(0);
  #start = 0;
  #end = 0;
  #streamOffset = 0;
  #halted = false;

  #timescale: number | undefined;
  #parameters: H264Parameters | undefined;
  #videoTrackId: number | undefined;
  #sequenceNumber: number | undefined;
  readonly #trackExtends = new Map<number, TrackExtendsDefaults>();

  #pending: readonly PlannedSample[] | undefined;
  #nextDecodeTime = 0;

  push(chunk: Uint8Array): readonly H264Sample[] {
    if (this.#halted || chunk.length === 0) {
      return NO_SAMPLES;
    }
    this.#append(chunk);
    const emitted: H264Sample[] = [];
    this.#drain(emitted);
    return emitted;
  }

  get timescale(): number | undefined {
    return this.#timescale;
  }

  get parameters(): H264Parameters | undefined {
    return this.#parameters;
  }

  get fragmentSequenceNumber(): number | undefined {
    return this.#sequenceNumber;
  }

  get bufferedBytes(): number {
    return this.#end - this.#start;
  }

  get halted(): boolean {
    return this.#halted;
  }

  #append(chunk: Uint8Array): void {
    const live = this.#end - this.#start;
    if (this.#end + chunk.length > this.#buf.length) {
      const needed = live + chunk.length;
      if (needed <= this.#buf.length) {
        this.#buf.copyWithin(0, this.#start, this.#end);
      } else {
        const capacity = Math.max(needed, this.#buf.length * 2, INITIAL_CAPACITY_BYTES);
        const grown = new Uint8Array(capacity);
        grown.set(this.#buf.subarray(this.#start, this.#end));
        this.#buf = grown;
      }
      this.#start = 0;
      this.#end = live;
    }
    this.#buf.set(chunk, this.#end);
    this.#end += chunk.length;
  }

  #consume(bytes: number): void {
    this.#start += bytes;
    this.#streamOffset += bytes;
    if (this.#start === this.#end) {
      this.#start = 0;
      this.#end = 0;
      if (this.#buf.length > IDLE_SHRINK_BYTES) {
        this.#buf = new Uint8Array(0);
      }
    }
  }

  #halt(): void {
    this.#halted = true;
    this.#pending = undefined;
    this.#buf = new Uint8Array(0);
    this.#start = 0;
    this.#end = 0;
  }

  #drain(emitted: H264Sample[]): void {
    for (;;) {
      const available = this.#end - this.#start;
      if (available < BOX_HEADER_BYTES) {
        return;
      }
      const declared = readU32(this.#buf, this.#start);
      let size = declared;
      let header = BOX_HEADER_BYTES;
      if (declared === 1) {
        if (available < LARGE_BOX_HEADER_BYTES) {
          return;
        }
        size = readU64(this.#buf, this.#start + 8);
        header = LARGE_BOX_HEADER_BYTES;
      } else if (declared === 0) {
        this.#halt();
        return;
      }
      if (size < header || size > MAX_BOX_BYTES) {
        this.#halt();
        return;
      }
      if (available < size) {
        return;
      }

      const type = readFourCc(this.#buf, this.#start + 4);
      const body = this.#buf.subarray(this.#start + header, this.#start + size);
      switch (type) {
        case "moov":
          this.#readMovie(body);
          break;
        case "moof":
          this.#readFragmentHeader(body, this.#streamOffset);
          break;
        case "mdat":
          this.#emitFrom(body, this.#streamOffset + header, emitted);
          break;
        default:
          break;
      }
      this.#consume(size);
    }
  }

  #readMovie(moov: Uint8Array): void {
    const mvex = findBox(moov, "mvex");
    if (mvex !== undefined) {
      for (const trex of eachBoxOfType(mvex, "trex")) {
        if (trex.length >= 24) {
          this.#trackExtends.set(readU32(trex, 4), {
            durationTicks: readU32(trex, 12),
            sizeBytes: readU32(trex, 16),
            flags: readU32(trex, 20),
          });
        }
      }
    }

    for (const trak of eachBoxOfType(moov, "trak")) {
      const mdia = findBox(trak, "mdia");
      if (mdia === undefined) {
        continue;
      }
      const minf = findBox(mdia, "minf");
      const stbl = minf === undefined ? undefined : findBox(minf, "stbl");
      const stsd = stbl === undefined ? undefined : findBox(stbl, "stsd");
      const parameters = stsd === undefined ? undefined : readSampleDescriptionAvc(stsd);
      if (parameters === undefined) {
        continue;
      }

      this.#parameters = parameters;
      const mdhd = findBox(mdia, "mdhd");
      this.#timescale = mdhd === undefined ? undefined : readMediaTimescale(mdhd);
      const tkhd = findBox(trak, "tkhd");
      this.#videoTrackId = tkhd === undefined ? undefined : readTrackId(tkhd);
      return;
    }
  }

  #readFragmentHeader(moof: Uint8Array, moofOffset: number): void {
    this.#pending = undefined;

    const mfhd = findBox(moof, "mfhd");
    if (mfhd !== undefined && mfhd.length >= 8) {
      this.#sequenceNumber = readU32(mfhd, 4);
    }

    const planned: PlannedSample[] = [];
    for (const traf of eachBoxOfType(moof, "traf")) {
      const tfhdBody = findBox(traf, "tfhd");
      const tfhd = tfhdBody === undefined ? undefined : readTrackFragmentHeader(tfhdBody);
      if (tfhd === undefined) {
        continue;
      }
      if (this.#videoTrackId !== undefined && tfhd.trackId !== this.#videoTrackId) {
        continue;
      }

      const trex = this.#trackExtends.get(tfhd.trackId);
      const tfdt = findBox(traf, "tfdt");
      const declaredDecodeTime = tfdt === undefined ? undefined : readBaseMediaDecodeTime(tfdt);
      let decodeTime = declaredDecodeTime ?? this.#nextDecodeTime;

      const base = tfhd.baseDataOffset ?? moofOffset;
      let cursor = base;

      for (const trunBody of eachBoxOfType(traf, "trun")) {
        const run = readTrackRun(trunBody);
        if (run === undefined) {
          continue;
        }
        let offset = run.dataOffset === undefined ? cursor : base + run.dataOffset;

        for (let i = 0; i < run.samples.length; i += 1) {
          const sample = run.samples[i]!;
          const durationTicks = sample.durationTicks ?? tfhd.defaultSampleDuration ?? trex?.durationTicks ?? 0;
          const sizeBytes = sample.sizeBytes ?? tfhd.defaultSampleSize ?? trex?.sizeBytes ?? 0;
          const flags =
            sample.flags ??
            (i === 0 ? run.firstSampleFlags : undefined) ??
            tfhd.defaultSampleFlags ??
            trex?.flags;

          planned.push({
            offset,
            sizeBytes,
            durationTicks,
            timestampTicks: decodeTime,
            compositionOffsetTicks: sample.compositionOffsetTicks ?? 0,
            syncByFlags: flags === undefined ? undefined : syncFromSampleFlags(flags),
          });
          offset += sizeBytes;
          decodeTime += durationTicks;
        }
        cursor = offset;
      }
      this.#nextDecodeTime = decodeTime;
    }

    if (planned.length > 0) {
      this.#pending = planned;
    }
  }

  #emitFrom(payload: Uint8Array, payloadOffset: number, emitted: H264Sample[]): void {
    const planned = this.#pending;
    this.#pending = undefined;
    if (planned === undefined) {
      return;
    }
    const lengthSize = (this.#parameters?.lengthSizeMinusOne ?? 3) + 1;

    for (const sample of planned) {
      if (sample.sizeBytes <= 0) {
        continue;
      }
      const at = sample.offset - payloadOffset;
      if (at < 0 || at + sample.sizeBytes > payload.length) {
        break;
      }
      const data = payload.slice(at, at + sample.sizeBytes);
      emitted.push({
        data,
        timestampTicks: sample.timestampTicks,
        durationTicks: sample.durationTicks,
        compositionOffsetTicks: sample.compositionOffsetTicks,
        isKeyFrame: sample.syncByFlags ?? containsIdrNal(data, lengthSize),
      });
    }
  }
}
