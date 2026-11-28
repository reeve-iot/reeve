import { describe, expect, it } from 'vitest'

import { codecsFromMimeType, codecsFromSdp } from './cameraCodecs'

const answer = (...media: string[]) =>
  ['v=0', 'o=- 1 1 IN IP4 192.0.2.10', 's=-', 't=0 0', ...media].join('\r\n')

describe('codecsFromSdp', () => {
  it('names the codec each track settled on', () => {
    const sdp = answer(
      'm=video 9 UDP/TLS/RTP/SAVPF 96',
      'a=rtpmap:96 H264/90000',
      'm=audio 9 UDP/TLS/RTP/SAVPF 111',
      'a=rtpmap:111 opus/48000/2',
    )

    expect(codecsFromSdp(sdp)).toEqual({ video: 'H264', audio: 'Opus' })
  })

  it('reports a refused track as no codec at all', () => {
    const sdp = answer(
      'm=video 9 UDP/TLS/RTP/SAVPF 96',
      'a=rtpmap:96 H264/90000',
      'm=audio 0 UDP/TLS/RTP/SAVPF 111',
      'a=rtpmap:111 opus/48000/2',
    )

    expect(codecsFromSdp(sdp)).toEqual({ video: 'H264', audio: null })
  })

  it('reports an inactive track as no codec at all', () => {
    const sdp = answer('m=audio 9 UDP/TLS/RTP/SAVPF 111', 'a=rtpmap:111 opus/48000/2', 'a=inactive')

    expect(codecsFromSdp(sdp).audio).toBeNull()
  })

  it('reads the codec of a track the answer never mentions as absent', () => {
    const sdp = answer('m=video 9 UDP/TLS/RTP/SAVPF 96', 'a=rtpmap:96 H264/90000')

    expect(codecsFromSdp(sdp).audio).toBeNull()
  })

  it('skips the payload types that only repair the media', () => {
    const sdp = answer(
      'm=video 9 UDP/TLS/RTP/SAVPF 97 96',
      'a=rtpmap:97 rtx/90000',
      'a=rtpmap:96 H264/90000',
    )

    expect(codecsFromSdp(sdp).video).toBe('H264')
  })

  it('names a static payload type the answer did not map', () => {
    const sdp = answer('m=audio 9 UDP/TLS/RTP/SAVPF 9')

    expect(codecsFromSdp(sdp).audio).toBe('G722')
  })

  it('names the first usable codec when the answer kept more than one', () => {
    const sdp = answer(
      'm=video 9 UDP/TLS/RTP/SAVPF 96 98',
      'a=rtpmap:96 H264/90000',
      'a=rtpmap:98 VP8/90000',
    )

    expect(codecsFromSdp(sdp).video).toBe('H264')
  })

  it('does not read one track rtpmap under the other track number', () => {
    const sdp = answer(
      'm=video 9 UDP/TLS/RTP/SAVPF 96',
      'a=rtpmap:96 H264/90000',
      'm=audio 9 UDP/TLS/RTP/SAVPF 96',
      'a=rtpmap:96 opus/48000/2',
    )

    expect(codecsFromSdp(sdp)).toEqual({ video: 'H264', audio: 'Opus' })
  })

  it('is not fooled by a payload type named after an inherited property', () => {
    const sdp = answer('m=video 9 UDP/TLS/RTP/SAVPF toString constructor 96', 'a=rtpmap:96 H264/90000')

    expect(codecsFromSdp(sdp).video).toBe('H264')
  })

  it('keeps the tracks apart when only one of them is present', () => {
    const sdp = answer('m=audio 9 UDP/TLS/RTP/SAVPF 111', 'a=rtpmap:111 opus/48000/2')

    expect(codecsFromSdp(sdp)).toEqual({ video: null, audio: 'Opus' })
  })

  it('reads an rtpmap only for the track it was written under', () => {
    const sdp = answer(
      'm=video 9 UDP/TLS/RTP/SAVPF 96',
      'm=audio 9 UDP/TLS/RTP/SAVPF 111',
      'a=rtpmap:111 opus/48000/2',
    )

    expect(codecsFromSdp(sdp)).toEqual({ video: null, audio: 'Opus' })
  })

  it('has nothing to say about an sdp it was never given', () => {
    expect(codecsFromSdp(null)).toEqual({ video: null, audio: null })
    expect(codecsFromSdp('')).toEqual({ video: null, audio: null })
  })
})

describe('codecsFromMimeType', () => {
  it('names both tracks of a fragmented-mp4 handshake', () => {
    expect(codecsFromMimeType('video/mp4; codecs="avc1.640028,mp4a.40.2"'))
      .toEqual({ video: 'H264', audio: 'AAC' })
  })

  it('leaves the audio slot empty for a video-only handshake', () => {
    expect(codecsFromMimeType('video/mp4; codecs="avc1.640028"'))
      .toEqual({ video: 'H264', audio: null })
  })

  it('names each track by what it is, not by where it was listed', () => {
    expect(codecsFromMimeType('video/mp4; codecs="mp4a.40.2,avc1.640028"'))
      .toEqual({ video: 'H264', audio: 'AAC' })
  })

  it('reports a codec string it does not recognise as written', () => {
    expect(codecsFromMimeType('video/mp4; codecs="mystery.1"').video).toBe('mystery.1')
  })

  it('has nothing to say about a handshake that names no codecs', () => {
    expect(codecsFromMimeType('video/mp4')).toEqual({ video: null, audio: null })
    expect(codecsFromMimeType(null)).toEqual({ video: null, audio: null })
  })

  it('names a codec the same way the container rung does', () => {
    const sdp = answer(
      'm=video 9 UDP/TLS/RTP/SAVPF 108',
      'a=rtpmap:108 H264/90000',
      'm=audio 9 UDP/TLS/RTP/SAVPF 111',
      'a=rtpmap:111 opus/48000/2',
    )

    expect(codecsFromSdp(sdp)).toEqual(codecsFromMimeType('video/mp4; codecs="avc1.42E01F, opus"'))
  })
})
