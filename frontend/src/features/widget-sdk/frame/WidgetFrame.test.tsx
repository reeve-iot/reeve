import { act, fireEvent, screen } from '@testing-library/react'
import { afterEach, describe, expect, it, vi } from 'vitest'
import { renderWithTheme } from '../../../test/render'
import { WidgetFrame, type FrameManifest } from './WidgetFrame'
import { useAuthStore } from '../../auth/authStore'
import { buildUser } from '../../../test/fixtures'
import { fakeHost, guid, openedPort } from '../../../test/widgetFrame'

const lamp = guid(1)
const otherLamp = guid(2)
const manifest: FrameManifest = {
  displayName: 'Lamp widget',
  dataBindings: [{ name: 'lamp', type: 'Device' }],
  capabilities: ['realtime'],
}

afterEach(() => vi.restoreAllMocks())

function iframe() {
  return screen.getByTitle('Lamp widget') as HTMLIFrameElement
}

function sayHello(element = iframe()) {
  const source = element.contentWindow!
  const postMessage = vi.spyOn(source, 'postMessage').mockImplementation(() => {})
  act(() => {
    window.dispatchEvent(new MessageEvent('message', { source, data: { type: 'reeve:hello' } }))
  })
  return postMessage as unknown as ReturnType<typeof vi.fn>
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
  const view = renderWithTheme(<WidgetFrame {...base} />)
  return {
    ...fake,
    unmount: view.unmount,
    rerender: (next: Partial<Parameters<typeof WidgetFrame>[0]>) => view.rerender(<WidgetFrame {...base} {...next} />),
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
  ])('serves a manifest %s as that version of the API', (_name, declared, sdk) => {
    mount({ manifest: { ...manifest, ...declared } })

    const frame = openedPort(sayHello())

    expect(frame.welcome.sdk).toBe(sdk)
    frame.port.close()
  })

  it('merges the bindings into the configuration it hands over', () => {
    mount()

    const frame = openedPort(sayHello())

    expect(frame.welcome).toEqual({ type: 'reeve:welcome', sdk: 1, config: { title: 'Kitchen', lamp } })
    frame.port.close()
  })

  it('starts the widget again when a binding changes, and ends the old port', async () => {
    const { rerender, watches, host } = mount()
    const before = iframe()
    const old = openedPort(sayHello())
    old.send({ type: 'watch', n: 1, ref: { kind: 'device', id: lamp }, key: 'light.isOn' })
    await old.settled()

    rerender({ dataBindings: { lamp: otherLamp } })
    await old.closed

    expect(watches[0].stopped).toBe(true)
    expect(iframe()).not.toBe(before)
    const again = openedPort(sayHello())
    expect(again.welcome.config).toEqual({ title: 'Kitchen', lamp: otherLamp })
    again.send({ type: 'watch', n: 1, ref: { kind: 'device', id: lamp }, key: 'light.isOn' })
    expect(await again.answerTo(1)).toMatchObject([{ type: 'error' }])
    expect(host.watchValue).toHaveBeenCalledTimes(1)
    again.port.close()
  })

  it('keeps the running widget when it renders again with the same configuration', async () => {
    const { rerender } = mount()
    const before = iframe()
    const frame = openedPort(sayHello())

    rerender({ config: { title: 'Kitchen' }, dataBindings: { lamp } })
    frame.send({ type: 'watch', n: 1, ref: { kind: 'device', id: otherLamp } })

    expect(iframe()).toBe(before)
    expect(await frame.answerTo(1)).toMatchObject([{ type: 'error' }])
    frame.port.close()
  })

  it('stops the watches and ends the port on unmount, and answers no later hello', async () => {
    const { unmount, watches } = mount()
    const source = iframe().contentWindow!
    const postMessage = sayHello()
    const frame = openedPort(postMessage)
    frame.send({ type: 'watch', n: 1, ref: { kind: 'device', id: lamp }, key: 'light.isOn' })
    await frame.settled()

    unmount()
    await frame.closed
    window.dispatchEvent(new MessageEvent('message', { source, data: { type: 'reeve:hello' } }))

    expect(watches[0].stopped).toBe(true)
    expect(postMessage).toHaveBeenCalledTimes(1)
  })

  it('tells the session about the loads of the frame', async () => {
    const { watches } = mount()
    const frame = openedPort(sayHello())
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
    const fixed = openedPort(sayHello())
    fixed.send({ type: 'height', height: 123 })
    await fixed.settled()
    expect(iframe().style.height).toBe('100%')

    rerender({ fitHeight: true })
    const fitted = openedPort(sayHello())
    fitted.send({ type: 'height', height: 123 })
    await fitted.settled()

    expect(iframe().style.height).toBe('123px')
    fitted.port.close()
  })

  it('reports a removed device to the newest callback', async () => {
    const first = vi.fn()
    const second = vi.fn()
    const { rerender, watches } = mount({ onMissing: first })
    const frame = openedPort(sayHello())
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
    const old = openedPort(sayHello())
    old.send({ type: 'watch', n: 1, ref: { kind: 'device', id: lamp }, key: 'light.isOn' })
    await old.settled()

    act(() => useAuthStore.getState().setAuthenticated({ ...buildUser([]), id: 'second' }))
    await old.closed

    expect(watches[0].stopped).toBe(true)
    expect(iframe()).not.toBe(before)
    const again = openedPort(sayHello())
    again.send({ type: 'watch', n: 1, ref: { kind: 'device', id: lamp }, key: 'light.isOn' })
    await again.settled()
    expect(watches).toHaveLength(2)
    again.port.close()
  })
})
