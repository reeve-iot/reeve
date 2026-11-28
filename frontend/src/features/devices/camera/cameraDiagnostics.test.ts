import { describe, expect, it } from 'vitest'

import { framesDecodedFrom, isPrivateAddress, pairClassFromStats, routeFromStats, transportOf } from './cameraDiagnostics'
import type { CameraMedia } from './useCameraMedia'

function report(...entries: Record<string, unknown>[]): RTCStatsReport {
  return new Map(entries.map((entry) => [entry.id as string, entry])) as unknown as RTCStatsReport
}

const media = (over: Partial<CameraMedia>): CameraMedia =>
  ({
    kind: 'stream',
    webRtcUrl: null,
    socketUrl: null,
    streamUrl: null,
    snapshotUrl: null,
    notice: null,
    ...over,
  }) as CameraMedia

describe('routeFromStats', () => {
  const pair = (over: Record<string, unknown> = {}) => ({
    id: 'pair-1',
    type: 'candidate-pair',
    state: 'succeeded',
    localCandidateId: 'local-1',
    ...over,
  })

  const local = (over: Record<string, unknown> = {}) => ({
    id: 'local-1',
    type: 'local-candidate',
    candidateType: 'host',
    protocol: 'udp',
    ...over,
  })

  it('names the local end of the pair the media is on', () => {
    expect(routeFromStats(report(pair(), local()))).toEqual({ candidateType: 'host', protocol: 'udp' })
  })

  it('prefers the pair the transport says it selected', () => {
    const chosen = routeFromStats(
      report(
        { id: 'transport-1', type: 'transport', selectedCandidatePairId: 'pair-2' },
        pair(),
        local(),
        pair({ id: 'pair-2', localCandidateId: 'local-2' }),
        local({ id: 'local-2', candidateType: 'srflx', protocol: 'udp' }),
      ),
    )

    expect(chosen).toEqual({ candidateType: 'srflx', protocol: 'udp' })
  })

  it('prefers a nominated pair over one that merely succeeded', () => {
    const chosen = routeFromStats(
      report(
        pair(),
        local(),
        pair({ id: 'pair-2', localCandidateId: 'local-2', nominated: true }),
        local({ id: 'local-2', candidateType: 'srflx' }),
      ),
    )

    expect(chosen.candidateType).toBe('srflx')
  })

  it('prefers the pair marked selected over one that is merely still nominated', () => {
    const chosen = routeFromStats(
      report(
        pair({ nominated: true }),
        local(),
        pair({ id: 'pair-2', localCandidateId: 'local-2', nominated: true, selected: true }),
        local({ id: 'local-2', candidateType: 'srflx', protocol: 'udp' }),
      ),
    )

    expect(chosen).toEqual({ candidateType: 'srflx', protocol: 'udp' })
  })

  it('names this end of the pair and not the far one', () => {
    const chosen = routeFromStats(
      report(
        pair({ remoteCandidateId: 'remote-1' }),
        local({ candidateType: 'srflx', protocol: 'udp' }),
        { id: 'remote-1', type: 'remote-candidate', candidateType: 'host', protocol: 'udp' },
      ),
    )

    expect(chosen).toEqual({ candidateType: 'srflx', protocol: 'udp' })
  })

  it('names no path while no pair has succeeded', () => {
    expect(routeFromStats(report(pair({ state: 'in-progress' }), local())))
      .toEqual({ candidateType: null, protocol: null })
  })

  it('has nothing to say about a report it was never given', () => {
    expect(routeFromStats(null)).toEqual({ candidateType: null, protocol: null })
  })
})

describe('transportOf', () => {
  it('names the rung the picture is actually on', () => {
    expect(transportOf(media({ webRtcUrl: '/ws', socketUrl: '/s', snapshotUrl: '/jpg' }))).toBe('webrtc')
    expect(transportOf(media({ socketUrl: '/s', snapshotUrl: '/jpg' }))).toBe('fmp4')
    expect(transportOf(media({ snapshotUrl: '/jpg' }))).toBe('snapshot')
    expect(transportOf(media({ kind: 'snapshot', snapshotUrl: '/jpg' }))).toBe('snapshot')
  })

  it('names no rung while there is nothing on screen to describe', () => {
    expect(transportOf(media({ kind: 'loading' }))).toBeNull()
    expect(transportOf(media({ kind: 'unavailable' }))).toBeNull()
    expect(transportOf(media({}))).toBeNull()
  })
})

describe('isPrivateAddress', () => {
  it.each([
    '10.1.2.3', '172.16.0.1', '172.31.255.254', '192.168.0.10', '169.254.3.4', '127.0.0.1', '100.64.1.2',
    'fd12:3456::1', 'fe80::1', '::1', '[fe80::1]', 'fe80::1%eth0', '::ffff:192.168.1.5', 'host-1.local',
  ])('treats %s as one only a LAN reaches', (address) => {
    expect(isPrivateAddress(address)).toBe(true)
  })

  it.each(['203.0.113.9', '172.32.0.1', '172.15.0.1', '100.128.0.1', '2001:db8::1', '2a00:1450::1', '::ffff:203.0.113.9'])(
    'treats %s as public',
    (address) => {
      expect(isPrivateAddress(address)).toBe(false)
    },
  )
})

describe('pairClassFromStats', () => {
  const stats = (remote: Record<string, unknown>, local: Record<string, unknown> = {}) =>
    new Map(
      [
        { id: 'pair-1', type: 'candidate-pair', state: 'succeeded', localCandidateId: 'l', remoteCandidateId: 'r' },
        { id: 'l', type: 'local-candidate', candidateType: 'srflx', ...local },
        { id: 'r', type: 'remote-candidate', ...remote },
      ].map((entry) => [entry.id, entry]),
    ) as unknown as RTCStatsReport

  it('lets a relayed local candidate decide whatever the far end looks like', () => {
    expect(pairClassFromStats(stats({ candidateType: 'host', address: '192.168.1.2' }, { candidateType: 'relay' }))).toBe('relay')
  })

  it('reads a private far end as the LAN, however it was learned', () => {
    expect(pairClassFromStats(stats({ candidateType: 'prflx', address: '192.168.1.2' }))).toBe('lan')
  })

  it('reads a public host candidate as the published port', () => {
    expect(pairClassFromStats(stats({ candidateType: 'host', address: '203.0.113.9' }))).toBe('public-port')
  })

  it('reads any other public far end as a punched hole', () => {
    expect(pairClassFromStats(stats({ candidateType: 'srflx', address: '203.0.113.9' }))).toBe('stun')
  })

  it('reads the older ip field when address is absent', () => {
    expect(pairClassFromStats(stats({ candidateType: 'host', ip: '10.0.0.5' }))).toBe('lan')
  })

  it('reads a far end whose address the browser withholds as a punched hole', () => {
    expect(pairClassFromStats(stats({ candidateType: 'prflx' }))).toBe('stun')
  })

  it('still lets a relayed local candidate win over a withheld address', () => {
    expect(pairClassFromStats(stats({ candidateType: 'prflx' }, { candidateType: 'relay' }))).toBe('relay')
  })

  it('names no class when there is no pair', () => {
    expect(pairClassFromStats(new Map() as unknown as RTCStatsReport)).toBeNull()
    expect(pairClassFromStats(null)).toBeNull()
  })
})

describe('framesDecodedFrom', () => {
  const inbound = (over: Record<string, unknown>) => ({ id: 'in-1', type: 'inbound-rtp', ...over })

  it('counts the picture frames the decoder produced', () => {
    expect(framesDecodedFrom(report(inbound({ kind: 'video', framesDecoded: 2 })))).toBe(2)
  })

  it('reads the older mediaType field when kind is absent', () => {
    expect(framesDecodedFrom(report(inbound({ mediaType: 'video', framesDecoded: 3 })))).toBe(3)
  })

  it.each([
    ['received bytes with no decoded frame', inbound({ kind: 'video', bytesReceived: 44_710, framesDecoded: 0 })],
    ['a decoding audio track', inbound({ kind: 'audio', framesDecoded: 5 })],
    ['an outbound video stream', { id: 'out-1', type: 'outbound-rtp', kind: 'video', framesDecoded: 9 }],
  ])('counts no picture in %s', (_, entry) => {
    expect(framesDecodedFrom(report(entry))).toBe(0)
  })

  it('counts no picture in a report it was never given', () => {
    expect(framesDecodedFrom(null)).toBe(0)
  })
})
