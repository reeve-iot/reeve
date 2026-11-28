import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { reloadOnPreloadError } from './preloadErrorReload'

function fireOn(target: EventTarget): Event {
  const event = new Event('vite:preloadError', { cancelable: true })
  target.dispatchEvent(event)
  return event
}

describe('reloadOnPreloadError', () => {
  beforeEach(() => window.sessionStorage.clear())
  afterEach(() => vi.restoreAllMocks())

  it('reloads on the first failed chunk load and suppresses the error', () => {
    const target = new EventTarget() as unknown as Window
    const reload = vi.fn()
    reloadOnPreloadError(target, reload, () => 1_000)

    const event = fireOn(target)

    expect(reload).toHaveBeenCalledTimes(1)
    expect(event.defaultPrevented).toBe(true)
  })

  it('does not reload again while the chunk is still missing, so it cannot loop', () => {
    const target = new EventTarget() as unknown as Window
    const reload = vi.fn()
    let clock = 1_000
    reloadOnPreloadError(target, reload, () => clock)

    fireOn(target)
    clock += 5_000
    const second = fireOn(target)

    expect(reload).toHaveBeenCalledTimes(1)
    expect(second.defaultPrevented).toBe(false)
  })

  it('reloads again for a later deploy once the window has passed', () => {
    const target = new EventTarget() as unknown as Window
    const reload = vi.fn()
    let clock = 1_000
    reloadOnPreloadError(target, reload, () => clock)

    fireOn(target)
    clock += 120_000
    fireOn(target)

    expect(reload).toHaveBeenCalledTimes(2)
  })

  it('leaves the error to surface when storage cannot hold the loop guard', () => {
    const target = new EventTarget() as unknown as Window
    const reload = vi.fn()
    vi.spyOn(Storage.prototype, 'getItem').mockImplementation(() => {
      throw new Error('blocked')
    })
    reloadOnPreloadError(target, reload, () => 1_000)

    const event = fireOn(target)

    expect(reload).not.toHaveBeenCalled()
    expect(event.defaultPrevented).toBe(false)
  })
})
