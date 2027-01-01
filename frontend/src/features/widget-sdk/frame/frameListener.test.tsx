import { afterEach, describe, expect, it, vi } from 'vitest'
import { listenForFrame } from './frameListener'
import { sayHello } from '../../../test/widgetFrame'

const stops: (() => void)[] = []

afterEach(() => {
  for (const stop of stops.splice(0)) stop()
  document.body.replaceChildren()
})

function frame() {
  const iframe = document.createElement('iframe')
  document.body.append(iframe)
  const hello = vi.fn()
  const stop = listenForFrame(iframe, hello)
  stops.push(stop)
  return { iframe, hello, stop, window: iframe.contentWindow! }
}

function say(source: Window | null, data: unknown = { type: 'reeve:hello' }) {
  return sayHello(source, { data }).hostPort
}

describe('frameListener', () => {
  it('gives a hello only to the frame whose window sent it', () => {
    const first = frame()
    const second = frame()

    const port = say(second.window)

    expect(second.hello).toHaveBeenCalledExactlyOnceWith(port)
    expect(first.hello).not.toHaveBeenCalled()
  })

  it('ignores a hello of another window, of the page itself and of no window', () => {
    const known = frame()
    const stranger = document.createElement('iframe')
    document.body.append(stranger)

    say(stranger.contentWindow)
    say(window)
    known.iframe.remove()
    say(null)

    expect(known.hello).not.toHaveBeenCalled()
  })

  it('ignores everything but hello', () => {
    const known = frame()

    say(known.window, { type: 'widget:ready' })
    say(known.window, { type: 'reeve:hello', deviceId: 'x' })
    say(known.window, { type: 'watch', n: 1 })
    say(known.window, null)

    expect(known.hello).not.toHaveBeenCalled()
  })

  it('ignores a hello of a document that kept its origin', () => {
    const known = frame()

    sayHello(known.window, { origin: window.location.origin })
    sayHello(known.window, { origin: 'https://elsewhere.test' })
    sayHello(known.window, { origin: '' })

    expect(known.hello).not.toHaveBeenCalled()
  })

  it.each([0, 2])('ignores a hello that came with %i ports', (count) => {
    const known = frame()
    const ports = Array.from({ length: count }, () => new MessageChannel().port2)

    window.dispatchEvent(
      new MessageEvent('message', { source: known.window, origin: 'null', data: { type: 'reeve:hello' }, ports }),
    )

    expect(known.hello).not.toHaveBeenCalled()
  })

  it('forgets a frame that stopped listening and listens only while a frame is there', () => {
    const add = vi.spyOn(window, 'addEventListener')
    const remove = vi.spyOn(window, 'removeEventListener')
    const first = frame()
    const second = frame()

    first.stop()
    say(first.window)
    expect(remove).not.toHaveBeenCalled()
    second.stop()

    expect(first.hello).not.toHaveBeenCalled()
    expect(add).toHaveBeenCalledTimes(1)
    expect(remove).toHaveBeenCalledTimes(1)
    vi.restoreAllMocks()
  })
})
