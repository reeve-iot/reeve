/// <reference types="node" />
import { createHash } from 'node:crypto'
import { createServer, type Server } from 'node:http'
import type { AddressInfo, Socket } from 'node:net'
import { http, HttpResponse, passthrough } from 'msw'
import { afterAll, afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { server as msw } from '../test/server'
import { createRestartLoop } from './hubConnection'

vi.doUnmock('@microsoft/signalr')

const RECORD_SEPARATOR = '\u001e'

function textFrame(text: string): Buffer {
  const payload = Buffer.from(text)
  const header = payload.length < 126
    ? Buffer.from([0x81, payload.length])
    : Buffer.from([0x81, 126, payload.length >> 8, payload.length & 0xff])
  return Buffer.concat([header, payload])
}

function startHub(): Promise<{ server: Server; origin: string; upgrades: string[]; sockets: Socket[] }> {
  const upgrades: string[] = []
  const sockets: Socket[] = []
  const server = createServer((_, response) => response.writeHead(404).end())
  server.on('upgrade', (request, socket: Socket) => {
    upgrades.push(request.url ?? '')
    sockets.push(socket)
    const accept = createHash('sha1')
      .update(`${request.headers['sec-websocket-key']}258EAFA5-E914-47DA-95CA-C5AB0DC85B11`)
      .digest('base64')
    socket.write(
      'HTTP/1.1 101 Switching Protocols\r\nUpgrade: websocket\r\nConnection: Upgrade\r\n'
      + `Sec-WebSocket-Accept: ${accept}\r\n\r\n`,
    )
    socket.once('data', () => {
      socket.write(textFrame(`{}${RECORD_SEPARATOR}`))
      socket.write(textFrame(`{"type":1,"target":"pushed","arguments":["hello"]}${RECORD_SEPARATOR}`))
    })
    socket.on('error', () => undefined)
  })
  return new Promise((resolve) => {
    server.listen(0, '127.0.0.1', () => {
      const { port } = server.address() as AddressInfo
      resolve({ server, origin: `http://127.0.0.1:${port}`, upgrades, sockets })
    })
  })
}

describe('hubConnectionBuilder', () => {
  let hub: Awaited<ReturnType<typeof startHub>>
  let negotiations: string[]

  beforeEach(async () => {
    hub = await startHub()
    negotiations = []
    msw.use(
      http.post(`${hub.origin}/hubs/*`, ({ request }) => {
        negotiations.push(new URL(request.url).pathname)
        return new HttpResponse(null, { status: 404 })
      }),
      http.get(`${hub.origin}/hubs/*`, () => passthrough()),
    )
    vi.stubEnv('VITE_API_BASE_URL', hub.origin)
    vi.resetModules()
  })

  afterEach(async () => {
    vi.unstubAllEnvs()
    for (const socket of hub.sockets) socket.destroy()
    await new Promise((resolve) => hub.server.close(resolve))
  })

  afterAll(() => {
    vi.resetModules()
  })

  it('opens the hub socket without ever calling negotiate, so no second request needs the same replica', async () => {
    const { hubConnectionBuilder } = await import('./hubConnection')
    const connection = hubConnectionBuilder('/hubs/devices').build()
    const pushed = new Promise((resolve) => connection.on('pushed', resolve))

    await connection.start()

    await expect(pushed).resolves.toBe('hello')
    expect(negotiations).toEqual([])
    expect(hub.upgrades).toEqual(['/hubs/devices'])
    await connection.stop()
  })

  it('is what keeps negotiate away: a plain builder against the same hub negotiates first', async () => {
    const { HubConnectionBuilder } = await import('@microsoft/signalr')
    const connection = new HubConnectionBuilder().withUrl(`${hub.origin}/hubs/devices`).build()

    await expect(connection.start()).rejects.toThrow()

    expect(negotiations).toEqual(['/hubs/devices/negotiate'])
    expect(hub.upgrades).toEqual([])
  })
})

describe('createRestartLoop', () => {
  beforeEach(() => {
    vi.useFakeTimers()
  })

  afterEach(() => {
    vi.useRealTimers()
  })

  it('keeps trying at the same pace however long the outage lasts', () => {
    const restart = vi.fn(() => loop.schedule())
    const loop = createRestartLoop(restart)

    loop.schedule()
    vi.advanceTimersByTime(4_999)
    expect(restart).not.toHaveBeenCalled()
    vi.advanceTimersByTime(3_600_000)

    expect(restart.mock.calls.length).toBeGreaterThanOrEqual(600)
    expect(restart.mock.calls.length).toBeLessThanOrEqual(720)
    loop.cancel()
  })

  it('restarts at once when the browser is back online, and only once for that outage', () => {
    const restart = vi.fn()
    const loop = createRestartLoop(restart)

    loop.schedule()
    window.dispatchEvent(new Event('online'))
    expect(restart).toHaveBeenCalledTimes(1)

    window.dispatchEvent(new Event('online'))
    vi.advanceTimersByTime(60_000)
    expect(restart).toHaveBeenCalledTimes(1)
  })

  it('arms one restart at a time', () => {
    const restart = vi.fn()
    const loop = createRestartLoop(restart)

    loop.schedule()
    loop.schedule()
    vi.advanceTimersByTime(60_000)

    expect(restart).toHaveBeenCalledTimes(1)
  })

  it('restarts nothing once cancelled', () => {
    const restart = vi.fn()
    const loop = createRestartLoop(restart)

    loop.schedule()
    loop.cancel()
    loop.schedule()
    window.dispatchEvent(new Event('online'))
    vi.advanceTimersByTime(60_000)

    expect(restart).not.toHaveBeenCalled()
  })
})
