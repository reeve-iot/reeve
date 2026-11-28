export interface FakePeerConnection {
  config: RTCConfiguration
  transceivers: string[]
  localDescription: RTCSessionDescriptionInit | null
  remoteDescription: RTCSessionDescriptionInit | null
  applied: RTCIceCandidateInit[]
  closed: boolean
  iceConnectionState: string
  gather: (candidate: RTCIceCandidateInit | null) => void
  receiveTrack: (track: MediaStreamTrack, stream?: MediaStream) => void
  iceBecomes: (state: string) => void
  getStats: () => Promise<RTCStatsReport>
}

export const cameraWebRtcMock = {
  peers: [] as FakePeerConnection[],
  offerSdp: 'v=0 offer from this browser',
  failConstruction: false,
  failOffer: false,
  stats: [] as Record<string, unknown>[],
}

export function resetCameraWebRtcMock() {
  cameraWebRtcMock.peers = []
  cameraWebRtcMock.offerSdp = 'v=0 offer from this browser'
  cameraWebRtcMock.failConstruction = false
  cameraWebRtcMock.failOffer = false
  cameraWebRtcMock.stats = []
}

export function lastPeerConnection(): FakePeerConnection {
  const peer = cameraWebRtcMock.peers.at(-1)
  if (!peer) throw new Error('No peer connection was created.')
  return peer
}

let trackSeq = 0

export function fakeTrack(kind: 'video' | 'audio' = 'video'): MediaStreamTrack {
  trackSeq += 1
  return { kind, id: `${kind}-${trackSeq}`, stop: () => undefined } as unknown as MediaStreamTrack
}

class FakeMediaStream {
  private readonly tracks: MediaStreamTrack[]

  constructor(tracks: MediaStreamTrack[] = []) {
    this.tracks = [...tracks]
  }

  getTracks() {
    return [...this.tracks]
  }

  addTrack(track: MediaStreamTrack) {
    if (!this.tracks.includes(track)) this.tracks.push(track)
  }
}

class FakeRTCPeerConnection implements FakePeerConnection {
  config: RTCConfiguration
  transceivers: string[] = []
  localDescription: RTCSessionDescriptionInit | null = null
  remoteDescription: RTCSessionDescriptionInit | null = null
  applied: RTCIceCandidateInit[] = []
  closed = false
  iceConnectionState = 'new'

  onicecandidate: ((event: { candidate: RTCIceCandidateInit | null }) => void) | null = null
  ontrack: ((event: { streams: MediaStream[]; track: MediaStreamTrack }) => void) | null = null
  oniceconnectionstatechange: (() => void) | null = null

  constructor(config: RTCConfiguration = {}) {
    if (cameraWebRtcMock.failConstruction) throw new TypeError('WebRTC is disabled in this browser.')
    this.config = config
    cameraWebRtcMock.peers.push(this)
  }

  addTransceiver(kind: string, init?: { direction?: string }) {
    this.transceivers.push(`${kind}:${init?.direction ?? ''}`)
  }

  createOffer(): Promise<RTCSessionDescriptionInit> {
    if (cameraWebRtcMock.failOffer) return Promise.reject(new Error('Cannot create an offer.'))
    return Promise.resolve({ type: 'offer', sdp: cameraWebRtcMock.offerSdp })
  }

  setLocalDescription(description: RTCSessionDescriptionInit): Promise<void> {
    this.localDescription = description
    return Promise.resolve()
  }

  setRemoteDescription(description: RTCSessionDescriptionInit): Promise<void> {
    this.remoteDescription = description
    return Promise.resolve()
  }

  addIceCandidate(candidate: RTCIceCandidateInit): Promise<void> {
    this.applied.push(candidate)
    return Promise.resolve()
  }

  close() {
    this.closed = true
  }

  gather(candidate: RTCIceCandidateInit | null) {
    if (this.closed) return
    this.onicecandidate?.({ candidate })
  }

  receiveTrack(track: MediaStreamTrack, stream?: MediaStream) {
    if (this.closed) return
    this.ontrack?.({ streams: stream ? [stream] : [], track })
  }

  iceBecomes(state: string) {
    if (this.closed) return
    this.iceConnectionState = state
    this.oniceconnectionstatechange?.()
  }

  getStats(): Promise<RTCStatsReport> {
    const report = new Map(cameraWebRtcMock.stats.map((entry) => [entry.id as string, entry]))
    return Promise.resolve(report as unknown as RTCStatsReport)
  }
}

export function installCameraWebRtcMock() {
  define('RTCPeerConnection', FakeRTCPeerConnection)
  define('MediaStream', FakeMediaStream)
}

function define(name: string, value: unknown) {
  Object.defineProperty(globalThis, name, { value, writable: true, configurable: true })
}
