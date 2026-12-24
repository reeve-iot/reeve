import { act, screen, waitFor } from '@testing-library/react'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { setupUser } from '../../test/userEvent'
import { apiClient } from '../../lib/api'
import { renderApp } from '../../test/render'
import { SEEDED_BLOCK_TYPES } from '../../test/seededBlockTypes'
import type { WorkflowResponse, WorkflowSummaryResponse } from '../../contracts/automationContracts'
import { useWorkflowEditorStore } from './workflow-editor/store/workflowEditorStore'

const ID = 'aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa'

const summary: WorkflowSummaryResponse = {
  id: ID, name: 'Alpha Flow', description: null, hostMetadata: null, isEnabled: true, hasImportWarnings: false,
  importWarningsJson: null, hasInputParameters: false, hasOutputParameters: false, updatedAtUtc: '2026-09-28T10:00:00Z',
  lastExecutedAtUtc: null, executionCount: 0, lastExecutionStatus: null, hasUnpublishedChanges: false, currentVersionNumber: 1,
}

const stored: WorkflowResponse = {
  id: ID, name: 'Alpha Flow', description: null, hostMetadata: null, hasImportWarnings: false, revision: 3,
  importWarningsJson: null, mode: 'Single', executionTimeoutSeconds: null, retryPolicyJson: null, maxConcurrentRuns: 1,
  maxQueuedRuns: 10, overflowBehavior: 'Drop', currentVersionNumber: 1,
  definitionJson: JSON.stringify({ nodes: [], edges: [] }), inputParametersJson: '[]', outputParametersJson: '[]',
  draftVersionId: null, draftVersionNumber: null, createdByUserId: '11111111-0000-4000-8000-000000000001',
  createdAtUtc: '2026-09-28T10:00:00Z', updatedAtUtc: '2026-09-28T10:00:00Z',
}

async function openAndEdit() {
  const user = setupUser()
  const { router } = await renderApp({ path: '/app/workflows' })
  await user.click(await screen.findByLabelText('Edit Alpha Flow'))
  await screen.findByTestId('workflow-editor-close-button')
  act(() => useWorkflowEditorStore.getState().addNode('GetProperty', { x: 300, y: 0 }))
  return { user, router }
}

describe('the address of the workflow editor and unsaved changes', () => {
  beforeEach(() => {
    vi.spyOn(apiClient.workflows, 'list').mockResolvedValue([summary])
    vi.spyOn(apiClient.automationFolders, 'list').mockResolvedValue([])
    vi.spyOn(apiClient.workflowBlocks, 'list').mockResolvedValue(SEEDED_BLOCK_TYPES)
    vi.spyOn(apiClient.workflows, 'get').mockResolvedValue(stored)
  })

  afterEach(() => { vi.restoreAllMocks() })

  it('asks before browser back drops the changes, and stays when told to', async () => {
    const { user, router } = await openAndEdit()

    await act(() => router.navigate(-1))
    await user.click(await screen.findByRole('button', { name: 'Stay' }))

    await waitFor(() => expect(screen.queryByTestId('unsaved-changes-dialog')).not.toBeInTheDocument())
    expect(router.state.location.search).toBe(`?edit=${ID}`)
    expect(useWorkflowEditorStore.getState().nodes.some((node) => node.blockTypeId === 'GetProperty')).toBe(true)
  })

  it('goes back to the list once the changes may be lost', async () => {
    const { user, router } = await openAndEdit()

    await act(() => router.navigate(-1))
    await user.click(await screen.findByRole('button', { name: 'Leave anyway' }))

    expect(await screen.findByLabelText('Edit Alpha Flow')).toBeInTheDocument()
    expect(router.state.location.search).toBe('')
  })

  it('asks once when the editor is closed, then leaves its address', async () => {
    const { user, router } = await openAndEdit()

    await user.click(screen.getByTestId('workflow-editor-close-button'))
    await user.click(await screen.findByTestId('close-unsaved-changes-confirm'))

    expect(await screen.findByLabelText('Edit Alpha Flow')).toBeInTheDocument()
    expect(screen.queryByTestId('unsaved-changes-dialog')).not.toBeInTheDocument()
    expect(router.state.location.search).toBe('')
  })
})
