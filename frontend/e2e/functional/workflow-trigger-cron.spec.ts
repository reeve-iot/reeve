import { expect, test } from '@playwright/test'
import { RUN_ID } from '../support/env'
import { json, newApiContext, newVirtualDevicesContext } from '../support/api'
import {
  createVirtualLight,
  ensureVirtualDevicesPlugin,
  patchVirtualState,
  resetVirtualDevices,
  resyncVirtualDevices,
  waitForDeviceBySourceId,
} from '../support/virtual-devices'
import { loginAsAdmin, expectVirtualDeviceState } from '../support/functional-fixtures'
import { resetDatabase } from '../support/seed'
import { buildAndPublishSetPropertyWorkflow } from '../support/workflow-build'

interface AutomationResponse {
  id: string
}

test.describe('Workflow trigger pipeline · Cron', () => {
  test.beforeEach(async ({ page, request }) => {
    const api = await newApiContext(request)
    await resetDatabase(api)
    await api.dispose()
    await loginAsAdmin(page)
  })

  test('an every-minute cron schedule fires the bound workflow at the minute boundary', async ({
    page,
    request: baseRequest,
  }, testInfo) => {
    test.setTimeout(180_000)

    const api = await newApiContext(baseRequest)
    const virtual = await newVirtualDevicesContext(baseRequest)
    const suffix = `${RUN_ID}-r${testInfo.retry}-cron`
    const targetLightName = `Cron Target ${suffix}`
    const targetSourceId = `e2e-cron-target-${suffix}`
    const workflowName = `Cron Workflow ${suffix}`
    const automationName = `Cron Automation ${suffix}`

    try {
      await resetVirtualDevices(virtual)
      await createVirtualLight(virtual, targetSourceId, targetLightName)
      const pluginInstanceId = await ensureVirtualDevicesPlugin(api)
      await resyncVirtualDevices(api, pluginInstanceId)
      await waitForDeviceBySourceId(api, targetSourceId)

      const workflowId = await buildAndPublishSetPropertyWorkflow(page, api, {
        workflowName,
        deviceFriendlyName: targetLightName,
      })

      await patchVirtualState(virtual, targetSourceId, { on: 'INIT' })
      await expectVirtualDeviceState(virtual, targetSourceId, { on: 'INIT' })

      const automation = await json<AutomationResponse>(
        await api.post('/api/automations', {
          data: {
            Name: automationName,
            WorkflowId: workflowId,
            Triggers: [
              {
                TriggerTypeId: 'Cron',
                ConfigurationJson: JSON.stringify({ cronExpression: '* * * * *' }),
              },
            ],
          },
        }),
        'create cron automation',
      )
      expect(automation.id).toBeTruthy()

      await expectVirtualDeviceState(virtual, targetSourceId, { on: true }, 90_000)
    } finally {
      await virtual.dispose()
      await api.dispose()
    }
  })
})
