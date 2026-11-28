import { describe, expect, it } from 'vitest'
import { screen } from '@testing-library/react'
import { setupUser } from '../../../../test/userEvent'
import type { WorkflowBlockTypeResponse } from '../../../../contracts/generated/automations'
import { render } from '../../../../test/render'
import { seedWorkflowEditorStore } from '../test/seedEditorStore'
import { useWorkflowEditorStore } from '../store/workflowEditorStore'
import { NodeConfigPanel } from './NodeConfigPanel'

const HTTP_REQUEST: WorkflowBlockTypeResponse = {
  blockTypeId: 'HttpRequest', displayName: 'HTTP Request', description: '', category: 'Test',
  inputs: [{ name: 'Headers', displayName: 'Headers', type: 'Map<String,String>', isRequired: false, secretValues: true }],
  outputs: [], hasDynamicPorts: false, configurationSchema: [], subCanvasNames: [], subCanvasInputs: {}, subCanvasOutputs: {},
  supportsDeclaredOutputs: false,
}

const seed = () =>
  seedWorkflowEditorStore({
    blockTypes: [HTTP_REQUEST],
    selectedNodeId: 'http',
    nodes: [{
      id: 'http', blockTypeId: 'HttpRequest', position: { x: 0, y: 0 }, passthrough: [],
      configuration: { Headers: { Authorization: '***', 'X-Trace': 'abc' } },
    }],
    edges: [],
  })

describe('the node panel draws a secret header as the library does', () => {
  it('shows a masked value as hidden and kept, and offers to hide a plain one', () => {
    seed()
    render(<NodeConfigPanel />)

    const masked = screen.getByTestId('kv-value-Headers-1')
    expect(masked).toHaveAttribute('type', 'password')
    expect(masked).toHaveAttribute('readonly')
    expect(screen.getByRole('button', { name: 'Replace value of Headers entry 1' })).toBeInTheDocument()
    expect(screen.getByRole('switch', { name: 'Hide value of Headers entry 2' })).not.toBeChecked()
  })

  it('writes a hidden value as protect: and keeps the masked one untouched', async () => {
    const user = setupUser()
    seed()
    render(<NodeConfigPanel />)

    await user.click(screen.getByRole('switch', { name: 'Hide value of Headers entry 2' }))

    expect(useWorkflowEditorStore.getState().nodes.find((n) => n.id === 'http')?.configuration.Headers)
      .toEqual({ Authorization: '***', 'X-Trace': 'protect:abc' })
  })
})
