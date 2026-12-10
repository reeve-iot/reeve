import { execFileSync } from "node:child_process";
import { mkdtempSync, readFileSync, rmSync } from "node:fs";
import { tmpdir } from "node:os";
import { join } from "node:path";

import { describe, expect, it } from "vitest";

import { Fmp4Demuxer } from "../src/media/fmp4.js";
import type { H264Sample } from "../src/media/fmp4.js";

import {
  DEFAULT_PPS,
  DEFAULT_SPS,
  DEFAULT_TIMESCALE,
  DEFAULT_TRACK_ID,
  FLAGS_DELTA_FRAME,
  FLAGS_KEY_FRAME,
  FragmentSpec,
  SAMPLE_ENTRY_BODY,
  SampleSpec,
  VISUAL_SAMPLE_ENTRY_BODY,
  avcc,
  avccNalTypes,
  box,
  buildFragment,
  concat,
  fourcc,
  fullBox,
  initSegment,
  largeBox,
  nal,
  tfhdBox,
  trunBox,
  u32,
} from "./fmp4Fixtures.js";

function pushAll(demuxer: Fmp4Demuxer, stream: Uint8Array, chunkSize: number): H264Sample[] {
  const out: H264Sample[] = [];
  for (let at = 0; at < stream.length; at += chunkSize) {
    out.push(...demuxer.push(stream.subarray(at, Math.min(at + chunkSize, stream.length))));
  }
  return out;
}

function simpleStream(): { stream: Uint8Array; samples: readonly Uint8Array[] } {
  const samples = [
    avcc(3, nal(7, 12, 0x11), nal(8, 8, 0x22), nal(5, 400, 0x33)),
    avcc(3, nal(1, 120, 0x44)),
    avcc(3, nal(1, 96, 0x55)),
  ];
  const fragment = buildFragment({
    sequenceNumber: 7,
    trafs: [
      {
        baseMediaDecodeTime: 90_000,
        firstSampleFlags: FLAGS_KEY_FRAME,
        defaultSampleFlags: FLAGS_DELTA_FRAME,
        samples: [
          { data: samples[0]!, duration: 3000 },
          { data: samples[1]!, duration: 3000 },
          { data: samples[2]!, duration: 3000 },
        ],
      },
    ],
  });
  return { stream: concat(initSegment(), fragment.bytes), samples };
}

function multiFragmentStream(fragmentCount: number): { stream: Uint8Array; samples: Uint8Array[] } {
  const samples: Uint8Array[] = [];
  const fragments: Uint8Array[] = [];
  for (let f = 0; f < fragmentCount; f += 1) {
    const specs: SampleSpec[] = [];
    for (let s = 0; s < 3; s += 1) {
      const marker = (f * 3 + s + 1) & 0xff;
      const data = s === 0 ? avcc(3, nal(5, 220 + s, marker)) : avcc(3, nal(1, 140 + s, marker));
      samples.push(data);
      specs.push({ data, duration: 3000 });
    }
    fragments.push(
      buildFragment({ sequenceNumber: f + 1, trafs: [{ baseMediaDecodeTime: f * 9000, samples: specs }] }).bytes,
    );
  }
  return { stream: concat(initSegment(), ...fragments), samples };
}

describe("fMP4 fixtures", () => {
  it("puts the avc1 child boxes exactly 78 bytes into the box body", () => {
    expect(SAMPLE_ENTRY_BODY).toHaveLength(8);
    expect(VISUAL_SAMPLE_ENTRY_BODY).toHaveLength(70);
  });
});

describe("Fmp4Demuxer — moov", () => {
  it("reads SPS, PPS, the AVCC length width and the profile/level out of avcC", () => {
    const demuxer = new Fmp4Demuxer();
    demuxer.push(initSegment({ avcC: { lengthSizeMinusOne: 2, profileIdc: 0x4d, levelIdc: 0x28 } }));

    expect(demuxer.timescale).toBe(DEFAULT_TIMESCALE);
    const parameters = demuxer.parameters;
    expect(parameters).toBeDefined();
    expect(parameters!.sps).toHaveLength(1);
    expect(Array.from(parameters!.sps[0]!)).toEqual(Array.from(DEFAULT_SPS));
    expect(parameters!.pps).toHaveLength(1);
    expect(Array.from(parameters!.pps[0]!)).toEqual(Array.from(DEFAULT_PPS));
    expect(parameters!.lengthSizeMinusOne).toBe(2);
    expect(parameters!.profileIdc).toBe(0x4d);
    expect(parameters!.levelIdc).toBe(0x28);
  });

  it("reads several parameter sets", () => {
    const secondSps = Uint8Array.from([0x67, 0x42, 0xc0, 0x1e]);
    const secondPps = Uint8Array.from([0x68, 0xce, 0x30, 0xa4, 0x80]);
    const demuxer = new Fmp4Demuxer();
    demuxer.push(initSegment({ avcC: { sps: [DEFAULT_SPS, secondSps], pps: [DEFAULT_PPS, secondPps] } }));

    expect(demuxer.parameters!.sps.map((s) => s.length)).toEqual([DEFAULT_SPS.length, secondSps.length]);
    expect(demuxer.parameters!.pps.map((p) => p.length)).toEqual([DEFAULT_PPS.length, secondPps.length]);
  });

  it("reads a version-1 mdhd timescale", () => {
    const demuxer = new Fmp4Demuxer();
    demuxer.push(initSegment({ timescale: 12_800, mdhdVersion: 1 }));
    expect(demuxer.timescale).toBe(12_800);
  });

  it("walks past a track that carries no avcC and takes the video one", () => {
    const demuxer = new Fmp4Demuxer();
    demuxer.push(initSegment({ withAudioTrackFirst: true, timescale: 30_000 }));

    expect(demuxer.timescale).toBe(30_000);
    expect(demuxer.parameters).toBeDefined();
  });

  it("reports nothing before moov has been seen", () => {
    const demuxer = new Fmp4Demuxer();
    expect(demuxer.timescale).toBeUndefined();
    expect(demuxer.parameters).toBeUndefined();
  });
});

describe("Fmp4Demuxer — fragments", () => {
  it("emits one AVCC sample per trun entry, sliced out of the mdat verbatim", () => {
    const { stream, samples } = simpleStream();
    const demuxer = new Fmp4Demuxer();
    const emitted = demuxer.push(stream);

    expect(emitted).toHaveLength(3);
    expect(emitted.map((s) => Array.from(s.data))).toEqual(samples.map((s) => Array.from(s)));
    expect(demuxer.fragmentSequenceNumber).toBe(7);
  });

  it("anchors decode timestamps on tfdt plus the running sum of durations", () => {
    const { stream } = simpleStream();
    const emitted = new Fmp4Demuxer().push(stream);

    expect(emitted.map((s) => s.timestampTicks)).toEqual([90_000, 93_000, 96_000]);
    expect(emitted.map((s) => s.durationTicks)).toEqual([3000, 3000, 3000]);
  });

  it("carries the decode timestamp across a fragment that omits tfdt", () => {
    const first = buildFragment({
      trafs: [{ baseMediaDecodeTime: 1000, samples: [{ data: avcc(3, nal(5, 50, 1)), duration: 400 }] }],
    });
    const second = buildFragment({
      sequenceNumber: 2,
      trafs: [{ samples: [{ data: avcc(3, nal(1, 60, 2)), duration: 400 }] }],
    });

    const demuxer = new Fmp4Demuxer();
    demuxer.push(initSegment());
    expect(demuxer.push(first.bytes)[0]!.timestampTicks).toBe(1000);
    expect(demuxer.push(second.bytes)[0]!.timestampTicks).toBe(1400);
  });

  it("reads a 64-bit tfdt baseMediaDecodeTime", () => {
    const base = 0x1_0000_0001;
    const fragment = buildFragment({
      trafs: [
        {
          baseMediaDecodeTime: base,
          tfdtVersion: 1,
          samples: [{ data: avcc(3, nal(5, 40, 9)), duration: 100 }],
        },
      ],
    });

    const demuxer = new Fmp4Demuxer();
    demuxer.push(initSegment());
    expect(demuxer.push(fragment.bytes)[0]!.timestampTicks).toBe(base);
  });

  it("falls back to the tfhd defaults when trun omits duration, size and flags", () => {
    const payload = avcc(3, nal(1, 96, 0x7e));
    const fragment = buildFragment({
      trafs: [
        {
          baseMediaDecodeTime: 5000,
          defaultSampleDuration: 1500,
          defaultSampleSize: payload.length,
          defaultSampleFlags: FLAGS_DELTA_FRAME,
          withSampleDurations: false,
          withSampleSizes: false,
          samples: [{ data: payload }, { data: payload }],
        },
      ],
    });

    const demuxer = new Fmp4Demuxer();
    demuxer.push(initSegment());
    const emitted = demuxer.push(fragment.bytes);

    expect(emitted).toHaveLength(2);
    expect(emitted.map((s) => s.durationTicks)).toEqual([1500, 1500]);
    expect(emitted.map((s) => s.timestampTicks)).toEqual([5000, 6500]);
    expect(emitted.every((s) => s.data.length === payload.length)).toBe(true);
    expect(emitted.map((s) => s.isKeyFrame)).toEqual([false, false]);
  });

  it("falls back to the trex movie-level defaults when neither trun nor tfhd carries them", () => {
    const payload = avcc(3, nal(1, 64, 0x3c));
    const fragment = buildFragment({
      trafs: [
        {
          baseMediaDecodeTime: 0,
          withSampleDurations: false,
          withSampleSizes: false,
          samples: [{ data: payload }, { data: payload }],
        },
      ],
    });

    const demuxer = new Fmp4Demuxer();
    demuxer.push(
      initSegment({
        trex: {
          trackId: DEFAULT_TRACK_ID,
          defaultSampleDuration: 900,
          defaultSampleSize: payload.length,
          defaultSampleFlags: FLAGS_DELTA_FRAME,
        },
      }),
    );
    const emitted = demuxer.push(fragment.bytes);

    expect(emitted.map((s) => s.durationTicks)).toEqual([900, 900]);
    expect(emitted.map((s) => s.timestampTicks)).toEqual([0, 900]);
    expect(emitted.map((s) => s.data.length)).toEqual([payload.length, payload.length]);
  });

  it("skips the sample-description-index field when tfhd declares one", () => {
    const payload = avcc(3, nal(5, 80, 0x1d));
    const fragment = buildFragment({
      trafs: [{ baseMediaDecodeTime: 10, sampleDescriptionIndex: 1, samples: [{ data: payload, duration: 50 }] }],
    });

    const demuxer = new Fmp4Demuxer();
    demuxer.push(initSegment());
    const emitted = demuxer.push(fragment.bytes);

    expect(emitted).toHaveLength(1);
    expect(Array.from(emitted[0]!.data)).toEqual(Array.from(payload));
  });

  it("reads per-sample composition offsets, signed under trun version 1", () => {
    const fragment = buildFragment({
      trafs: [
        {
          baseMediaDecodeTime: 0,
          trunVersion: 1,
          withCompositionOffsets: true,
          samples: [
            { data: avcc(3, nal(5, 40, 1)), duration: 100, compositionOffset: 200 },
            { data: avcc(3, nal(1, 40, 2)), duration: 100, compositionOffset: -100 },
          ],
        },
      ],
    });

    const demuxer = new Fmp4Demuxer();
    demuxer.push(initSegment());
    const emitted = demuxer.push(fragment.bytes);

    expect(emitted.map((s) => s.compositionOffsetTicks)).toEqual([200, -100]);
  });

  it("honours a tfhd base-data-offset instead of the moof-relative default", () => {
    const payload = avcc(3, nal(5, 200, 0x6b));
    const init = initSegment();
    const spec = (baseDataOffset: number): FragmentSpec => ({
      leadingPad: 24,
      trafs: [
        {
          baseMediaDecodeTime: 0,
          baseDataOffset,
          withDataOffset: false,
          samples: [{ data: payload, duration: 100 }],
        },
      ],
    });

    const probe = buildFragment(spec(0));
    const absolute = init.length + probe.sampleDataOffsets[0]!;
    const fragment = buildFragment(spec(absolute));

    const demuxer = new Fmp4Demuxer();
    const emitted = pushAll(demuxer, concat(init, fragment.bytes), 64);

    expect(emitted).toHaveLength(1);
    expect(Array.from(emitted[0]!.data)).toEqual(Array.from(payload));
  });

  it("continues a second trun where the first one ended when it declares no data-offset", () => {
    const first = [avcc(3, nal(5, 120, 0xa1)), avcc(3, nal(1, 90, 0xa2))];
    const second = [avcc(3, nal(1, 70, 0xa3)), avcc(3, nal(1, 60, 0xa4))];
    const payload = concat(...first, ...second);

    const assemble = (dataOffset: number): Uint8Array =>
      box(
        "moof",
        fullBox("mfhd", 0, 0, u32(1)),
        box(
          "traf",
          tfhdBox({ samples: [] }),
          fullBox("tfdt", 0, 0, u32(0)),
          trunBox({ samples: first.map((data) => ({ data, duration: 100 })) }, dataOffset),
          trunBox({ samples: second.map((data) => ({ data, duration: 100 })), withDataOffset: false }, 0),
        ),
      );
    const probe = assemble(0);
    const moof = assemble(probe.length + 8);
    expect(moof).toHaveLength(probe.length);

    const emitted = pushAll(new Fmp4Demuxer(), concat(initSegment(), moof, box("mdat", payload)), 37);

    expect(emitted.map((s) => Array.from(s.data))).toEqual([...first, ...second].map((s) => Array.from(s)));
    expect(emitted.map((s) => s.timestampTicks)).toEqual([0, 100, 200, 300]);
  });

  it("ignores trafs belonging to a track the moov never declared", () => {
    const audio = avcc(3, nal(1, 64, 0xa0));
    const video = avcc(3, nal(5, 150, 0xb0));
    const fragment = buildFragment({
      trafs: [
        { trackId: DEFAULT_TRACK_ID + 1, baseMediaDecodeTime: 0, samples: [{ data: audio, duration: 1024 }] },
        { trackId: DEFAULT_TRACK_ID, baseMediaDecodeTime: 0, samples: [{ data: video, duration: 3000 }] },
      ],
    });

    const demuxer = new Fmp4Demuxer();
    demuxer.push(initSegment());
    const emitted = demuxer.push(fragment.bytes);

    expect(emitted).toHaveLength(1);
    expect(Array.from(emitted[0]!.data)).toEqual(Array.from(video));
  });

  it("respects a non-default AVCC length width when slicing and scanning", () => {
    const payload = avcc(1, nal(5, 90, 0x2f));
    const fragment = buildFragment({
      trafs: [{ baseMediaDecodeTime: 0, samples: [{ data: payload, duration: 100 }] }],
    });

    const demuxer = new Fmp4Demuxer();
    demuxer.push(initSegment({ avcC: { lengthSizeMinusOne: 1 } }));
    const emitted = demuxer.push(fragment.bytes);

    expect(emitted).toHaveLength(1);
    expect(avccNalTypes(emitted[0]!.data, 2)).toEqual([5]);
    expect(emitted[0]!.isKeyFrame).toBe(true);
  });
});

describe("Fmp4Demuxer — key frames", () => {
  it("takes the sample flags over the NAL payload when the flags are present", () => {
    const keyed = avcc(3, nal(1, 100, 0xc1));
    const delta = avcc(3, nal(5, 100, 0xc2));
    const fragment = buildFragment({
      trafs: [
        {
          baseMediaDecodeTime: 0,
          withSampleFlags: true,
          samples: [
            { data: keyed, duration: 100, flags: FLAGS_KEY_FRAME },
            { data: delta, duration: 100, flags: FLAGS_DELTA_FRAME },
          ],
        },
      ],
    });

    const demuxer = new Fmp4Demuxer();
    demuxer.push(initSegment());
    expect(demuxer.push(fragment.bytes).map((s) => s.isKeyFrame)).toEqual([true, false]);
  });

  it("lets trun first-sample-flags override the tfhd default for the leading sample", () => {
    const fragment = buildFragment({
      trafs: [
        {
          baseMediaDecodeTime: 0,
          firstSampleFlags: FLAGS_KEY_FRAME,
          defaultSampleFlags: FLAGS_DELTA_FRAME,
          samples: [
            { data: avcc(3, nal(1, 80, 0xd1)), duration: 100 },
            { data: avcc(3, nal(1, 80, 0xd2)), duration: 100 },
            { data: avcc(3, nal(1, 80, 0xd3)), duration: 100 },
          ],
        },
      ],
    });

    const demuxer = new Fmp4Demuxer();
    demuxer.push(initSegment());
    expect(demuxer.push(fragment.bytes).map((s) => s.isKeyFrame)).toEqual([true, false, false]);
  });

  it("scans the AVCC NAL headers for an IDR when no flags are present anywhere", () => {
    const fragment = buildFragment({
      trafs: [
        {
          baseMediaDecodeTime: 0,
          samples: [
            { data: avcc(3, nal(1, 70, 0xe1)), duration: 100 },
            { data: avcc(3, nal(7, 10, 0xe2), nal(8, 6, 0xe3), nal(5, 200, 0xe4)), duration: 100 },
            { data: avcc(3, nal(1, 70, 0xe5)), duration: 100 },
          ],
        },
      ],
    });

    const demuxer = new Fmp4Demuxer();
    demuxer.push(initSegment());
    expect(demuxer.push(fragment.bytes).map((s) => s.isKeyFrame)).toEqual([false, true, false]);
  });

  it("treats an all-zero sample-flags word as carrying no opinion and scans instead", () => {
    const fragment = buildFragment({
      trafs: [
        {
          baseMediaDecodeTime: 0,
          defaultSampleFlags: 0,
          samples: [
            { data: avcc(3, nal(1, 70, 0xf1)), duration: 100 },
            { data: avcc(3, nal(5, 70, 0xf2)), duration: 100 },
          ],
        },
      ],
    });

    const demuxer = new Fmp4Demuxer();
    demuxer.push(initSegment());
    expect(demuxer.push(fragment.bytes).map((s) => s.isKeyFrame)).toEqual([false, true]);
  });
});

describe("Fmp4Demuxer — chunk boundaries", () => {
  it("produces byte-identical samples whether the stream arrives whole or one byte at a time", () => {
    const { stream } = simpleStream();

    const whole = new Fmp4Demuxer().push(stream).map((s) => ({ ...s, data: Array.from(s.data) }));
    const byByte = pushAll(new Fmp4Demuxer(), stream, 1).map((s) => ({ ...s, data: Array.from(s.data) }));

    expect(byByte).toEqual(whole);
    expect(whole).toHaveLength(3);
  });

  it("produces the same samples at every split size", () => {
    const { stream } = simpleStream();
    const reference = new Fmp4Demuxer().push(stream).map((s) => ({ ...s, data: Array.from(s.data) }));
    expect(reference).toHaveLength(3);

    for (const chunkSize of [1, 2, 3, 5, 7, 8, 9, 16, 17, 64, 255, 512, 4096, stream.length + 1]) {
      const split = pushAll(new Fmp4Demuxer(), stream, chunkSize).map((s) => ({ ...s, data: Array.from(s.data) }));
      expect(split, `chunk size ${chunkSize}`).toEqual(reference);
    }
  });

  it("produces the same samples under a pseudo-random split", () => {
    const { stream } = simpleStream();
    const reference = new Fmp4Demuxer().push(stream).map((s) => ({ ...s, data: Array.from(s.data) }));
    expect(reference).toHaveLength(3);

    let seed = 0x1234_5678;
    const next = (): number => {
      seed = (Math.imul(seed, 1_103_515_245) + 12_345) >>> 0;
      return seed;
    };

    const demuxer = new Fmp4Demuxer();
    const emitted: H264Sample[] = [];
    let at = 0;
    while (at < stream.length) {
      const size = 1 + (next() % 97);
      emitted.push(...demuxer.push(stream.subarray(at, Math.min(at + size, stream.length))));
      at += size;
    }

    expect(emitted.map((s) => ({ ...s, data: Array.from(s.data) }))).toEqual(reference);
  });

  it("keeps every emitted sample intact while later fragments stream in over the same buffer", () => {
    const { stream, samples } = multiFragmentStream(12);
    const emitted = pushAll(new Fmp4Demuxer(), stream, 1);

    expect(emitted).toHaveLength(samples.length);
    expect(emitted.map((s) => Array.from(s.data))).toEqual(samples.map((s) => Array.from(s)));
    expect(emitted.map((s) => s.isKeyFrame)).toEqual(samples.map((_, i) => i % 3 === 0));
    expect(emitted.map((s) => s.timestampTicks)).toEqual(samples.map((_, i) => i * 3000));
  });

  it("yields nothing for a moof whose mdat has not arrived, then the samples once it does", () => {
    const payload = avcc(3, nal(5, 300, 0x8c));
    const fragment = buildFragment({
      trafs: [{ baseMediaDecodeTime: 0, samples: [{ data: payload, duration: 100 }] }],
    });
    const stream = concat(initSegment(), fragment.bytes);
    const cut = stream.length - fragment.mdatHeaderLength - payload.length + 40;

    const demuxer = new Fmp4Demuxer();
    expect(demuxer.push(stream.subarray(0, cut))).toHaveLength(0);
    expect(demuxer.bufferedBytes).toBeGreaterThan(0);

    const emitted = demuxer.push(stream.subarray(cut));
    expect(emitted).toHaveLength(1);
    expect(Array.from(emitted[0]!.data)).toEqual(Array.from(payload));
  });
});

describe("Fmp4Demuxer — robustness", () => {
  it("skips unknown and irrelevant boxes by their declared size", () => {
    const { stream, samples } = simpleStream();
    const init = initSegment();
    const fragmentBytes = stream.subarray(init.length);
    const noisy = concat(
      init,
      box("free", new Uint8Array(17).fill(0xcc)),
      box("sidx", new Uint8Array(44).fill(0xdd)),
      box("styp", fourcc("msdh"), u32(0), fourcc("msdh")),
      fragmentBytes,
      box("emsg", new Uint8Array(31).fill(0xee)),
      box("skip", new Uint8Array(3)),
    );

    const emitted = pushAll(new Fmp4Demuxer(), noisy, 13);
    expect(emitted.map((s) => Array.from(s.data))).toEqual(samples.map((s) => Array.from(s)));
  });

  it("does not hang on a box that declares size 0", () => {
    const stream = concat(initSegment(), concat(u32(0), fourcc("mdat"), new Uint8Array(64)));
    const demuxer = new Fmp4Demuxer();

    expect(demuxer.push(stream)).toHaveLength(0);
    expect(demuxer.push(new Uint8Array(4096))).toHaveLength(0);
    expect(demuxer.halted).toBe(true);
    expect(demuxer.bufferedBytes).toBe(0);
  });

  it("stops on a box whose declared size cannot be a real box", () => {
    const demuxer = new Fmp4Demuxer();
    demuxer.push(initSegment());
    expect(demuxer.push(concat(u32(3), fourcc("mdat")))).toHaveLength(0);
    expect(demuxer.halted).toBe(true);
  });

  it("stops on an absurd box size rather than buffering towards it forever", () => {
    const demuxer = new Fmp4Demuxer();
    demuxer.push(initSegment());
    demuxer.push(concat(u32(0xffff_fff0), fourcc("mdat")));

    expect(demuxer.halted).toBe(true);
    expect(demuxer.bufferedBytes).toBe(0);
    expect(demuxer.push(new Uint8Array(1024))).toHaveLength(0);
  });

  it("returns nothing for a stream that is nothing but noise", () => {
    const demuxer = new Fmp4Demuxer();
    const noise = new Uint8Array(1024);
    for (let i = 0; i < noise.length; i += 1) {
      noise[i] = (i * 37) & 0xff;
    }
    expect(() => demuxer.push(noise)).not.toThrow();
  });

  it("survives an mdat that arrives with no moof in front of it", () => {
    const demuxer = new Fmp4Demuxer();
    demuxer.push(initSegment());
    expect(demuxer.push(box("mdat", new Uint8Array(256).fill(0x99)))).toHaveLength(0);
  });

  it("survives a truncated init segment", () => {
    const init = initSegment();
    const demuxer = new Fmp4Demuxer();
    expect(demuxer.push(init.subarray(0, init.length - 30))).toHaveLength(0);
    expect(demuxer.parameters).toBeUndefined();
  });

  it("handles 64-bit box sizes on the fragment's mdat", () => {
    const payload = avcc(3, nal(5, 512, 0x4d));
    const fragment = buildFragment({
      largeMdat: true,
      trafs: [{ baseMediaDecodeTime: 0, samples: [{ data: payload, duration: 100 }] }],
    });

    const emitted = pushAll(new Fmp4Demuxer(), concat(initSegment(), fragment.bytes), 31);
    expect(emitted).toHaveLength(1);
    expect(Array.from(emitted[0]!.data)).toEqual(Array.from(payload));
  });

  it("handles a 64-bit box size on an unknown box it has to skip", () => {
    const { stream, samples } = simpleStream();
    const init = initSegment();
    const noisy = concat(init, largeBox("free", new Uint8Array(120).fill(0x77)), stream.subarray(init.length));

    const emitted = pushAll(new Fmp4Demuxer(), noisy, 29);
    expect(emitted.map((s) => Array.from(s.data))).toEqual(samples.map((s) => Array.from(s)));
  });
});

describe("Fmp4Demuxer — memory", () => {
  it("drops a fragment's bytes once its samples are out", () => {
    const payload = avcc(3, nal(5, 2000, 0x31));
    const fragment = buildFragment({
      trafs: [{ baseMediaDecodeTime: 0, samples: [{ data: payload, duration: 100 }] }],
    });

    const demuxer = new Fmp4Demuxer();
    demuxer.push(initSegment());
    expect(demuxer.bufferedBytes).toBe(0);
    demuxer.push(fragment.bytes);
    expect(demuxer.bufferedBytes).toBe(0);
  });

  it("stays bounded by one fragment across a long stream", () => {
    const payload = avcc(3, nal(5, 1500, 0x62), nal(1, 900, 0x63));
    const fragmentCount = 200;
    const fragments: Uint8Array[] = [];
    for (let i = 0; i < fragmentCount; i += 1) {
      fragments.push(
        buildFragment({
          sequenceNumber: i + 1,
          trafs: [
            {
              baseMediaDecodeTime: i * 3000,
              samples: [
                { data: payload, duration: 1000 },
                { data: payload, duration: 1000 },
                { data: payload, duration: 1000 },
              ],
            },
          ],
        }).bytes,
      );
    }
    const oneFragment = fragments[0]!.length;
    const stream = concat(initSegment(), ...fragments);

    const demuxer = new Fmp4Demuxer();
    let emitted = 0;
    let peak = 0;
    for (let at = 0; at < stream.length; at += 64) {
      emitted += demuxer.push(stream.subarray(at, Math.min(at + 64, stream.length))).length;
      peak = Math.max(peak, demuxer.bufferedBytes);
    }

    expect(emitted).toBe(fragmentCount * 3);
    expect(stream.length).toBeGreaterThan(oneFragment * 100);
    expect(peak).toBeLessThan(oneFragment * 2);
    expect(demuxer.bufferedBytes).toBe(0);
  });
});

function ffmpegFragment(): Uint8Array | undefined {
  let directory: string | undefined;
  try {
    directory = mkdtempSync(join(tmpdir(), "reeve-fmp4-"));
    const out = join(directory, "stream.mp4");
    execFileSync(
      "ffmpeg",
      [
        "-hide_banner",
        "-loglevel",
        "error",
        "-f",
        "lavfi",
        "-i",
        "testsrc=size=320x240:rate=10:duration=2",
        "-c:v",
        "libx264",
        "-preset",
        "ultrafast",
        "-pix_fmt",
        "yuv420p",
        "-g",
        "10",
        "-an",
        "-movflags",
        "+frag_keyframe+empty_moov+default_base_moof",
        "-f",
        "mp4",
        out,
      ],
      { stdio: "ignore", timeout: 60_000 },
    );
    return new Uint8Array(readFileSync(out));
  } catch {
    return undefined;
  } finally {
    if (directory !== undefined) {
      rmSync(directory, { recursive: true, force: true });
    }
  }
}

const realStream = ffmpegFragment();

describe.skipIf(realStream === undefined)("Fmp4Demuxer — a real ffmpeg fMP4", () => {
  it("reads the parameter sets and every access unit out of it", () => {
    const stream = realStream!;
    const demuxer = new Fmp4Demuxer();
    const emitted = pushAll(demuxer, stream, 1387);

    expect(demuxer.parameters).toBeDefined();
    expect(demuxer.parameters!.sps.length).toBeGreaterThan(0);
    expect(demuxer.parameters!.pps.length).toBeGreaterThan(0);
    expect(demuxer.parameters!.sps[0]![0]! & 0x1f).toBe(7);
    expect(demuxer.parameters!.pps[0]![0]! & 0x1f).toBe(8);
    expect(demuxer.timescale).toBeGreaterThan(0);

    expect(emitted.length).toBeGreaterThanOrEqual(20);
    expect(emitted.some((s) => s.isKeyFrame)).toBe(true);
    expect(demuxer.bufferedBytes).toBe(0);

    const lengthSize = demuxer.parameters!.lengthSizeMinusOne + 1;
    for (const sample of emitted) {
      expect(avccNalTypes(sample.data, lengthSize).length).toBeGreaterThan(0);
    }

    for (let i = 1; i < emitted.length; i += 1) {
      expect(emitted[i]!.timestampTicks).toBeGreaterThanOrEqual(emitted[i - 1]!.timestampTicks);
    }
  });

  it("reads it identically when it arrives one byte at a time", () => {
    const stream = realStream!;
    const whole = new Fmp4Demuxer().push(stream).map((s) => ({ ...s, data: Array.from(s.data) }));
    expect(whole.length).toBeGreaterThanOrEqual(20);
    const byByte = pushAll(new Fmp4Demuxer(), stream, 1).map((s) => ({ ...s, data: Array.from(s.data) }));
    expect(byByte).toEqual(whole);
  });
});
