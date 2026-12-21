import { expect, test } from '@playwright/test'
import { RUN_ID } from '../support/env'
import { json, newApiContext, newVirtualDevicesContext } from '../support/api'
import { createVirtualDevice, createVirtualLight, ensureVirtualDevicesPlugin, resetVirtualDevices, resyncVirtualDevices, waitForDeviceBySourceId } from '../support/virtual-devices'
import { resetDatabase } from '../support/seed'
import { seedComplexWorkflow, expectVirtualDeviceState, getMailhogMessages, driveFeedTriggerUntil } from '../support/functional-fixtures'
import { setTestClock } from '../support/test-clock'

interface WorkflowExecutionSummary {
  id: string
  status: string
}

interface PagedWorkflowExecutions {
  items: WorkflowExecutionSummary[]
  totalCount: number
  skip: number
  take: number
}

test.describe('Suite 2: Complex Workflow Execution', () => {
  test.beforeEach(async ({ request: baseRequest }) => {
    const api = await newApiContext(baseRequest)
    await resetDatabase(api)
    await api.dispose()
  })

  test('Workflow execution with time condition (Then branch) @replicas', async ({ request: baseRequest }, testInfo) => {
    const api = await newApiContext(baseRequest)
    await setTestClock(api, '2026-05-10T23:00:00Z')
    const virtual = await newVirtualDevicesContext(baseRequest)
    const suffix = `${RUN_ID}-r${testInfo.retry}-cw`

    await resetVirtualDevices(virtual)
    const lightSourceId = `e2e-cw-light-${suffix}`
    const motionSourceId = `e2e-cw-motion-${suffix}`

    await createVirtualLight(virtual, lightSourceId, `CW Light ${suffix}`)
    await createVirtualDevice(virtual, motionSourceId, `CW Motion ${suffix}`, 'Sensor', { motion: false, battery: 100 })

    const pluginId = await ensureVirtualDevicesPlugin(api)
    await resyncVirtualDevices(api, pluginId)
    const light = await waitForDeviceBySourceId(api, lightSourceId)
    const motion = await waitForDeviceBySourceId(api, motionSourceId)

    const { workflowId } = await seedComplexWorkflow(api, light.id, motion.id)

    try {
      await driveFeedTriggerUntil(virtual, {
        triggerSourceId: motionSourceId,
        resetState: { motion: false },
        fireState: { motion: true },
        expectSourceId: lightSourceId,
        expected: { on: true, brightness: 30 },
      })
    } catch (e) {
      const executions = (await json<PagedWorkflowExecutions>(await api.get(`/api/workflows/${workflowId}/executions`), 'get executions')).items
      if (executions.length > 0) {
        const logs = await api.get(`/api/workflows/${workflowId}/executions/${executions[0].id}`)
        console.log('WORKFLOW EXECUTION:', JSON.stringify(await logs.json(), null, 2))
      }
      throw e
    }

    await expect.poll(async () => {
      const items = (await json<PagedWorkflowExecutions>(await api.get(`/api/workflows/${workflowId}/executions`), 'get executions')).items
      return items[0]?.status
    }, { timeout: 10_000 }).toBe('Succeeded')

    const messages = await getMailhogMessages(virtual)
    expect(messages.some((message) => message.Content.Body.includes('Late motion'))).toBeTruthy()

    await virtual.dispose()
    await api.dispose()
  })

  test('Workflow execution with time condition (Else branch) @replicas', async ({ request: baseRequest }, testInfo) => {
    const api = await newApiContext(baseRequest)
    await setTestClock(api, '2026-05-10T14:00:00Z')
    const virtual = await newVirtualDevicesContext(baseRequest)
    const suffix = `${RUN_ID}-r${testInfo.retry}-cw-else`

    await resetVirtualDevices(virtual)
    const lightSourceId = `e2e-cw-else-light-${suffix}`
    const motionSourceId = `e2e-cw-else-motion-${suffix}`

    await createVirtualLight(virtual, lightSourceId, `CW Light Else ${suffix}`)
    await createVirtualDevice(virtual, motionSourceId, `CW Motion Else ${suffix}`, 'Sensor', { motion: false, battery: 100 })

    const pluginId = await ensureVirtualDevicesPlugin(api)
    await resyncVirtualDevices(api, pluginId)
    const light = await waitForDeviceBySourceId(api, lightSourceId)
    const motion = await waitForDeviceBySourceId(api, motionSourceId)

    const { workflowId } = await seedComplexWorkflow(api, light.id, motion.id)

    await driveFeedTriggerUntil(virtual, {
      triggerSourceId: motionSourceId,
      resetState: { motion: false },
      fireState: { motion: true },
      expectSourceId: lightSourceId,
      expected: { on: true, brightness: 100 },
    })

    await expectVirtualDeviceState(virtual, lightSourceId, { on: true, brightness: 100 })

    await expect
      .poll(async () => {
        const page = await json<PagedWorkflowExecutions>(
          await api.get(`/api/workflows/${workflowId}/executions`),
          'get executions',
        )
        return page.items[0]?.status
      }, { message: 'workflow execution never reached a terminal status' })
      .toBe('Succeeded')

    await virtual.dispose()
    await api.dispose()
  })
})
