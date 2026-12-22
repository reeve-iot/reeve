import { expect, test } from '@playwright/test'
import { RUN_ID } from '../support/env'
import { json, newApiContext, newVirtualDevicesContext } from '../support/api'
import {
  createVirtualDevice,
  createVirtualLight,
  ensureVirtualDevicesPlugin,
  patchVirtualState,
  resetVirtualDevices,
  resyncVirtualDevices,
  waitForDeviceBySourceId,
} from '../support/virtual-devices'
import { loginAsAdmin, expectVirtualDeviceState, driveFeedTriggerUntil } from '../support/functional-fixtures'
import { resetDatabase } from '../support/seed'
import { addSetPropertyTurningOn, publishIfDraft } from '../support/workflow-build'

interface WorkflowSummary {
  id: string
  name: string
}

interface AutomationResponse {
  id: string
}

test.describe('Workflow trigger-driven execution · StateChange (canonical)', () => {
  test.beforeEach(async ({ page, request }) => {
    const api = await newApiContext(request)
    await resetDatabase(api)
    await api.dispose()
    await loginAsAdmin(page)
  })

  test('a CANONICAL sensor.temperature StateChange trigger fires the bound workflow which switches a light @replicas', async ({
    page,
    request: baseRequest,
  }, testInfo) => {
    test.setTimeout(180_000)

    const api = await newApiContext(baseRequest)
    const virtual = await newVirtualDevicesContext(baseRequest)
    const suffix = `${RUN_ID}-r${testInfo.retry}-ctrig`
    const sensorName = `Trigger Sensor ${suffix}`
    const targetLightName = `Target Light ${suffix}`
    const sensorSourceId = `e2e-ctrig-sensor-${suffix}`
    const targetSourceId = `e2e-ctrig-target-${suffix}`
    const workflowName = `Canonical Triggered Workflow ${suffix}`
    const automationName = `Canonical Triggered Automation ${suffix}`

    try {
      await resetVirtualDevices(virtual)
      await createVirtualDevice(virtual, sensorSourceId, sensorName, 'Sensor', { temperature: 20.0, battery: 100 })
      await createVirtualLight(virtual, targetSourceId, targetLightName)
      const pluginInstanceId = await ensureVirtualDevicesPlugin(api)
      await resyncVirtualDevices(api, pluginInstanceId)
      const sensorDevice = await waitForDeviceBySourceId(api, sensorSourceId)
      const targetDevice = await waitForDeviceBySourceId(api, targetSourceId)

      await page.goto('/app/workflows')
      await page.getByTestId('create-workflow-button').click()
      await page.getByLabel('Workflow name').fill(workflowName)
      await page.getByRole('button', { name: 'Create workflow', exact: true }).click()

      await addSetPropertyTurningOn(page, targetLightName)

      const saveResponse = page.waitForResponse(
        (r) => /\/api\/workflows\/[\w-]+$/.test(r.url()) && r.request().method() === 'PUT' && r.ok(),
        { timeout: 20_000 },
      )
      await page.getByTestId('workflow-editor-save-button').click()
      const saveWarning = page.getByRole('dialog', { name: /Save workflow with validation issues/i })
      if (await saveWarning.isVisible().catch(() => false)) {
        await saveWarning.getByRole('button', { name: /Save anyway/i }).click()
      }
      await saveResponse

      await page.goto('/app/workflows')
      await expect(page.getByText(workflowName)).toBeVisible({ timeout: 10_000 })
      const summaries = await json<WorkflowSummary[]>(await api.get('/api/workflows'), 'list workflows')
      const summary = summaries.find((s) => s.name === workflowName)
      expect(summary).toBeDefined()
      const workflowId = summary!.id

      await publishIfDraft(api, workflowId)

      const automation = await json<AutomationResponse>(
        await api.post('/api/automations', {
          data: {
            Name: automationName,
            WorkflowId: workflowId,
            Triggers: [
              {
                TriggerTypeId: 'StateChange',
                ConfigurationJson: JSON.stringify({
                  deviceId: sensorDevice.id,
                  canonicalCapabilityKey: 'sensor.temperature',
                  fromValue: '20',
                  toValue: '21.5',
                }),
              },
            ],
          },
        }),
        'create canonical automation',
      )
      expect(automation.id).toBeTruthy()

      await patchVirtualState(virtual, sensorSourceId, { temperature: 20.0 })
      await patchVirtualState(virtual, targetSourceId, { on: false })
      await expectVirtualDeviceState(virtual, sensorSourceId, { temperature: 20.0 })
      await expectVirtualDeviceState(virtual, targetSourceId, { on: false })

      await driveFeedTriggerUntil(virtual, {
        triggerSourceId: sensorSourceId,
        resetState: { temperature: 20.0 },
        fireState: { temperature: 21.5 },
        expectSourceId: targetSourceId,
        expected: { on: true },
      })

      void targetDevice
    } finally {
      await virtual.dispose()
      await api.dispose()
    }
  })
})
