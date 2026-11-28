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

test.describe('Workflow trigger pipeline · Webhook', () => {
  test.beforeEach(async ({ page, request }) => {
    const api = await newApiContext(request)
    await resetDatabase(api)
    await api.dispose()
    await loginAsAdmin(page)
  })

  test('an inbound webhook POST (with matching secret) fires the bound workflow; wrong/no secret does not', async ({
    page,
    request: baseRequest,
  }, testInfo) => {
    test.setTimeout(180_000)

    const api = await newApiContext(baseRequest)
    const virtual = await newVirtualDevicesContext(baseRequest)
    const suffix = `${RUN_ID}-r${testInfo.retry}-webhook`
    const targetLightName = `Webhook Target ${suffix}`
    const targetSourceId = `e2e-webhook-target-${suffix}`
    const workflowName = `Webhook Workflow ${suffix}`
    const automationName = `Webhook Automation ${suffix}`
    const webhookId = `e2e-webhook-${suffix}`
    const secret = `s3cr3t-${suffix}`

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

      const automation = await json<AutomationResponse>(
        await api.post('/api/automations', {
          data: {
            Name: automationName,
            WorkflowId: workflowId,
            Triggers: [
              {
                TriggerTypeId: 'Webhook',
                ConfigurationJson: JSON.stringify({ webhookId, secret }),
              },
            ],
          },
        }),
        'create webhook automation',
      )
      expect(automation.id).toBeTruthy()

      await patchVirtualState(virtual, targetSourceId, { on: 'INIT' })
      await expectVirtualDeviceState(virtual, targetSourceId, { on: 'INIT' })

      const webhookUrl = `/api/automations/triggers/webhook/${webhookId}`

      const noSecretResp = await api.post(webhookUrl, { data: { hello: 'world' } })
      expect(
        noSecretResp.status(),
        'webhook POST without the secret header must be rejected',
      ).toBe(404)

      const wrongSecretResp = await api.post(webhookUrl, {
        headers: { 'X-Webhook-Secret': 'definitely-not-the-secret' },
        data: { hello: 'world' },
      })
      expect(wrongSecretResp.status(), 'webhook POST with a wrong secret must be rejected').toBe(404)

      await page.waitForTimeout(1_500)
      const afterRejects = await virtual.get(`/api/devices/${targetSourceId}`)
      expect(afterRejects.ok()).toBeTruthy()
      expect(
        ((await afterRejects.json()) as { state: { on?: unknown } }).state.on,
        'light must NOT change from a rejected webhook',
      ).toBe('INIT')

      const okResp = await api.post(webhookUrl, {
        headers: { 'X-Webhook-Secret': secret },
        data: { hello: 'world' },
      })
      expect(okResp.ok(), `webhook POST with the matching secret HTTP: ${okResp.status()}`).toBeTruthy()

      await expectVirtualDeviceState(virtual, targetSourceId, { on: true })
    } finally {
      await virtual.dispose()
      await api.dispose()
    }
  })
})
