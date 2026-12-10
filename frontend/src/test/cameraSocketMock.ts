export interface FakeCameraSocket {
  url: string
  readyState: number
  closed: boolean
  onmessage: ((event: MessageEvent<string | ArrayBuffer>) => void) | null
  onclose: (() => void) | null
  onerror: (() => void) | null
  receive: (data: string | ArrayBuffer) => void
  fail: () => void
  sent: string[]
}

export interface FakeSourceBufferRecord {
  mimeType: string
  appended: number
  removed: number
}

export const cameraSocketMock = {
  sockets: [] as FakeCameraSocket[],
  sourceBuffers: [] as FakeSourceBufferRecord[],
  supported: null as string[] | null,
}

export function resetCameraSocketMock() {
  cameraSocketMock.sockets = []
  cameraSocketMock.sourceBuffers = []
  cameraSocketMock.supported = null
}

export function lastCameraSocket(): FakeCameraSocket {
  const socket = cameraSocketMock.sockets.at(-1)
  if (!socket) throw new Error('No camera socket was opened.')
  return socket
}

class FakeWebSocket implements FakeCameraSocket {
  static readonly CONNECTING = 0
  static readonly OPEN = 1
  static readonly CLOSING = 2
  static readonly CLOSED = 3

  readyState = FakeWebSocket.OPEN
  closed = false
  binaryType = 'arraybuffer'
  onmessage: ((event: MessageEvent<string | ArrayBuffer>) => void) | null = null
  onclose: (() => void) | null = null
  onerror: (() => void) | null = null

  readonly url: string
  readonly sent: string[] = []

  constructor(url: string) {
    this.url = url
    cameraSocketMock.sockets.push(this)
  }

  send(data: string) {
    this.sent.push(data)
  }

  receive(data: string | ArrayBuffer) {
    if (this.readyState === FakeWebSocket.CLOSED) return
    this.onmessage?.(new MessageEvent('message', { data }) as MessageEvent<string | ArrayBuffer>)
  }

  fail() {
    if (this.readyState === FakeWebSocket.CLOSED) return
    this.readyState = FakeWebSocket.CLOSED
    this.onclose?.()
  }

  close() {
    this.closed = true
    if (this.readyState === FakeWebSocket.CLOSED) return
    this.readyState = FakeWebSocket.CLOSED
    this.onclose?.()
  }
}

class FakeSourceBuffer extends EventTarget {
  updating = false
  mode = 'segments'
  buffered = { length: 0, start: () => 0, end: () => 0 } as unknown as TimeRanges

  private readonly record: FakeSourceBufferRecord

  constructor(record: FakeSourceBufferRecord) {
    super()
    this.record = record
  }

  appendBuffer() {
    this.record.appended += 1
  }

  remove() {
    this.record.removed += 1
  }
}

class FakeMediaSource extends EventTarget {
  readyState = 'closed'

  static isTypeSupported(mimeType: string) {
    return cameraSocketMock.supported === null || cameraSocketMock.supported.includes(mimeType)
  }

  addSourceBuffer(mimeType: string) {
    const record: FakeSourceBufferRecord = { mimeType, appended: 0, removed: 0 }
    cameraSocketMock.sourceBuffers.push(record)
    return new FakeSourceBuffer(record) as unknown as SourceBuffer
  }

  endOfStream() {
    this.readyState = 'ended'
  }

  open() {
    this.readyState = 'open'
    this.dispatchEvent(new Event('sourceopen'))
  }
}

export function installCameraSocketMock() {
  define('WebSocket', FakeWebSocket)
  define('MediaSource', FakeMediaSource)

  URL.createObjectURL = (source: Blob | MediaSource) => {
    if (source instanceof FakeMediaSource) queueMicrotask(() => source.open())
    return 'blob:camera'
  }
  URL.revokeObjectURL = () => {}
}

function define(name: string, value: unknown) {
  Object.defineProperty(globalThis, name, { value, writable: true, configurable: true })
}
