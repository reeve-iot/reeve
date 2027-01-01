import { resolve } from 'node:path'
import vm from 'node:vm'
import { describe, expect, it, vi } from 'vitest'
import { bundleWidgetRuntime } from '../../../../widget-runtime'

describe('the built runtime', () => {
  it('runs as one classic script in a bare frame and serves a widget over the port it is given', async () => {
    const code = await bundleWidgetRuntime(resolve(__dirname, '../../../..'))
    const parent = { postMessage: vi.fn() }
    const sandbox: Record<string, unknown> = {
      parent,
      console,
      structuredClone,
      MessageChannel,
      location: { origin: 'https://reeve.test' },
      document: { body: {} },
      addEventListener: () => {},
      ResizeObserver: class {
        observe() {}
      },
    }
    sandbox.window = sandbox

    new vm.Script(code).runInContext(vm.createContext(sandbox))

    expect(parent.postMessage).toHaveBeenCalledExactlyOnceWith({ type: 'reeve:hello' }, 'https://reeve.test', [
      expect.anything(),
    ])
    const [, , [port]] = parent.postMessage.mock.calls[0] as [unknown, string, MessagePort[]]
    const { ReeveWidgetSDK: sdk } = sandbox as unknown as {
      ReeveWidgetSDK: {
        onConfig: (callback: (config: unknown) => void) => void
        subscribe: (deviceId: string, key: string, callback: (value: unknown) => void) => void
      }
    }
    const asked: unknown[] = []
    port.onmessage = (event: MessageEvent) => asked.push(event.data)
    const onConfig = vi.fn()
    sdk.onConfig(onConfig)
    sdk.subscribe('lamp', 'light.isOn', () => {})
    port.postMessage({ type: 'reeve:welcome', sdk: 1, config: { title: 'Lamp' } })

    await vi.waitFor(() => expect(asked).toHaveLength(1))
    expect(onConfig).toHaveBeenCalledWith({ title: 'Lamp' })
    expect(asked[0]).toEqual({ type: 'watch', n: 1, ref: { kind: 'device', id: 'lamp' }, key: 'light.isOn' })
    port.close()
  })
})
