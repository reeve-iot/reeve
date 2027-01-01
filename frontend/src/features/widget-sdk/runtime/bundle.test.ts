import { resolve } from 'node:path'
import vm from 'node:vm'
import { describe, expect, it, vi } from 'vitest'
import { bundleWidgetRuntime } from '../../../../widget-runtime'

describe('the built runtime', () => {
  it('runs as one classic script in a bare frame and serves a widget over the port it is given', async () => {
    const code = await bundleWidgetRuntime(resolve(__dirname, '../../../..'))
    const listeners: ((event: unknown) => void)[] = []
    const parent = { postMessage: vi.fn() }
    const sandbox: Record<string, unknown> = {
      parent,
      console,
      structuredClone,
      document: { body: {} },
      addEventListener: (_type: string, listener: (event: unknown) => void) => listeners.push(listener),
      removeEventListener: () => {},
      ResizeObserver: class {
        observe() {}
      },
    }
    sandbox.window = sandbox

    new vm.Script(code).runInContext(vm.createContext(sandbox))

    expect(parent.postMessage).toHaveBeenCalledWith({ type: 'reeve:hello' }, '*')
    const { ReeveWidgetSDK: sdk } = sandbox as unknown as {
      ReeveWidgetSDK: {
        onConfig: (callback: (config: unknown) => void) => void
        subscribe: (deviceId: string, key: string, callback: (value: unknown) => void) => void
      }
    }
    const channel = new MessageChannel()
    const asked: unknown[] = []
    channel.port1.onmessage = (event: MessageEvent) => asked.push(event.data)
    const onConfig = vi.fn()
    sdk.onConfig(onConfig)
    sdk.subscribe('lamp', 'light.isOn', () => {})
    for (const listener of listeners) {
      listener({ source: parent, data: { type: 'reeve:welcome', sdk: 1, config: { title: 'Lamp' } }, ports: [channel.port2] })
    }

    await vi.waitFor(() => expect(asked).toHaveLength(1))
    expect(onConfig).toHaveBeenCalledWith({ title: 'Lamp' })
    expect(asked[0]).toEqual({ type: 'watch', n: 1, ref: { kind: 'device', id: 'lamp' }, key: 'light.isOn' })
    channel.port1.close()
    channel.port2.close()
  })
})
