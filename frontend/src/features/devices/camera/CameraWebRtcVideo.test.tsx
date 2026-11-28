import { act, fireEvent } from '@testing-library/react'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { CameraWebRtcVideo } from './CameraWebRtcVideo'
import { render } from '../../../test/render'
import { lastCameraSocket } from '../../../test/cameraSocketMock'
import { cameraWebRtcMock, fakeTrack, lastPeerConnection } from '../../../test/cameraWebRtcMock'
import * as codecs from './cameraCodecs'
import type { CameraDiagnostics } from './cameraDiagnostics'

const ICE_SERVERS = JSON.stringify({ type: 'ice-servers', iceServers: [], iceTransportPolicy: 'all' })

const STUN_SERVERS = [{ urls: ['stun:stun.one.invalid:3478', 'stun:stun.two.invalid:19302'] }]

const iceServers = (payload: Record<string, unknown>) => JSON.stringify({ type: 'ice-servers', ...payload })

async function settle() {
  await act(async () => {
    for (let turn = 0; turn < 5; turn += 1) await Promise.resolve()
  })
}

function renderPlayer(deadlineMs?: number, muted?: boolean, hasFallback = false) {
  const onFailed = vi.fn()
  const onPlaying = vi.fn()
  const reported: Partial<CameraDiagnostics> = {}
  const onDiagnostics = vi.fn((patch: Partial<CameraDiagnostics>) => Object.assign(reported, patch))
  const view = render(
    <CameraWebRtcVideo
      signalUrl="/api/devices/d1/camera/webrtc.ws"
      deadlineMs={deadlineMs}
      onFailed={onFailed}
      onPlaying={onPlaying}
      onDiagnostics={onDiagnostics}
      hasFallback={hasFallback}
      muted={muted}
    />,
  )
  const video = view.container.querySelector('video')
  if (!video) throw new Error('no video element')
  return { ...view, video, onFailed, onPlaying, reported }
}

async function negotiating(deadlineMs?: number, announcement = ICE_SERVERS, hasFallback = false) {
  const rig = renderPlayer(deadlineMs, undefined, hasFallback)
  act(() => lastCameraSocket().receive(announcement))
  await settle()
  return rig
}

beforeEach(() => {
  vi.useFakeTimers({ shouldAdvanceTime: true })
})

afterEach(() => {
  vi.useRealTimers()
  vi.restoreAllMocks()
})

describe('CameraWebRtcVideo', () => {
  it('opens the signalling socket on this page origin, as a websocket scheme', () => {
    renderPlayer()

    expect(lastCameraSocket().url).toBe(`ws://${window.location.host}/api/devices/d1/camera/webrtc.ws`)
  })

  it('builds nothing until the host has said what to build it with', async () => {
    renderPlayer()
    await settle()

    expect(cameraWebRtcMock.peers).toHaveLength(0)
  })

  it('builds a direct peer connection with no servers when the host announced none', async () => {
    await negotiating()

    const peer = lastPeerConnection()
    expect(peer.config.iceServers).toEqual([])
    expect(peer.config.iceTransportPolicy).toBeUndefined()
  })

  it('asks only to receive', async () => {
    await negotiating()

    expect(lastPeerConnection().transceivers).toEqual(['video:recvonly', 'audio:recvonly'])
  })

  it('offers first, because the camera is the side that answers', async () => {
    await negotiating()

    expect(lastCameraSocket().sent.map((message) => JSON.parse(message))).toEqual([
      { type: 'offer', sdp: cameraWebRtcMock.offerSdp },
    ])
    expect(lastPeerConnection().localDescription).toEqual({ type: 'offer', sdp: cameraWebRtcMock.offerSdp })
  })

  it('applies the camera answer', async () => {
    await negotiating()

    act(() => lastCameraSocket().receive(JSON.stringify({ type: 'answer', sdp: 'v=0 from the camera' })))
    await settle()

    expect(lastPeerConnection().remoteDescription).toEqual({ type: 'answer', sdp: 'v=0 from the camera' })
  })

  it('trickles its own candidates to the camera', async () => {
    await negotiating()

    act(() => lastPeerConnection().gather({ candidate: 'candidate:1 relay', sdpMid: '0', sdpMLineIndex: 0 }))

    expect(lastCameraSocket().sent.map((message) => JSON.parse(message))).toContainEqual({
      type: 'candidate',
      candidate: 'candidate:1 relay',
      sdpMid: '0',
      sdpMLineIndex: 0,
    })
  })

  it('says nothing when its gathering ends', async () => {
    await negotiating()
    const before = lastCameraSocket().sent.length

    act(() => lastPeerConnection().gather(null))

    expect(lastCameraSocket().sent).toHaveLength(before)
  })

  it('applies a candidate from the camera', async () => {
    await negotiating()

    act(() =>
      lastCameraSocket().receive(
        JSON.stringify({ type: 'candidate', candidate: 'candidate:2 relay', sdpMid: '0', sdpMLineIndex: 0 }),
      ),
    )
    await settle()

    expect(lastPeerConnection().applied).toEqual([
      { candidate: 'candidate:2 relay', sdpMid: '0', sdpMLineIndex: 0 },
    ])
  })

  it('shows the media the camera sends', async () => {
    const { video } = await negotiating()
    const track = fakeTrack()

    act(() => lastPeerConnection().receiveTrack(track, new MediaStream([track])))

    expect((video.srcObject as MediaStream).getTracks()).toEqual([track])
  })

  it('keeps the picture when the camera groups the sound into a stream of its own', async () => {
    const { video } = await negotiating()
    const picture = fakeTrack('video')
    const sound = fakeTrack('audio')

    act(() => lastPeerConnection().receiveTrack(picture, new MediaStream([picture])))
    act(() => lastPeerConnection().receiveTrack(sound, new MediaStream([sound])))

    expect((video.srcObject as MediaStream).getTracks()).toEqual([picture, sound])
  })

  it('shows the media a camera sends without naming a stream', async () => {
    const { video } = await negotiating()
    const track = fakeTrack()

    act(() => lastPeerConnection().receiveTrack(track))

    expect((video.srcObject as MediaStream).getTracks()).toEqual([track])
  })

  it('keeps the picture when the sound arrives after it', async () => {
    const { video } = await negotiating()
    const picture = fakeTrack('video')
    const sound = fakeTrack('audio')

    act(() => lastPeerConnection().receiveTrack(picture))
    act(() => lastPeerConnection().receiveTrack(sound))

    expect((video.srcObject as MediaStream).getTracks()).toEqual([picture, sound])
  })

  it('lets go of the media when it goes away', async () => {
    const { video, unmount } = await negotiating()
    act(() => lastPeerConnection().receiveTrack(fakeTrack()))

    unmount()

    expect(video.srcObject).toBeNull()
  })

  it('reports that frames are reaching the viewer', async () => {
    const { video, onPlaying } = await negotiating()

    fireEvent.playing(video)

    expect(onPlaying).toHaveBeenCalledOnce()
  })

  it('gives up when the camera ends the session', async () => {
    const { onFailed } = await negotiating()

    act(() => lastCameraSocket().receive(JSON.stringify({ type: 'end', reason: 'no encoder free' })))

    expect(onFailed).toHaveBeenCalledOnce()
  })

  it('gives up when the signalling socket drops', async () => {
    const { onFailed } = await negotiating()

    act(() => lastCameraSocket().fail())

    expect(onFailed).toHaveBeenCalledOnce()
  })

  it('gives up when ice finds no working pair', async () => {
    const { onFailed } = await negotiating()

    act(() => lastPeerConnection().iceBecomes('failed'))

    expect(onFailed).toHaveBeenCalledOnce()
  })

  it('gives up when nothing connects in time', async () => {
    const { onFailed } = await negotiating()

    act(() => vi.advanceTimersByTime(30_000))

    expect(onFailed).toHaveBeenCalledOnce()
  })

  it('reports a passing deadline as the absence of evidence', async () => {
    const { onFailed } = await negotiating()

    act(() => vi.advanceTimersByTime(30_000))

    expect(onFailed).toHaveBeenCalledWith('silent')
  })

  it('reports a camera that ends the session as a stated verdict', async () => {
    const { onFailed } = await negotiating()

    act(() => lastCameraSocket().receive(JSON.stringify({ type: 'end', reason: 'no encoder free' })))

    expect(onFailed).toHaveBeenCalledWith('stated')
  })

  it.each([
    ['the camera ends the session', () => lastCameraSocket().receive(JSON.stringify({ type: 'end' }))],
    ['the signalling socket drops', () => lastCameraSocket().fail()],
    ['ice fails', () => lastPeerConnection().iceBecomes('failed')],
    ['the path stays dropped', () => {
      lastPeerConnection().iceBecomes('disconnected')
      vi.advanceTimersByTime(30_000)
    }],
  ])('reports a session that played and then lost its picture as a drop when %s', async (_, lose) => {
    const { onFailed, video } = await negotiating()
    act(() => lastPeerConnection().iceBecomes('connected'))
    act(() => lastPeerConnection().receiveTrack(fakeTrack()))
    fireEvent.playing(video)

    act(lose)

    expect(onFailed).toHaveBeenCalledExactlyOnceWith('dropped')
  })

  it('reports no picture once it has given up on the session', async () => {
    const { onPlaying, video } = await negotiating()
    act(() => lastPeerConnection().iceBecomes('connected'))
    act(() => lastPeerConnection().receiveTrack(fakeTrack()))
    fireEvent.playing(video)

    act(() => lastPeerConnection().iceBecomes('failed'))
    fireEvent.playing(video)

    expect(onPlaying).toHaveBeenCalledOnce()
  })

  it('lets go of the session as soon as it has given up on it', async () => {
    const { onFailed, video } = await negotiating()
    act(() => lastPeerConnection().iceBecomes('connected'))
    act(() => lastPeerConnection().receiveTrack(fakeTrack()))
    fireEvent.playing(video)

    act(() => {
      lastPeerConnection().iceBecomes('disconnected')
      vi.advanceTimersByTime(30_000)
    })

    expect(onFailed).toHaveBeenCalledOnce()
    expect(lastPeerConnection().closed).toBe(true)
    expect(lastCameraSocket().closed).toBe(true)
  })

  it('takes the deadline it is given over its own', async () => {
    const { onFailed } = await negotiating(8_000)

    act(() => vi.advanceTimersByTime(9_000))

    expect(onFailed).toHaveBeenCalledWith('silent')
  })

  it('stops watching the clock once the element is playing', async () => {
    const { onFailed, video } = await negotiating()

    act(() => lastPeerConnection().iceBecomes('connected'))
    act(() => lastPeerConnection().receiveTrack(fakeTrack()))
    fireEvent.playing(video)
    act(() => vi.advanceTimersByTime(30_000))

    expect(onFailed).not.toHaveBeenCalled()
  })

  it('keeps watching the clock while a track exists and ICE never connects', async () => {
    const { onFailed } = await negotiating()

    act(() => lastPeerConnection().receiveTrack(fakeTrack()))
    act(() => vi.advanceTimersByTime(30_000))

    expect(onFailed).toHaveBeenCalledWith('silent')
  })

  it('gives up when the pair connects and the picture never starts', async () => {
    const { onFailed } = await negotiating()

    act(() => lastPeerConnection().iceBecomes('connected'))
    act(() => lastPeerConnection().receiveTrack(fakeTrack()))
    act(() => vi.advanceTimersByTime(30_000))

    expect(onFailed).toHaveBeenCalledWith('silent')
  })

  describe('when the decoder proves the picture and the element never says it plays', () => {
    const decoding = (framesDecoded: number) => [
      { id: 'in-v', type: 'inbound-rtp', kind: 'video', bytesReceived: 163_818, framesDecoded },
      { id: 'in-a', type: 'inbound-rtp', kind: 'audio', bytesReceived: 4_000 },
    ]

    it('keeps the session and reports the picture', async () => {
      const { onFailed, onPlaying, reported, video } = await negotiating()
      vi.spyOn(video, 'play').mockResolvedValue(undefined)
      act(() => lastPeerConnection().iceBecomes('connected'))
      act(() => lastPeerConnection().receiveTrack(fakeTrack()))
      cameraWebRtcMock.stats = decoding(39)

      for (let second = 0; second < 30; second += 1) {
        act(() => vi.advanceTimersByTime(1_000))
        await settle()
      }

      expect(onFailed).not.toHaveBeenCalled()
      expect(onPlaying).toHaveBeenCalledOnce()
      expect(reported.phase).toBe('playing')
    })

    it('asks the element to play the frames it is holding', async () => {
      const { video } = await negotiating()
      const play = vi.spyOn(video, 'play').mockResolvedValue(undefined)
      act(() => lastPeerConnection().iceBecomes('connected'))
      act(() => lastPeerConnection().receiveTrack(fakeTrack()))
      cameraWebRtcMock.stats = decoding(39)

      act(() => vi.advanceTimersByTime(2_000))
      await settle()

      expect(play).toHaveBeenCalled()
    })

    it('still gives up while bytes arrive and no frame decodes', async () => {
      const { onFailed, video } = await negotiating()
      vi.spyOn(video, 'play').mockResolvedValue(undefined)
      act(() => lastPeerConnection().iceBecomes('connected'))
      act(() => lastPeerConnection().receiveTrack(fakeTrack()))
      cameraWebRtcMock.stats = decoding(0)

      for (let second = 0; second < 30; second += 1) {
        act(() => vi.advanceTimersByTime(1_000))
        await settle()
      }

      expect(onFailed).toHaveBeenCalledWith('silent')
    })

    const seconds = async (count: number) => {
      for (let second = 0; second < count; second += 1) {
        act(() => vi.advanceTimersByTime(1_000))
        await settle()
      }
    }

    const outcomes = () =>
      lastCameraSocket().sent.map((message) => JSON.parse(message)).filter((message) => message.type === 'outcome')

    const configured = iceServers({ iceServers: STUN_SERVERS, iceTransportPolicy: 'all' })

    it('does not count frames the element refused to play', async () => {
      const { onFailed, onPlaying, video } = await negotiating(undefined, configured, true)
      vi.spyOn(video, 'play').mockRejectedValue(new DOMException('refused', 'NotAllowedError'))
      act(() => lastPeerConnection().iceBecomes('connected'))
      act(() => lastPeerConnection().receiveTrack(fakeTrack()))
      cameraWebRtcMock.stats = decoding(39)

      await seconds(30)

      expect(onPlaying).not.toHaveBeenCalled()
      expect(onFailed).toHaveBeenCalledExactlyOnceWith('silent')
      expect(outcomes()).toEqual([{ type: 'outcome', result: 'fell-back', iceConnected: true }])
    })

    it('counts frames in an element that is already playing without asking it again', async () => {
      const { onPlaying, video } = await negotiating()
      const play = vi.spyOn(video, 'play').mockResolvedValue(undefined)
      Object.defineProperty(video, 'paused', { value: false, configurable: true })
      act(() => lastPeerConnection().iceBecomes('connected'))
      act(() => lastPeerConnection().receiveTrack(fakeTrack()))
      cameraWebRtcMock.stats = decoding(39)

      await seconds(2)

      expect(onPlaying).toHaveBeenCalledOnce()
      expect(play).not.toHaveBeenCalled()
    })

    it('reports one outcome when the decoder and the element both say there is a picture', async () => {
      const { video } = await negotiating(undefined, configured, true)
      vi.spyOn(video, 'play').mockResolvedValue(undefined)
      act(() => lastPeerConnection().iceBecomes('connected'))
      act(() => lastPeerConnection().receiveTrack(fakeTrack()))
      cameraWebRtcMock.stats = [
        ...decoding(39),
        { id: 'transport-1', type: 'transport', selectedCandidatePairId: 'pair-1' },
        { id: 'pair-1', type: 'candidate-pair', state: 'succeeded', localCandidateId: 'local-1', remoteCandidateId: 'remote-1' },
        { id: 'local-1', type: 'local-candidate', candidateType: 'srflx', address: '198.51.100.20' },
        { id: 'remote-1', type: 'remote-candidate', candidateType: 'srflx', address: '203.0.113.9' },
      ]

      await seconds(2)
      fireEvent.playing(video)
      await settle()

      expect(outcomes()).toEqual([{ type: 'outcome', result: 'connected', pair: 'stun' }])
    })

    it.each([
      ['the player goes away', (rig: Awaited<ReturnType<typeof negotiating>>) => rig.unmount()],
      ['the camera ends the session', () => lastCameraSocket().receive(JSON.stringify({ type: 'end' }))],
    ])('stops asking the decoder once %s', async (_, end) => {
      const rig = await negotiating()
      act(() => lastPeerConnection().iceBecomes('connected'))
      const peer = lastPeerConnection()
      const getStats = vi.spyOn(peer, 'getStats')
      await seconds(2)
      expect(getStats).toHaveBeenCalled()

      act(() => end(rig))
      getStats.mockClear()
      await seconds(5)

      expect(getStats).not.toHaveBeenCalled()
    })

    it('does not count a frame decoded before the path dropped', async () => {
      const { onFailed, onPlaying, video } = await negotiating()
      vi.spyOn(video, 'play').mockResolvedValue(undefined)
      act(() => lastPeerConnection().iceBecomes('connected'))
      act(() => lastPeerConnection().receiveTrack(fakeTrack()))
      await settle()
      act(() => lastPeerConnection().iceBecomes('disconnected'))
      cameraWebRtcMock.stats = decoding(5)

      await seconds(10)

      expect(onPlaying).not.toHaveBeenCalled()
      expect(onFailed).toHaveBeenCalledExactlyOnceWith('stated')
    })

    it('counts only frames decoded after the path came back', async () => {
      const { onPlaying, video } = await negotiating()
      vi.spyOn(video, 'play').mockResolvedValue(undefined)
      act(() => lastPeerConnection().iceBecomes('connected'))
      act(() => lastPeerConnection().receiveTrack(fakeTrack()))
      await settle()
      act(() => lastPeerConnection().iceBecomes('disconnected'))
      cameraWebRtcMock.stats = decoding(5)
      await seconds(2)

      act(() => lastPeerConnection().iceBecomes('connected'))
      await seconds(3)
      expect(onPlaying).not.toHaveBeenCalled()

      cameraWebRtcMock.stats = decoding(6)
      await seconds(2)
      expect(onPlaying).toHaveBeenCalledOnce()
    })
  })

  it('gives up when the connection carries no media', async () => {
    const { onFailed } = await negotiating()

    act(() => lastPeerConnection().iceBecomes('connected'))
    act(() => vi.advanceTimersByTime(30_000))

    expect(onFailed).toHaveBeenCalledOnce()
  })

  it('gives up when the path to the camera stays dropped', async () => {
    const { onFailed } = await negotiating()
    act(() => lastPeerConnection().receiveTrack(fakeTrack()))

    act(() => lastPeerConnection().iceBecomes('disconnected'))
    act(() => vi.advanceTimersByTime(30_000))

    expect(onFailed).toHaveBeenCalledOnce()
  })

  it('keeps the picture when a dropped path comes back', async () => {
    const { onFailed, video } = await negotiating()
    act(() => lastPeerConnection().receiveTrack(fakeTrack()))
    fireEvent.playing(video)

    act(() => lastPeerConnection().iceBecomes('disconnected'))
    act(() => vi.advanceTimersByTime(2_000))
    act(() => lastPeerConnection().iceBecomes('connected'))
    act(() => vi.advanceTimersByTime(60_000))

    expect(onFailed).not.toHaveBeenCalled()
  })

  it('gives up at once when the browser refuses to build a connection', async () => {
    cameraWebRtcMock.failConstruction = true
    const { onFailed } = await negotiating()

    expect(onFailed).toHaveBeenCalledOnce()
  })

  it('gives up when the offer cannot be made', async () => {
    cameraWebRtcMock.failOffer = true
    const { onFailed } = await negotiating()

    expect(onFailed).toHaveBeenCalledOnce()
  })

  it('builds one connection however often the host announces', async () => {
    await negotiating()

    act(() => lastCameraSocket().receive(ICE_SERVERS))
    await settle()

    expect(cameraWebRtcMock.peers).toHaveLength(1)
  })

  it('ignores a keepalive', async () => {
    const { onFailed } = await negotiating()

    act(() => lastCameraSocket().receive(JSON.stringify({ type: 'keepalive' })))

    expect(onFailed).not.toHaveBeenCalled()
  })

  it('closes the connection and the socket when it goes away', async () => {
    const { unmount } = await negotiating()
    const peer = lastPeerConnection()
    const socket = lastCameraSocket()

    unmount()

    expect(peer.closed).toBe(true)
    expect(socket.closed).toBe(true)
  })
})

describe('CameraWebRtcVideo diagnostics', () => {
  const ANSWER = [
    'v=0',
    'm=video 9 UDP/TLS/RTP/SAVPF 96',
    'a=rtpmap:96 H264/90000',
    'm=audio 0 UDP/TLS/RTP/SAVPF 111',
    'a=rtpmap:111 opus/48000/2',
  ].join('\r\n')

  const answering = (via?: string) => JSON.stringify({ type: 'answer', sdp: ANSWER, via })

  it('names its own rung before there is anything else to say', () => {
    const { reported } = renderPlayer()

    expect(reported).toMatchObject({ transport: 'webrtc', phase: 'connecting' })
  })

  it('moves to negotiating once the host has said what to build with', async () => {
    const { reported } = await negotiating()

    expect(reported.phase).toBe('negotiating')
  })

  it('names the hop the backend stamped on the answer', async () => {
    const { reported } = await negotiating()

    act(() => lastCameraSocket().receive(answering('media-plane')))
    await settle()

    expect(reported.via).toBe('media-plane')
  })

  it('names no hop when the answer carried none', async () => {
    const { reported } = await negotiating()

    act(() => lastCameraSocket().receive(answering()))
    await settle()

    expect(reported.via).toBeNull()
  })

  it('names the codecs the answer settled on, and the track it refused', async () => {
    const { reported } = await negotiating()

    act(() => lastCameraSocket().receive(answering('camera')))
    await settle()

    expect(reported.video).toBe('H264')
    expect(reported.audio).toBeNull()
  })

  it('names the path the media took once ICE has chosen one', async () => {
    const { reported } = await negotiating()
    cameraWebRtcMock.stats = [
      { id: 'pair-1', type: 'candidate-pair', state: 'succeeded', localCandidateId: 'local-1' },
      { id: 'local-1', type: 'local-candidate', candidateType: 'host', protocol: 'udp' },
    ]

    act(() => lastPeerConnection().iceBecomes('connected'))
    await settle()

    expect(reported).toMatchObject({ phase: 'connected', candidateType: 'host', protocol: 'udp' })
  })

  it('says it is playing only once the element is', async () => {
    const { reported, video } = await negotiating()

    act(() => lastPeerConnection().iceBecomes('connected'))
    await settle()
    expect(reported.phase).toBe('connected')

    fireEvent.playing(video)
    expect(reported.phase).toBe('playing')
  })

  it('does not fall back to connected once frames are arriving', async () => {
    const { reported, video } = await negotiating()

    act(() => lastPeerConnection().iceBecomes('connected'))
    await settle()
    fireEvent.playing(video)
    act(() => lastPeerConnection().iceBecomes('completed'))
    await settle()

    expect(reported.phase).toBe('playing')
  })

  it('applies the answer before it reads anything out of it', async () => {
    let appliedFirst: boolean | null = null
    await negotiating()
    vi.spyOn(codecs, 'codecsFromSdp').mockImplementation(() => {
      appliedFirst = lastPeerConnection().remoteDescription !== null
      return { video: null, audio: null }
    })

    act(() => lastCameraSocket().receive(answering('camera')))
    await settle()

    expect(appliedFirst).toBe(true)
  })

  it('applies the answer even when reading a codec out of it throws', async () => {
    vi.spyOn(codecs, 'codecsFromSdp').mockImplementation(() => {
      throw new TypeError('an sdp this parser cannot survive')
    })
    await negotiating()

    act(() => lastCameraSocket().receive(answering('camera')))
    await settle()

    expect(lastPeerConnection().remoteDescription).toEqual({ type: 'answer', sdp: ANSWER })
  })

  it('says so when the negotiation fails', async () => {
    const { reported } = await negotiating()

    act(() => lastPeerConnection().iceBecomes('failed'))
    await settle()

    expect(reported.phase).toBe('failed')
  })

  it('starts muted and unmutes only when it is told to', async () => {
    const silent = renderPlayer()
    expect(silent.video.muted).toBe(true)
    silent.unmount()

    const loud = renderPlayer(undefined, false)
    await settle()

    expect(loud.video.muted).toBe(false)
  })
})

describe('CameraWebRtcVideo ICE servers and outcome', () => {
  const stunAnnouncement = iceServers({ iceServers: STUN_SERVERS, iceTransportPolicy: 'all' })

  const outcomes = () =>
    lastCameraSocket().sent.map((message) => JSON.parse(message)).filter((message) => message.type === 'outcome')

  const selectedPair = (remote: Record<string, unknown>, local: Record<string, unknown> = {}) => [
    { id: 'transport-1', type: 'transport', selectedCandidatePairId: 'pair-1' },
    { id: 'pair-1', type: 'candidate-pair', state: 'succeeded', localCandidateId: 'local-1', remoteCandidateId: 'remote-1' },
    { id: 'local-1', type: 'local-candidate', candidateType: 'srflx', protocol: 'udp', address: '198.51.100.20', ...local },
    { id: 'remote-1', type: 'remote-candidate', protocol: 'udp', ...remote },
  ]

  async function firstFrame(rig: Awaited<ReturnType<typeof negotiating>>) {
    act(() => lastPeerConnection().iceBecomes('connected'))
    act(() => lastPeerConnection().receiveTrack(fakeTrack()))
    fireEvent.playing(rig.video)
    await settle()
  }

  describe('the servers the host announced', () => {
    it('reach the peer connection, with the policy', async () => {
      await negotiating(undefined, stunAnnouncement)

      expect(lastPeerConnection().config).toEqual({ iceServers: STUN_SERVERS, iceTransportPolicy: 'all' })
    })

    it('carry a credential through when the host sent one', async () => {
      const turn = [{ urls: 'turn:relay.invalid:3478', username: 'who', credential: 'secret' }]
      await negotiating(undefined, iceServers({ iceServers: turn, iceTransportPolicy: 'relay' }))

      expect(lastPeerConnection().config).toEqual({ iceServers: turn, iceTransportPolicy: 'relay' })
    })

    it.each([
      ['a list that is not a list', { iceServers: 'stun:x.invalid', iceTransportPolicy: 'all' }],
      ['no list', { iceTransportPolicy: 'all' }],
      ['urls that are not text', { iceServers: [{ urls: 3478 }], iceTransportPolicy: 'all' }],
      ['urls with a non-text entry', { iceServers: [{ urls: ['stun:x.invalid', 7] }], iceTransportPolicy: 'all' }],
      ['no urls', { iceServers: [{ username: 'who' }], iceTransportPolicy: 'all' }],
      ['an empty url list', { iceServers: [{ urls: [] }], iceTransportPolicy: 'all' }],
      ['a credential that is not text', { iceServers: [{ urls: 'stun:x.invalid', credential: 5 }], iceTransportPolicy: 'all' }],
      ['an entry that is not an object', { iceServers: ['stun:x.invalid'], iceTransportPolicy: 'all' }],
      ['one bad entry among good ones', { iceServers: [...STUN_SERVERS, { urls: 3 }], iceTransportPolicy: 'all' }],
      ['a policy the browser does not know', { iceServers: STUN_SERVERS, iceTransportPolicy: 'everything' }],
      ['no policy', { iceServers: STUN_SERVERS }],
    ])('are treated as none when the payload has %s', async (_, payload) => {
      await negotiating(undefined, iceServers(payload))

      expect(lastPeerConnection().config).toEqual({ iceServers: [] })
    })

    it('are treated as none, and unreported, when the payload is malformed', async () => {
      const rig = await negotiating(undefined, iceServers({ iceServers: [{ urls: 3 }], iceTransportPolicy: 'all' }), true)

      act(() => lastPeerConnection().iceBecomes('failed'))

      expect(rig.onFailed).toHaveBeenCalledOnce()
      expect(outcomes()).toEqual([])
    })
  })

  describe('a session that connected', () => {
    it.each([
      ['lan', selectedPair({ candidateType: 'prflx', address: '192.168.1.40' })],
      ['lan', selectedPair({ candidateType: 'host', address: '10.0.0.7' })],
      ['public-port', selectedPair({ candidateType: 'host', address: '203.0.113.9' })],
      ['stun', selectedPair({ candidateType: 'srflx', address: '203.0.113.9' })],
      ['stun', selectedPair({ candidateType: 'prflx', address: '203.0.113.9' })],
      ['relay', selectedPair({ candidateType: 'host', address: '203.0.113.9' }, { candidateType: 'relay' })],
    ])('reports %s once, on the first frame', async (pair, stats) => {
      cameraWebRtcMock.stats = stats
      const rig = await negotiating(undefined, stunAnnouncement)

      await firstFrame(rig)

      expect(outcomes()).toEqual([{ type: 'outcome', result: 'connected', pair }])
    })

    it('reports nothing before there is a frame', async () => {
      cameraWebRtcMock.stats = selectedPair({ candidateType: 'host', address: '192.168.1.40' })
      await negotiating(undefined, stunAnnouncement)

      act(() => lastPeerConnection().iceBecomes('connected'))
      await settle()

      expect(outcomes()).toEqual([])
    })

    it('reports once however the session ends afterwards', async () => {
      cameraWebRtcMock.stats = selectedPair({ candidateType: 'srflx', address: '203.0.113.9' })
      const rig = await negotiating(undefined, stunAnnouncement, true)
      await firstFrame(rig)

      act(() => lastPeerConnection().iceBecomes('completed'))
      act(() => lastPeerConnection().iceBecomes('failed'))
      await settle()

      expect(rig.onFailed).toHaveBeenCalledExactlyOnceWith('dropped')
      expect(outcomes()).toEqual([{ type: 'outcome', result: 'connected', pair: 'stun' }])
    })

    it('says nothing about an address, in the report or beside it', async () => {
      cameraWebRtcMock.stats = selectedPair({ candidateType: 'host', address: '192.168.1.40' })
      const rig = await negotiating(undefined, stunAnnouncement)
      await firstFrame(rig)

      expect(outcomes().map((message) => Object.keys(message).sort())).toEqual([['pair', 'result', 'type']])
      const text = JSON.stringify(outcomes())
      expect(text).not.toMatch(/\d+\.\d+\.\d+\.\d+/)
      expect(text).not.toContain('192.168')
    })

    it('reports a punched hole when the browser withholds the far address of a peer-reflexive pair', async () => {
      cameraWebRtcMock.stats = selectedPair({ candidateType: 'prflx' })
      const rig = await negotiating(undefined, stunAnnouncement)

      await firstFrame(rig)

      expect(outcomes()).toEqual([{ type: 'outcome', result: 'connected', pair: 'stun' }])
    })

    it('reports once however often the element plays again', async () => {
      cameraWebRtcMock.stats = selectedPair({ candidateType: 'srflx', address: '203.0.113.9' })
      const rig = await negotiating(undefined, stunAnnouncement)
      await firstFrame(rig)

      fireEvent.pause(rig.video)
      fireEvent.playing(rig.video)
      fireEvent.playing(rig.video)
      await settle()

      expect(outcomes()).toHaveLength(1)
    })

    it('reports once when the element plays again before the first stats arrive', async () => {
      cameraWebRtcMock.stats = selectedPair({ candidateType: 'srflx', address: '203.0.113.9' })
      const rig = await negotiating(undefined, stunAnnouncement)
      act(() => lastPeerConnection().iceBecomes('connected'))

      fireEvent.playing(rig.video)
      fireEvent.playing(rig.video)
      await settle()

      expect(outcomes()).toHaveLength(1)
    })

    it('reports on a later frame when the first stats call failed', async () => {
      cameraWebRtcMock.stats = selectedPair({ candidateType: 'srflx', address: '203.0.113.9' })
      const rig = await negotiating(undefined, stunAnnouncement)
      act(() => lastPeerConnection().iceBecomes('connected'))
      const peer = lastPeerConnection()
      const getStats = peer.getStats
      peer.getStats = () => Promise.reject(new Error('stats unavailable'))

      fireEvent.playing(rig.video)
      await settle()
      peer.getStats = getStats
      fireEvent.playing(rig.video)
      await settle()

      expect(outcomes()).toEqual([{ type: 'outcome', result: 'connected', pair: 'stun' }])
    })
  })

  describe('a negotiation that failed', () => {
    it('reports fell-back when the camera has an fMP4 rung, and that ICE never connected', async () => {
      const rig = await negotiating(undefined, stunAnnouncement, true)

      act(() => lastPeerConnection().iceBecomes('failed'))

      expect(rig.onFailed).toHaveBeenCalledOnce()
      expect(outcomes()).toEqual([{ type: 'outcome', result: 'fell-back', iceConnected: false }])
    })

    it('reports no-fallback when the camera has no other rung', async () => {
      await negotiating(undefined, stunAnnouncement, false)

      act(() => lastPeerConnection().iceBecomes('failed'))

      expect(outcomes()).toEqual([{ type: 'outcome', result: 'no-fallback', iceConnected: false }])
    })

    it('says that ICE connected when the failure came after it', async () => {
      await negotiating(undefined, stunAnnouncement, true)

      act(() => lastPeerConnection().iceBecomes('connected'))
      act(() => vi.advanceTimersByTime(30_000))

      expect(outcomes()).toEqual([{ type: 'outcome', result: 'fell-back', iceConnected: true }])
    })

    it('reports a deadline that passed as a failure of this negotiation', async () => {
      await negotiating(8_000, stunAnnouncement, true)

      act(() => vi.advanceTimersByTime(9_000))

      expect(outcomes()).toEqual([{ type: 'outcome', result: 'fell-back', iceConnected: false }])
    })

    it('reports once when several failures follow one another', async () => {
      await negotiating(undefined, stunAnnouncement, true)

      act(() => lastPeerConnection().iceBecomes('failed'))
      act(() => lastCameraSocket().receive(JSON.stringify({ type: 'end' })))

      expect(outcomes()).toHaveLength(1)
    })

    it('cannot report a failure the socket itself caused', async () => {
      const rig = await negotiating(undefined, stunAnnouncement, true)

      act(() => lastCameraSocket().fail())

      expect(rig.onFailed).toHaveBeenCalledOnce()
      expect(outcomes()).toEqual([])
    })

    it('reports nothing when the player is simply taken away', async () => {
      const rig = await negotiating(undefined, stunAnnouncement, true)
      const socket = lastCameraSocket()

      rig.unmount()

      expect(socket.sent.map((message) => JSON.parse(message).type)).not.toContain('outcome')
    })
  })

  describe('an unconfigured session', () => {
    it('sends only its offer, whatever happens to it', async () => {
      cameraWebRtcMock.stats = selectedPair({ candidateType: 'host', address: '192.168.1.40' })
      const rig = await negotiating(undefined, ICE_SERVERS, true)
      await firstFrame(rig)
      act(() => lastPeerConnection().iceBecomes('failed'))

      expect(lastCameraSocket().sent.map((message) => JSON.parse(message).type)).toEqual(['offer'])
    })

    it('sends no report for a failure either', async () => {
      const rig = await negotiating(undefined, ICE_SERVERS, true)

      act(() => lastPeerConnection().iceBecomes('failed'))

      expect(rig.onFailed).toHaveBeenCalledWith('stated')
      expect(outcomes()).toEqual([])
    })
  })
})
