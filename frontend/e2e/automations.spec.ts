import { expect, test } from '@playwright/test'
import { RUN_ID } from './support/env'
import {
  createAutomation,
  createWorkflow,
  json,
  newApiContext,
  newVirtualDevicesContext,
  presenceLightOnWorkflow,
} from './support/api'
import { createVirtualLight, ensureVirtualDevicesPlugin, patchVirtualState, resetVirtualDevices, resyncVirtualDevices, waitForDeviceBySourceId } from './support/virtual-devices'
import { expectVirtualDeviceState, driveFeedTriggerUntil } from './support/functional-fixtures'
import { loginThroughUi } from './support/ui'
import { resetDatabase } from './support/seed'
import { buildAndPublishSetPropertyWorkflow } from './support/workflow-build'
import { skipWithoutAdminPassword } from './support/prerequisites'

test.describe('Automations & Workflows', () => {
  skipWithoutAdminPassword('Set E2E_ADMIN_PASSWORD to run automation E2E tests.')

  test('Simple automation: trigger on device state, execute workflow @replicas', async ({ page, request: baseRequest }, testInfo) => {
    test.setTimeout(120_000)
    const api = await newApiContext(baseRequest)
    const virtual = await newVirtualDevicesContext(baseRequest)
    const suffix = `${RUN_ID}-r${testInfo.retry}-auto`
    await resetDatabase(api)

    await resetVirtualDevices(virtual)
    const sourceId = `e2e-presence-${suffix}`
    await createVirtualLight(virtual, sourceId, `Presence Sensor ${suffix}`)
    const lightSourceId = `e2e-automation-light-${suffix}`
    await createVirtualLight(virtual, lightSourceId, `Automation Light ${suffix}`)

    const pluginId = await ensureVirtualDevicesPlugin(api)
    await resyncVirtualDevices(api, pluginId)
    const presenceSensor = await waitForDeviceBySourceId(api, sourceId)
    const light = await waitForDeviceBySourceId(api, lightSourceId)

    const workflow = await createWorkflow(api, `Turn on light ${suffix}`, 'Simple automation workflow', presenceLightOnWorkflow(light.id))

    await createAutomation(
      api,
      `Motion detected ${suffix}`,
      'Turn on light when motion detected',
      workflow.id,
      [
        {
          triggerTypeId: 'StateChange',
          configurationJson: JSON.stringify({ deviceId: presenceSensor.id, canonicalCapabilityKey: 'light.isOn', toValue: 'true' }),
        },
      ],
    )

    await driveFeedTriggerUntil(virtual, {
      triggerSourceId: sourceId,
      resetState: { on: false },
      fireState: { on: true },
      expectSourceId: lightSourceId,
      expected: { on: true, brightness: 85 },
    })

    await expectVirtualDeviceState(virtual, lightSourceId, { on: true, brightness: 85 })

    await loginThroughUi(page)
    await page.getByRole('link', { name: 'Automations' }).click()
    await expect(page.getByTestId('automation-card').filter({ hasText: `Motion detected ${suffix}` })).toBeVisible()

    await virtual.dispose()
    await api.dispose()
  })

  test('Automation fires a workflow built through the visual editor', async ({ page, request: baseRequest }, testInfo) => {
    test.setTimeout(180_000)
    const api = await newApiContext(baseRequest)
    const virtual = await newVirtualDevicesContext(baseRequest)
    const suffix = `${RUN_ID}-r${testInfo.retry}-ui-built`
    const sensorSourceId = `e2e-ui-built-sensor-${suffix}`
    const lightSourceId = `e2e-ui-built-light-${suffix}`
    const lightFriendlyName = `UI Built Light ${suffix}`
    const workflowName = `UI Built Workflow ${suffix}`

    try {
      await resetDatabase(api)
      await resetVirtualDevices(virtual)
      await createVirtualLight(virtual, sensorSourceId, `UI Built Sensor ${suffix}`)
      await createVirtualLight(virtual, lightSourceId, lightFriendlyName)
      const pluginId = await ensureVirtualDevicesPlugin(api)
      await resyncVirtualDevices(api, pluginId)
      const sensor = await waitForDeviceBySourceId(api, sensorSourceId)
      await waitForDeviceBySourceId(api, lightSourceId)

      await loginThroughUi(page)

      const workflowId = await buildAndPublishSetPropertyWorkflow(page, api, {
        workflowName,
        deviceFriendlyName: lightFriendlyName,
      })

      const automationName = `UI Built Automation ${suffix}`
      await createAutomation(
        api,
        automationName,
        'Automation bound to a UI-built workflow',
        workflowId,
        [
          {
            triggerTypeId: 'StateChange',
            configurationJson: JSON.stringify({ deviceId: sensor.id, canonicalCapabilityKey: 'light.isOn', toValue: 'true' }),
          },
        ],
      )

      await driveFeedTriggerUntil(virtual, {
        triggerSourceId: sensorSourceId,
        resetState: { on: false },
        fireState: { on: true },
        expectSourceId: lightSourceId,
        expected: { on: true },
      })

      await expectVirtualDeviceState(virtual, lightSourceId, { on: true })

      await page.getByRole('link', { name: 'Automations' }).click()
      await expect(page.getByTestId('automation-card').filter({ hasText: automationName })).toBeVisible()
    } finally {
      await virtual.dispose()
      await api.dispose()
    }
  })

  test('Workflow execution logs are available in the UI', async ({ page, request: baseRequest }, testInfo) => {
    test.setTimeout(120_000)
    const api = await newApiContext(baseRequest)
    const virtual = await newVirtualDevicesContext(baseRequest)
    const suffix = `${RUN_ID}-r${testInfo.retry}-auto`
    await resetDatabase(api)

    await resetVirtualDevices(virtual)
    const sensorSourceId = `e2e-exec-sensor-${suffix}`
    const lightSourceId = `e2e-exec-light-${suffix}`
    await createVirtualLight(virtual, sensorSourceId, `Execute Sensor ${suffix}`)
    await createVirtualLight(virtual, lightSourceId, `Executable Light ${suffix}`)
    const pluginId = await ensureVirtualDevicesPlugin(api)
    await resyncVirtualDevices(api, pluginId)
    const sensor = await waitForDeviceBySourceId(api, sensorSourceId)
    const light = await waitForDeviceBySourceId(api, lightSourceId)

    const workflow = await createWorkflow(api, `Executable workflow ${suffix}`, 'Workflow for execution testing', presenceLightOnWorkflow(light.id))

    await createAutomation(
      api,
      `Execute test ${suffix}`,
      'Test automation execution',
      workflow.id,
      [
        {
          triggerTypeId: 'StateChange',
          configurationJson: JSON.stringify({ deviceId: sensor.id, canonicalCapabilityKey: 'light.isOn', toValue: 'true' }),
        },
      ],
    )

    await driveFeedTriggerUntil(virtual, {
      triggerSourceId: sensorSourceId,
      resetState: { on: false },
      fireState: { on: true },
      expectSourceId: lightSourceId,
      expected: { on: true, brightness: 85 },
    })

    await expectVirtualDeviceState(virtual, lightSourceId, { on: true, brightness: 85 })

    await loginThroughUi(page)
    await page.getByRole('link', { name: 'Automations' }).click()
    const automationCard = page.getByTestId('automation-card').filter({ hasText: `Execute test ${suffix}` })
    await expect(automationCard).toBeVisible()
    await automationCard.getByTestId('automation-history-button').click()
    await expect(page.getByTestId('execution-history-table')).toBeVisible({ timeout: 15_000 })
    await expect(page.getByTestId('execution-row').first()).toBeVisible()

    await virtual.dispose()
    await api.dispose()
  })

  test('Multiple automations on same workflow', async ({ page, request: baseRequest }, testInfo) => {
    test.setTimeout(120_000)
    const api = await newApiContext(baseRequest)
    const virtual = await newVirtualDevicesContext(baseRequest)
    const suffix = `${RUN_ID}-r${testInfo.retry}-auto`
    await resetDatabase(api)

    await resetVirtualDevices(virtual)
    const sensorSourceId = `e2e-multi-sensor-${suffix}`
    const lightSourceId = `e2e-multi-light-${suffix}`
    await createVirtualLight(virtual, sensorSourceId, `Multi Sensor ${suffix}`)
    await createVirtualLight(virtual, lightSourceId, `Multi Light ${suffix}`)

    const pluginId = await ensureVirtualDevicesPlugin(api)
    await resyncVirtualDevices(api, pluginId)
    const sensor = await waitForDeviceBySourceId(api, sensorSourceId)
    const light = await waitForDeviceBySourceId(api, lightSourceId)

    const workflow = await createWorkflow(api, `Multi workflow ${suffix}`, 'Shared workflow for multiple automations', presenceLightOnWorkflow(light.id))

    await createAutomation(
      api,
      `Multi trigger 1 ${suffix}`,
      'First automation',
      workflow.id,
      [
        {
          triggerTypeId: 'StateChange',
          configurationJson: JSON.stringify({ deviceId: sensor.id, canonicalCapabilityKey: 'light.isOn', toValue: 'true' }),
        },
      ],
    )

    await createAutomation(
      api,
      `Multi trigger 2 ${suffix}`,
      'Second automation',
      workflow.id,
      [
        {
          triggerTypeId: 'StateChange',
          configurationJson: JSON.stringify({ deviceId: sensor.id, canonicalCapabilityKey: 'light.brightness', toValue: '100' }),
        },
      ],
    )

    await loginThroughUi(page)
    await page.getByRole('link', { name: 'Automations' }).click()
    await expect(page.getByTestId('automation-card').filter({ hasText: `Multi trigger 1 ${suffix}` })).toBeVisible()
    await expect(page.getByTestId('automation-card').filter({ hasText: `Multi trigger 2 ${suffix}` })).toBeVisible()

    await expect.poll(
      async () => {
        await patchVirtualState(virtual, sensorSourceId, { on: false, brightness: 0 })
        await patchVirtualState(virtual, sensorSourceId, { on: true })
        await patchVirtualState(virtual, sensorSourceId, { brightness: 100 })

        const paged = await json<{ items: Array<{ id: string }> }>(
          await api.get(`/api/workflows/${workflow.id}/executions`),
          'list workflow executions',
        )
        return paged.items.length
      },
      { intervals: [2_000, 3_000, 5_000], timeout: 90_000 },
    ).toBeGreaterThanOrEqual(2)

    await virtual.dispose()
    await api.dispose()
  })

  test('Automation can be enabled and disabled', async ({ page, request: baseRequest }, testInfo) => {
    const api = await newApiContext(baseRequest)
    const virtual = await newVirtualDevicesContext(baseRequest)
    const suffix = `${RUN_ID}-r${testInfo.retry}-auto`
    await resetDatabase(api)

    await resetVirtualDevices(virtual)
    const sourceId = `e2e-toggle-auto-${suffix}`
    await createVirtualLight(virtual, sourceId, `Toggle Light ${suffix}`)
    const pluginId = await ensureVirtualDevicesPlugin(api)
    await resyncVirtualDevices(api, pluginId)
    const light = await waitForDeviceBySourceId(api, sourceId)

    const workflow = await createWorkflow(api, `Toggle workflow ${suffix}`, 'Toggle workflow', presenceLightOnWorkflow(light.id))

    await createAutomation(
      api,
      `Toggle automation ${suffix}`,
      'Test automation toggle',
      workflow.id,
      [
        {
          triggerTypeId: 'Webhook',
          configurationJson: JSON.stringify({ webhookId: `test-${suffix}` }),
        },
      ],
    )

    await loginThroughUi(page)
    await page.getByRole('link', { name: 'Automations' }).click()
    const automationCard = page.getByTestId('automation-card').filter({ hasText: `Toggle automation ${suffix}` })
    await expect(automationCard).toBeVisible()

    const disableToggle = automationCard.getByTestId('automation-enable-toggle')
    await disableToggle.click()
    await expect(automationCard).toContainText(/disabled|off/i)

    await disableToggle.click()
    await expect(automationCard).toContainText(/enabled|on/i)

    await virtual.dispose()
    await api.dispose()
  })
})
