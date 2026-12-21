import { expect, test } from '@playwright/test'

import { newApiContext, newVirtualDevicesContext } from '../support/api'
import {
  createVirtualLight,
  ensureVirtualDevicesPlugin,
  resetVirtualDevices,
  resyncVirtualDevices,
  waitForDeviceBySourceId,
} from '../support/virtual-devices'

test.describe('the arrange path against the deployed simulator', () => {
  test('a device created in the simulator is discovered by the backend @replicas', async () => {
    test.setTimeout(180_000)

    const api = await newApiContext()
    try {
      const instanceId = await ensureVirtualDevicesPlugin(api)
      await resyncVirtualDevices(api, instanceId)

      const virtualApi = await newVirtualDevicesContext()
      try {
        await resetVirtualDevices(virtualApi)
        await createVirtualLight(virtualApi, 'e2e-arrange-light', 'Arrange Light')

        const device = await waitForDeviceBySourceId(api, 'e2e-arrange-light')
        expect(device?.friendlyName).toBe('Arrange Light')
      } finally {
        await virtualApi.dispose()
      }
    } finally {
      await api.dispose()
    }
  })
})
