import { describe, expect, it } from "vitest";

import { WebRtcOfferUnsupportedError } from "../src/bridge/WebRtcMediaPort.js";
import { planAnswer } from "../src/media/sdpOffer.js";

const PION_OFFER = [
  "v=0",
  "o=- 4215775240449105457 1728000000 IN IP4 0.0.0.0",
  "s=-",
  "t=0 0",
  "a=msid-semantic:WMS*",
  "a=fingerprint:sha-256 0F:74:31:25:CB:A2:13:EC:28:6F:6D:2C:61:FF:5D:C2:BC:B9:DB:3D:98:14:8D:1A:BB:EA:33:0C:A4:60:A8:8E",
  "a=extmap-allow-mixed",
  "a=group:BUNDLE 0 1",
  "m=video 9 UDP/TLS/RTP/SAVPF 96 97 98 99 103 105 106",
  "c=IN IP4 0.0.0.0",
  "a=setup:actpass",
  "a=mid:0",
  "a=ice-ufrag:VtTGkGxbDyyvLyuR",
  "a=ice-pwd:WDhCbSNzmzOYoTbqHnzsKLKxOZQVHvJv",
  "a=rtcp-mux",
  "a=rtcp-rsize",
  "a=rtpmap:96 AV1/90000",
  "a=rtcp-fb:96 nack",
  "a=rtcp-fb:96 nack pli",
  "a=rtpmap:97 VP9/90000",
  "a=fmtp:97 profile-id=0",
  "a=rtpmap:98 VP9/90000",
  "a=fmtp:98 profile-id=1",
  "a=rtpmap:99 VP8/90000",
  "a=rtpmap:103 H265/90000",
  "a=fmtp:103 level-id=93;profile-id=1;tier-flag=0;tx-mode=SRST",
  "a=rtpmap:105 H264/90000",
  "a=fmtp:105 level-asymmetry-allowed=1;packetization-mode=1;profile-level-id=42e01f",
  "a=rtcp-fb:105 nack",
  "a=rtcp-fb:105 nack pli",
  "a=rtpmap:106 H264/90000",
  "a=fmtp:106 level-asymmetry-allowed=1;packetization-mode=0;profile-level-id=42e01f",
  "a=extmap:1 http://www.ietf.org/id/draft-holmer-rmcat-transport-wide-cc-extensions-01",
  "a=recvonly",
  "m=audio 9 UDP/TLS/RTP/SAVPF 111 9 0 8",
  "c=IN IP4 0.0.0.0",
  "a=setup:actpass",
  "a=mid:1",
  "a=ice-ufrag:VtTGkGxbDyyvLyuR",
  "a=ice-pwd:WDhCbSNzmzOYoTbqHnzsKLKxOZQVHvJv",
  "a=rtcp-mux",
  "a=rtcp-rsize",
  "a=rtpmap:111 opus/48000/2",
  "a=fmtp:111 minptime=10;useinbandfec=1;stereo=1;sprop-stereo=1",
  "a=rtpmap:9 G722/8000",
  "a=rtpmap:0 PCMU/8000",
  "a=rtpmap:8 PCMA/8000",
  "a=recvonly",
  "",
].join("\r\n");

function videoOnly(mLine: string, ...attributes: string[]): string {
  return ["v=0", "o=- 1 1 IN IP4 0.0.0.0", "s=-", "t=0 0", mLine, ...attributes, ""].join("\r\n");
}

describe("planAnswer", () => {
  it("sends on pion's mid 0 under the packetization-mode 1 H.264 type it offered, and idles the audio", () => {
    const plan = planAnswer(PION_OFFER);

    expect(plan.video).toEqual({
      mid: "0",
      payloadType: 105,
      fmtp: "level-asymmetry-allowed=1;packetization-mode=1;profile-level-id=42e01f",
    });
    expect(plan.idle).toEqual([
      {
        kind: "audio",
        mid: "1",
        format: { payloadType: 111, encoding: "opus/48000/2", fmtp: "minptime=10;useinbandfec=1;stereo=1;sprop-stereo=1" },
      },
    ]);
  });

  it("prefers a later packetization-mode 1 type over an earlier mode 0 one", () => {
    const plan = planAnswer(
      videoOnly(
        "m=video 9 UDP/TLS/RTP/SAVPF 106 105",
        "a=mid:v",
        "a=rtpmap:106 H264/90000",
        "a=fmtp:106 packetization-mode=0;profile-level-id=42e01f",
        "a=rtpmap:105 h264/90000",
        "a=fmtp:105 profile-level-id=640c1f; packetization-mode=1",
        "a=recvonly",
      ),
    );

    expect(plan.video).toMatchObject({ mid: "v", payloadType: 105 });
  });

  it.each([
    ["H.264 only at packetization-mode 0", "a=rtpmap:106 H264/90000\r\na=fmtp:106 packetization-mode=0"],
    ["H.264 with no packetization-mode, which is mode 0", "a=rtpmap:106 H264/90000\r\na=fmtp:106 profile-level-id=42e01f"],
    ["no H.264 at all", "a=rtpmap:106 VP8/90000"],
  ])("refuses an offer carrying %s", (_label, attributes) => {
    const offer = videoOnly("m=video 9 UDP/TLS/RTP/SAVPF 106", "a=mid:0", attributes, "a=recvonly");

    expect(() => planAnswer(offer)).toThrow(WebRtcOfferUnsupportedError);
  });

  it("does not send on a video m-line the controller only sends on, or one it rejected", () => {
    const h264 = ["a=rtpmap:105 H264/90000", "a=fmtp:105 packetization-mode=1"];
    const offer = [
      "v=0",
      "o=- 1 1 IN IP4 0.0.0.0",
      "s=-",
      "t=0 0",
      "m=video 9 UDP/TLS/RTP/SAVPF 105",
      "a=mid:a",
      ...h264,
      "a=sendonly",
      "m=video 0 UDP/TLS/RTP/SAVPF 105",
      "a=mid:b",
      ...h264,
      "a=recvonly",
      "m=video 9 UDP/TLS/RTP/SAVPF 105",
      ...h264,
      "",
    ].join("\r\n");

    const plan = planAnswer(offer);

    expect(plan.video.mid).toBe("2");
    expect(plan.idle.map((idle) => idle.mid)).toEqual(["a"]);
  });

  it("answers every other audio or video m-line inactive, even one whose formats name no codec", () => {
    const offer = [
      "v=0",
      "o=- 1 1 IN IP4 0.0.0.0",
      "s=-",
      "t=0 0",
      "m=video 9 UDP/TLS/RTP/SAVPF 105",
      "a=mid:v",
      "a=rtpmap:105 H264/90000",
      "a=fmtp:105 packetization-mode=1",
      "a=recvonly",
      "m=audio 9 UDP/TLS/RTP/SAVPF 18 13",
      "a=mid:a",
      "a=recvonly",
      "m=video 9 UDP/TLS/RTP/SAVPF 120",
      "a=mid:w",
      "a=recvonly",
      "",
    ].join("\r\n");

    const plan = planAnswer(offer);

    expect(plan.idle.map((idle) => [idle.kind, idle.mid, idle.format.payloadType])).toEqual([
      ["audio", "a", 18],
      ["video", "w", 120],
    ]);
    expect(plan.idle.every((idle) => idle.format.encoding.includes("/"))).toBe(true);
  });

  it("refuses an offer whose only H.264 video m-line is the controller's own send direction", () => {
    const offer = videoOnly(
      "m=video 9 UDP/TLS/RTP/SAVPF 105",
      "a=mid:0",
      "a=rtpmap:105 H264/90000",
      "a=fmtp:105 packetization-mode=1",
      "a=sendonly",
    );

    expect(() => planAnswer(offer)).toThrow(WebRtcOfferUnsupportedError);
  });
});
