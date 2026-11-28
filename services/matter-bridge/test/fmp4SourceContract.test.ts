import { execFileSync } from "node:child_process";
import { mkdtempSync, rmSync, writeFileSync } from "node:fs";
import { tmpdir } from "node:os";
import { join } from "node:path";

import { describe, expect, it } from "vitest";

import { Fmp4Demuxer, type H264Sample } from "../src/media/fmp4.js";
import {
  FMP4_FRAME_DURATION_TICKS,
  FMP4_HEIGHT,
  FMP4_SAMPLES_PER_FRAGMENT,
  FMP4_TIMESCALE,
  FMP4_PPS,
  FMP4_SPS,
  FMP4_WIDTH,
  fragment,
  initSegment,
} from "./e2e/fake-backend/fmp4Source.mjs";
import { avccNalTypes } from "./fmp4Fixtures.js";

const NAL_IDR = 5;
const NAL_NON_IDR = 1;

function demux(bytes: Uint8Array, chunkBytes = 0): { demuxer: Fmp4Demuxer; samples: H264Sample[] } {
  const demuxer = new Fmp4Demuxer();
  const samples: H264Sample[] = [];
  if (chunkBytes <= 0) {
    samples.push(...demuxer.push(bytes));
  } else {
    for (let at = 0; at < bytes.length; at += chunkBytes) {
      samples.push(...demuxer.push(bytes.subarray(at, Math.min(at + chunkBytes, bytes.length))));
    }
  }
  return { demuxer, samples };
}

function concat(...parts: readonly Uint8Array[]): Uint8Array {
  const out = new Uint8Array(parts.reduce((n, p) => n + p.length, 0));
  let at = 0;
  for (const part of parts) {
    out.set(part, at);
    at += part.length;
  }
  return out;
}

function stream(fragmentCount: number): Uint8Array {
  const parts: Uint8Array[] = [initSegment()];
  for (let n = 1; n <= fragmentCount; n++) {
    parts.push(fragment(n));
  }
  return concat(...parts);
}

describe("the harness fMP4 source is readable by the bridge's own demuxer", () => {
  it("declares the H.264 parameters out of its init segment, and no samples with it", () => {
    const { demuxer, samples } = demux(initSegment());

    expect(samples).toHaveLength(0);
    expect(demuxer.halted).toBe(false);
    expect(demuxer.timescale).toBe(FMP4_TIMESCALE);
    expect(demuxer.parameters?.sps.map((u) => [...u])).toEqual([[...FMP4_SPS]]);
    expect(demuxer.parameters?.pps.map((u) => [...u])).toEqual([[...FMP4_PPS]]);
    expect(demuxer.parameters?.lengthSizeMinusOne).toBe(3);
  });

  it("emits every fragment's samples, in AVCC layout with a matching length prefix", () => {
    const { samples } = demux(stream(3));

    expect(samples).toHaveLength(3 * FMP4_SAMPLES_PER_FRAGMENT);
    for (const sample of samples) {
      const view = new DataView(sample.data.buffer, sample.data.byteOffset, sample.data.byteLength);
      expect(view.getUint32(0)).toBe(sample.data.length - 4);
      expect(avccNalTypes(sample.data, 4)).toHaveLength(1);
    }
  });

  it("starts every fragment with an IDR so a viewer joining mid-stream can decode", () => {
    const { samples } = demux(stream(3));

    const types = samples.map((s) => avccNalTypes(s.data, 4)[0]);
    const keyFrames = samples.map((s) => s.isKeyFrame);
    for (let index = 0; index < samples.length; index++) {
      const startsAFragment = index % FMP4_SAMPLES_PER_FRAGMENT === 0;
      expect(types[index], `sample ${index} NAL type`).toBe(startsAFragment ? NAL_IDR : NAL_NON_IDR);
      expect(keyFrames[index], `sample ${index} isKeyFrame`).toBe(startsAFragment);
    }
  });

  it("advances the decode timestamps continuously ACROSS fragments", () => {
    const { samples } = demux(stream(4));

    samples.forEach((sample, index) => {
      expect(sample.timestampTicks, `sample ${index} timestamp`).toBe(index * FMP4_FRAME_DURATION_TICKS);
      expect(sample.durationTicks).toBe(FMP4_FRAME_DURATION_TICKS);
      expect(sample.compositionOffsetTicks).toBe(0);
    });
  });

  it("mixes sample sizes so both the single-NAL and the FU-A packetisation paths are on the wire", () => {
    const { samples } = demux(stream(2));

    expect(Math.max(...samples.map((s) => s.data.length))).toBeGreaterThan(1_400);
    expect(Math.min(...samples.map((s) => s.data.length))).toBeLessThan(1_200);
  });

  it("produces the SAME samples when the stream arrives one byte at a time", () => {
    const bytes = stream(3);
    const whole = demux(bytes).samples;
    const dribbled = demux(bytes, 1).samples;

    expect(dribbled).toHaveLength(whole.length);
    dribbled.forEach((sample, index) => {
      expect([...sample.data]).toEqual([...whole[index]!.data]);
      expect(sample.timestampTicks).toBe(whole[index]!.timestampTicks);
      expect(sample.isKeyFrame).toBe(whole[index]!.isKeyFrame);
    });
  });

  it("counts its fragments so a stalled source is distinguishable from a slow one", () => {
    const { demuxer } = demux(stream(5));

    expect(demuxer.fragmentSequenceNumber).toBe(5);
    expect(demuxer.bufferedBytes).toBe(0);
    expect(demuxer.halted).toBe(false);
  });
});

const FRAGMENTS_PROBED = 4;

interface ProbeReport {
  streams: Array<{ codec_name: string; width: number; height: number; time_base: string }>;
  packets: Array<{ pts: number; flags: string }>;
}

function hasFfprobe(): boolean {
  try {
    execFileSync("ffprobe", ["-version"], { stdio: "ignore", timeout: 30_000 });
    return true;
  } catch {
    return false;
  }
}

const FFPROBE_AVAILABLE = hasFfprobe();

function ffprobeStream(bytes: Uint8Array): ProbeReport {
  const directory = mkdtempSync(join(tmpdir(), "reeve-fmp4-source-"));
  try {
    const file = join(directory, "stream.mp4");
    writeFileSync(file, bytes);
    const out = execFileSync(
      "ffprobe",
      [
        "-v",
        "quiet",
        "-show_entries",
        "stream=codec_name,width,height,time_base",
        "-show_entries",
        "packet=pts,flags",
        "-of",
        "json",
        file,
      ],
      { encoding: "utf8", timeout: 60_000 },
    );
    return JSON.parse(out) as ProbeReport;
  } finally {
    rmSync(directory, { recursive: true, force: true });
  }
}

describe.skipIf(!FFPROBE_AVAILABLE)("the harness fMP4 source, read by ffprobe", () => {
  it("is a well-formed H.264 fMP4 to a reader that has never seen this repository", () => {
    const report = ffprobeStream(stream(FRAGMENTS_PROBED));

    expect(report.streams).toHaveLength(1);
    expect(report.streams[0]!.codec_name).toBe("h264");
    expect(report.streams[0]!.width).toBe(FMP4_WIDTH);
    expect(report.streams[0]!.height).toBe(FMP4_HEIGHT);
    expect(report.streams[0]!.time_base).toBe(`1/${FMP4_TIMESCALE}`);

    expect(report.packets).toHaveLength(FRAGMENTS_PROBED * FMP4_SAMPLES_PER_FRAGMENT);
    report.packets.forEach((packet, index) => {
      expect(packet.pts, `packet ${index} pts`).toBe(index * FMP4_FRAME_DURATION_TICKS);
      const startsAFragment = index % FMP4_SAMPLES_PER_FRAGMENT === 0;
      expect(packet.flags.includes("K"), `packet ${index} key flag`).toBe(startsAFragment);
    });
  });
});
