import { expect, test } from '@playwright/test'
import { linearWorkflowDefinition } from '../support/workflow-build'
import { RUN_ID } from '../support/env'
import { createdWorkflow, json, newApiContext, newVirtualDevicesContext, setPropertyLiterals, setPropertyNode } from '../support/api'
import {
  createVirtualLight,
  ensureVirtualDevicesPlugin,
  patchVirtualState,
  resetVirtualDevices,
  resyncVirtualDevices,
  waitForDeviceBySourceId,
} from '../support/virtual-devices'
import { loginAsAdmin } from '../support/functional-fixtures'
import { resetDatabase } from '../support/seed'

test.describe('Dashboard · multi-widget realtime orchestration', () => {
  test.beforeEach(async ({ request }) => {
    const api = await newApiContext(request)
    try {
      await resetDatabase(api)
    } finally {
      await api.dispose()
    }
  })

  test('workflow execution updates two device widgets simultaneously via SignalR', async ({
    page,
    request: baseRequest,
  }, testInfo) => {
    test.setTimeout(90_000)
    const api = await newApiContext(baseRequest)
    const virtual = await newVirtualDevicesContext(baseRequest)
    const suffix = `${RUN_ID}-r${testInfo.retry}-orchestra`

    try {
      await resetVirtualDevices(virtual)
      const sourceIdA = `e2e-orch-A-${suffix}`
      const sourceIdB = `e2e-orch-B-${suffix}`
      await createVirtualLight(virtual, sourceIdA, `Orchestra A ${suffix}`)
      await createVirtualLight(virtual, sourceIdB, `Orchestra B ${suffix}`)
      const pluginInstanceId = await ensureVirtualDevicesPlugin(api)
      await resyncVirtualDevices(api, pluginInstanceId)
      const lightA = await waitForDeviceBySourceId(api, sourceIdA)
      const lightB = await waitForDeviceBySourceId(api, sourceIdB)

      await patchVirtualState(virtual, sourceIdA, { on: false, brightness: 0 })
      await patchVirtualState(virtual, sourceIdB, { on: false, brightness: 0 })

      const definitionJson = linearWorkflowDefinition(
        [
          setPropertyNode('set-a-on', { x: 100, y: 100 }, 'Boolean'),
          setPropertyNode('set-a-brightness', { x: 100, y: 240 }, 'Number'),
          setPropertyNode('set-b-on', { x: 300, y: 100 }, 'Boolean'),
          setPropertyNode('set-b-brightness', { x: 300, y: 240 }, 'Number'),
        ],
        {
          'set-a-on': setPropertyLiterals(lightA.id, 'light.isOn', true),
          'set-a-brightness': setPropertyLiterals(lightA.id, 'light.brightness', 100),
          'set-b-on': setPropertyLiterals(lightB.id, 'light.isOn', true),
          'set-b-brightness': setPropertyLiterals(lightB.id, 'light.brightness', 100),
        },
      )
      const workflow = await createdWorkflow(
        await api.post('/api/workflows', {
          data: {
            name: `Orchestra Workflow ${suffix}`,
            description: 'multi-widget realtime fan-out target',
            definitionJson,
          },
        }),
        'create orchestra workflow',
      )

      await json(
        await api.post('/api/dashboards/personal', {
          data: {
            name: `Orchestra Dashboard ${suffix}`,
            definitionJson: JSON.stringify({
              version: 1,
              rootContainer: {
                id: 'root',
                layout: 'leaf',
                sizes: [],
                children: [],
                widgets: [
                  { id: 'wA', type: 'device', label: 'Light A', deviceId: lightA.id, hiddenCapabilities: [] },
                  { id: 'wB', type: 'device', label: 'Light B', deviceId: lightB.id, hiddenCapabilities: [] },
                ],
              },
            }),
          },
        }),
        'create orchestra dashboard',
      )

      await loginAsAdmin(page)
      await page.goto('/app/dashboard')
      await page.getByRole('tab', { name: `Orchestra Dashboard ${suffix}` }).click()

      const stateTexts = page.getByTestId('device-state-text')
      await expect(stateTexts).toHaveCount(2, { timeout: 10_000 })
      await expect(stateTexts.nth(0)).toContainText(/OFF/i, { timeout: 10_000 })
      await expect(stateTexts.nth(1)).toContainText(/OFF/i, { timeout: 10_000 })

      const execResp = await api.post(`/api/workflows/${workflow.id}/execute`, { data: {} })
      expect(execResp.ok(), `execute orchestra: ${execResp.status()}`).toBeTruthy()

      await expect(stateTexts.nth(0)).toContainText(/ON/i, { timeout: 90_000 })
      await expect(stateTexts.nth(1)).toContainText(/ON/i, { timeout: 90_000 })

      for (const sourceId of [sourceIdA, sourceIdB]) {
        const resp = await virtual.get(`/api/devices/${sourceId}`)
        expect(resp.ok()).toBeTruthy()
        const body = (await resp.json()) as { state: { on?: unknown } }
        expect(
          body.state.on === true || body.state.on === 'ON',
          `virtual device ${sourceId} must reflect on=true (got ${JSON.stringify(body.state.on)})`,
        ).toBeTruthy()
      }
    } finally {
      await virtual.dispose()
      await api.dispose()
    }
  })
})
