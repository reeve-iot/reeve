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
import { loginAsAdmin, expectVirtualDeviceState, driveFeedTriggerUntil } from '../support/functional-fixtures'
import { resetDatabase } from '../support/seed'
import { addSetPropertyTurningOn, publishIfDraft } from '../support/workflow-build'

interface WorkflowSummary {
  id: string
  name: string
}

interface AutomationResponse {
  id: string
  name: string
}

test.describe('Workflow trigger-driven execution · StateChange', () => {
  test.beforeEach(async ({ page, request }) => {
    const api = await newApiContext(request)
    await resetDatabase(api)
    await api.dispose()
    await loginAsAdmin(page)
  })

  test('a StateChange trigger on device A fires the bound workflow which switches device B @replicas', async ({
    page,
    request: baseRequest,
  }, testInfo) => {
    test.setTimeout(180_000)

    const api = await newApiContext(baseRequest)
    const virtual = await newVirtualDevicesContext(baseRequest)
    const suffix = `${RUN_ID}-r${testInfo.retry}-trig`
    const triggerLightName = `Trigger Light ${suffix}`
    const targetLightName = `Target Light ${suffix}`
    const triggerSourceId = `e2e-trig-source-${suffix}`
    const targetSourceId = `e2e-trig-target-${suffix}`
    const workflowName = `Triggered Workflow ${suffix}`
    const automationName = `Triggered Automation ${suffix}`

    try {
      await resetVirtualDevices(virtual)
      await createVirtualLight(virtual, triggerSourceId, triggerLightName)
      await createVirtualLight(virtual, targetSourceId, targetLightName)
      const pluginInstanceId = await ensureVirtualDevicesPlugin(api)
      await resyncVirtualDevices(api, pluginInstanceId)
      const triggerDevice = await waitForDeviceBySourceId(api, triggerSourceId)
      const targetDevice = await waitForDeviceBySourceId(api, targetSourceId)

      await page.goto('/app/workflows')
      await page.getByTestId('create-workflow-button').click()
      await page.getByLabel('Workflow name').fill(workflowName)
      await page.getByRole('button', { name: 'Create workflow', exact: true }).click()

      await addSetPropertyTurningOn(page, targetLightName)

      const saveResponse = page.waitForResponse(
        (r) =>
          /\/api\/workflows\/[\w-]+$/.test(r.url()) &&
          r.request().method() === 'PUT' &&
          r.ok(),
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
      const summaries = await json<WorkflowSummary[]>(
        await api.get('/api/workflows'),
        'list workflows',
      )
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
                  deviceId: triggerDevice.id,
                  canonicalCapabilityKey: 'light.isOn',
                  toValue: 'true',
                }),
              },
            ],
          },
        }),
        'create automation',
      )
      expect(automation.id).toBeTruthy()

      await patchVirtualState(virtual, triggerSourceId, { on: 'OFF' })
      await patchVirtualState(virtual, targetSourceId, { on: 'INIT' })
      await expectVirtualDeviceState(virtual, triggerSourceId, { on: 'OFF' })
      await expectVirtualDeviceState(virtual, targetSourceId, { on: 'INIT' })

      await driveFeedTriggerUntil(virtual, {
        triggerSourceId,
        resetState: { on: 'OFF' },
        fireState: { on: 'ON' },
        expectSourceId: targetSourceId,
        expected: { on: true },
      })

      const triggerAfter = await virtual.get(`/api/devices/${triggerSourceId}`)
      expect(triggerAfter.ok()).toBeTruthy()
      const triggerAfterBody = (await triggerAfter.json()) as { state: { on?: unknown } }
      expect(
        triggerAfterBody.state.on,
        'trigger device must reflect the value we patched (ON), unchanged by the bound workflow',
      ).toBe('ON')

      void targetDevice
    } finally {
      await virtual.dispose()
      await api.dispose()
    }
  })
})
