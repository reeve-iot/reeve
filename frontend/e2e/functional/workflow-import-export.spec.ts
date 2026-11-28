import { expect, test } from '@playwright/test'
import { createWorkflow, createdWorkflow, json, newApiContext, newVirtualDevicesContext, setPropertyLiterals, setPropertyNode } from '../support/api'
import { resetDatabase, seedDevice, expectVirtualDeviceState } from '../support/functional-fixtures'

interface WorkflowExportDto {
  schemaVersion: string
  exportedAtUtc: string
  name: string
  description?: string | null
  definitionJson: string
  inputParametersJson?: string | null
  outputParametersJson?: string | null
  executionTimeoutSeconds?: number | null
  retryPolicyJson?: string | null
}

test.describe('Workflow Import/Export', () => {
  test.beforeEach(async ({ request }) => {
    const api = await newApiContext(request)
    await resetDatabase(api)
    await api.dispose()
  })

  test('should export workflow and import it with device mapping', async ({ request }) => {
    const api = await newApiContext(request)
    const virtual = await newVirtualDevicesContext(request)
    const device = await seedDevice(api, 'Light', 'Living Room Light')

    const workflow = await createWorkflow(api, 'Original Workflow', 'export/import round trip', {
      nodes: [
        { id: '__workflow_input__', blockTypeId: 'WorkflowInput', position: { x: 0, y: 0 }, configuration: {} },
        setPropertyNode('set-state', { x: 200, y: 0 }, 'Boolean'),
      ],
      edges: [
        {
          id: 'e___workflow_input___set-state', sourceNodeId: '__workflow_input__', targetNodeId: 'set-state',
          mappings: setPropertyLiterals(device.id, 'light.isOn', true),
        },
      ],
    })

    const exportData = await json<WorkflowExportDto>(await api.get(`/api/workflows/${workflow.id}/export`), 'export workflow')
    const validation = await json<{ deviceReferenceIds: string[] }>(
      await api.post('/api/workflows/import/validate', { data: exportData }),
      'validate workflow import',
    )
    expect(validation.deviceReferenceIds).toContain(device.id)

    await resetDatabase(api)
    await api.dispose()

    const freshApi = await newApiContext(request)
    const newDevice = await seedDevice(freshApi, 'Light', 'New Living Room Light')

    const importResult = await createdWorkflow(await freshApi.post('/api/workflows/import', {
      data: {
        definition: exportData,
        overrideName: 'Imported Workflow',
        deviceIdMapping: {
          [device.id]: newDevice.id,
        },
      },
    }), 'import workflow with mapped device')

    await freshApi.post(`/api/workflows/${importResult.id}/execute`, { data: {} })
    await expectVirtualDeviceState(virtual, newDevice.sourceId, { on: true })

    await virtual.dispose()
    await freshApi.dispose()
  })
})
