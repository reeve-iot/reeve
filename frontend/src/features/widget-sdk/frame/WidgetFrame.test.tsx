import { act, fireEvent, screen } from '@testing-library/react'
import { afterEach, describe, expect, it, vi } from 'vitest'
import { ThemeModeToggle } from '../../../components/ThemeModeToggle'
import { renderWithTheme } from '../../../test/render'
import { WidgetFrame, type FrameManifest } from './WidgetFrame'
import { useAuthStore } from '../../auth/authStore'
import { buildUser } from '../../../test/fixtures'
import { fakeHost, guid, sayHello as postHello } from '../../../test/widgetFrame'

const lamp = guid(1)
const otherLamp = guid(2)
const manifest: FrameManifest = {
  displayName: 'Lamp widget',
  dataBindings: [{ name: 'lamp', type: 'Device' }],
  capabilities: ['realtime'],
}

const version2: FrameManifest = { ...manifest, minSdkVersion: '1.20.0' }

function switchTheme() {
  fireEvent.click(screen.getByLabelText('Toggle color scheme'))
}

function systemTheme(initial: 'light' | 'dark') {
  const listeners = new Set<(event: { matches: boolean }) => void>()
  const query = {
    matches: initial === 'dark',
    addListener: (listener: (event: { matches: boolean }) => void) => listeners.add(listener),
    removeListener: (listener: (event: { matches: boolean }) => void) => listeners.delete(listener),
  }
  vi.stubGlobal('matchMedia', () => query)
  return (next: 'light' | 'dark') => {
    query.matches = next === 'dark'
    act(() => listeners.forEach((listener) => listener(query)))
  }
}

afterEach(() => {
  vi.restoreAllMocks()
  vi.unstubAllGlobals()
  localStorage.clear()
})

function iframe() {
  return screen.getByTitle('Lamp widget') as HTMLIFrameElement
}

function sayHello(element = iframe()) {
  let channel!: ReturnType<typeof postHello>
  act(() => {
    channel = postHello(element.contentWindow)
  })
  return channel
}

function mount(props: Partial<Parameters<typeof WidgetFrame>[0]> = {}) {
  const fake = fakeHost()
  const base = {
    widgetId: 'w1',
    src: '/runtime.html',
    manifest,
    config: { title: 'Kitchen' },
    dataBindings: { lamp },
    host: fake.host,
    ...props,
  }
  const tree = (next: Partial<Parameters<typeof WidgetFrame>[0]> = {}) => (
    <>
      <ThemeModeToggle />
      <WidgetFrame {...base} {...next} />
    </>
  )
  const view = renderWithTheme(tree())
  return {
    ...fake,
    unmount: view.unmount,
    rerender: (next: Partial<Parameters<typeof WidgetFrame>[0]>) => view.rerender(tree(next)),
  }
}

describe('WidgetFrame', () => {
  it('sandboxes the widget without the origin of the page', () => {
    mount()

    expect(iframe()).toHaveAttribute('sandbox', 'allow-scripts')
    expect(iframe()).toHaveAttribute('src', '/runtime.html')
  })

  it.each([
    ['without minSdkVersion', {}, 1],
    ['with minSdkVersion', { minSdkVersion: '1.20.0' }, 2],
  ])('serves a manifest %s as that version of the API', async (_name, declared, sdk) => {
    mount({ manifest: { ...manifest, ...declared } })

    const { frame } = sayHello()

    expect((await frame.welcome).sdk).toBe(sdk)
    frame.port.close()
  })

  it('merges the bindings into the configuration it hands over, over the port alone', async () => {
    mount()
    const toWindow = vi.spyOn(iframe().contentWindow!, 'postMessage')

    const { frame } = sayHello()

    expect(await frame.welcome).toEqual({ type: 'reeve:welcome', sdk: 1, config: { title: 'Kitchen', lamp } })
    expect(toWindow).not.toHaveBeenCalled()
    frame.port.close()
  })

  it('starts the widget again when a binding changes, and ends the old port', async () => {
    const { rerender, watches, host } = mount()
    const before = iframe()
    const { frame: old } = sayHello()
    old.send({ type: 'watch', n: 1, ref: { kind: 'device', id: lamp }, key: 'light.isOn' })
    await old.settled()

    rerender({ dataBindings: { lamp: otherLamp } })
    await old.closed

    expect(watches[0].stopped).toBe(true)
    expect(iframe()).not.toBe(before)
    const { frame: again } = sayHello()
    expect((await again.welcome).config).toEqual({ title: 'Kitchen', lamp: otherLamp })
    again.send({ type: 'watch', n: 1, ref: { kind: 'device', id: lamp }, key: 'light.isOn' })
    expect(await again.answerTo(1)).toMatchObject([{ type: 'error' }])
    expect(host.watchValue).toHaveBeenCalledTimes(1)
    again.port.close()
  })

  it('keeps the running widget when it renders again with the same configuration', async () => {
    const { rerender } = mount()
    const before = iframe()
    const { frame } = sayHello()

    rerender({ config: { title: 'Kitchen' }, dataBindings: { lamp } })
    frame.send({ type: 'watch', n: 1, ref: { kind: 'device', id: otherLamp } })

    expect(iframe()).toBe(before)
    expect(await frame.answerTo(1)).toMatchObject([{ type: 'error' }])
    frame.port.close()
  })

  it('stops the watches and ends the port on unmount, and answers no later hello', async () => {
    const { unmount, watches } = mount()
    const source = iframe().contentWindow!
    const { frame } = sayHello()
    frame.send({ type: 'watch', n: 1, ref: { kind: 'device', id: lamp }, key: 'light.isOn' })
    await frame.settled()

    unmount()
    await frame.closed
    const later = postHello(source)

    expect(watches[0].stopped).toBe(true)
    expect(later.posted).not.toHaveBeenCalled()
  })

  it('shows a version 2 widget in the theme of Reeve, and a change of it in the same frame', async () => {
    mount({ manifest: version2 })
    switchTheme()
    const before = iframe()
    expect(before.style.colorScheme).toBe('light')
    const { frame } = sayHello()

    expect(await frame.welcome).toMatchObject({ sdk: 2, theme: 'dark' })
    expect(iframe().style.colorScheme).toBe('dark')
    switchTheme()
    await frame.settled()

    expect(iframe()).toBe(before)
    expect(iframe().style.colorScheme).toBe('light')
    expect(frame.received.filter((message) => message.type === 'theme')).toEqual([{ type: 'theme', theme: 'light' }])
    frame.port.close()
  })

  it('follows the system where Reeve does', async () => {
    const turn = systemTheme('dark')
    localStorage.setItem('mui-mode', 'system')
    mount({ manifest: version2 })
    const { frame } = sayHello()

    expect(await frame.welcome).toMatchObject({ theme: 'dark' })
    turn('light')
    await frame.settled()

    expect(frame.received.filter((message) => message.type === 'theme')).toEqual([{ type: 'theme', theme: 'light' }])
    expect(iframe().style.colorScheme).toBe('light')
    frame.port.close()
  })

  it('gives a version 1 widget no theme, neither in the frame nor on it', async () => {
    mount()
    switchTheme()
    const style = iframe().getAttribute('style')
    const { frame } = sayHello()
    switchTheme()
    await frame.settled()

    expect(await frame.welcome).toEqual({ type: 'reeve:welcome', sdk: 1, config: { title: 'Kitchen', lamp } })
    expect(frame.received.filter((message) => message.type === 'theme')).toEqual([])
    expect(iframe().getAttribute('style')).toBe(style)
    expect(iframe().style.colorScheme).toBeFalsy()
    frame.port.close()
  })

  it('tells the session about the loads of the frame', async () => {
    const { watches } = mount()
    const { frame } = sayHello()
    frame.send({ type: 'watch', n: 1, ref: { kind: 'device', id: lamp }, key: 'light.isOn' })
    await frame.settled()

    fireEvent.load(iframe())
    expect(watches[0].stopped).toBe(false)
    fireEvent.load(iframe())
    await frame.closed

    expect(watches[0].stopped).toBe(true)
  })

  it('fits the frame to the asked height only where that is wanted', async () => {
    const { rerender } = mount()
    const { frame: fixed } = sayHello()
    fixed.send({ type: 'height', height: 123 })
    await fixed.settled()
    expect(iframe().style.height).toBe('100%')

    rerender({ fitHeight: true })
    const { frame: fitted } = sayHello()
    fitted.send({ type: 'height', height: 123 })
    await fitted.settled()

    expect(iframe().style.height).toBe('123px')
    fitted.port.close()
  })

  it('reports a removed device to the newest callback', async () => {
    const first = vi.fn()
    const second = vi.fn()
    const { rerender, watches } = mount({ onMissing: first })
    const { frame } = sayHello()
    frame.send({ type: 'watch', n: 1, ref: { kind: 'device', id: lamp }, key: 'light.isOn' })
    await frame.settled()

    rerender({ onMissing: second })
    watches[0].push({ status: 'missing' })

    expect(second).toHaveBeenCalledWith(lamp)
    expect(first).not.toHaveBeenCalled()
    frame.port.close()
  })

  it('starts the widget again for another signed-in user', async () => {
    useAuthStore.setState({ status: 'authenticated', user: { ...buildUser([]), id: 'first' } })
    const { watches } = mount()
    const before = iframe()
    const { frame: old } = sayHello()
    old.send({ type: 'watch', n: 1, ref: { kind: 'device', id: lamp }, key: 'light.isOn' })
    await old.settled()

    act(() => useAuthStore.getState().setAuthenticated({ ...buildUser([]), id: 'second' }))
    await old.closed

    expect(watches[0].stopped).toBe(true)
    expect(iframe()).not.toBe(before)
    const { frame: again } = sayHello()
    again.send({ type: 'watch', n: 1, ref: { kind: 'device', id: lamp }, key: 'light.isOn' })
    await again.settled()
    expect(watches).toHaveLength(2)
    again.port.close()
  })
})
