import { changesFrom } from '../../test/changes'
import { act, screen, waitFor, within } from '@testing-library/react'
import { setupUser } from '../../test/userEvent'
import { afterEach, beforeAll, describe, expect, it, vi } from 'vitest'
import { apiClient } from '../../lib/api'
import { ApiError } from '../../lib/http'
import { http, HttpResponse } from 'msw'
import { server } from '../../test/server'
import { renderApp, warmUpRoute } from '../../test/render'
import { buildUser } from '../../test/fixtures'
import { findingEditorRoute } from '../alerts/findingLinks'
import type { WorkflowResponse, WorkflowSummaryResponse } from '../../contracts/automationContracts'
import type { AutomationFolderResponse, WorkflowSaveOutcome } from '../../contracts/generated/automations'
import type { WorkflowSaveBody } from './workflowRequest'

vi.mock('./workflow-editor/WorkflowEditor', () => ({
  WorkflowEditor: ({
    workflow,
    onSave,
    onClose,
  }: {
    workflow: WorkflowResponse
    onSave: (body: WorkflowSaveBody) => Promise<unknown>
    onClose: () => void
  }) => (
    <div data-testid="mock-workflow-editor">
      <span data-testid="editor-workflow-id">{workflow?.id}</span>
      <button
        data-testid="mock-save-publish"
        onClick={() =>
          void onSave({
            definition: JSON.stringify({ nodes: [], edges: [] }),
            inputs: '[]',
            outputs: '[]',
            name: workflow.name,
            description: workflow.description ?? null,
            folderId: workflow.hostMetadata?.folderId ?? null,
            concurrency: { mode: 'Single', maxConcurrentRuns: 1, maxQueuedRuns: 10, overflowBehavior: 'Drop' },
            executionTimeoutSeconds: workflow.executionTimeoutSeconds ?? null,
            retryPolicyJson: workflow.retryPolicyJson ?? null,
            changeMessage: null,
            autoPublish: true,
          }).catch(() => undefined)
        }
      >
        publish
      </button>
      <button
        data-testid="mock-save-without-folder"
        onClick={() =>
          void onSave({
            definition: JSON.stringify({ nodes: [], edges: [] }),
            inputs: '[]',
            outputs: '[]',
            name: workflow.name,
            description: workflow.description ?? null,
            folderId: null,
            concurrency: { mode: 'Single', maxConcurrentRuns: 1, maxQueuedRuns: 10, overflowBehavior: 'Drop' },
            executionTimeoutSeconds: workflow.executionTimeoutSeconds ?? null,
            retryPolicyJson: workflow.retryPolicyJson ?? null,
            changeMessage: null,
            autoPublish: true,
          }).catch(() => undefined)
        }
      >
        clear folder
      </button>
      <button data-testid="mock-close" onClick={onClose}>
        close
      </button>
    </div>
  ),
}))

afterEach(() => {
  vi.restoreAllMocks()
})

beforeAll(async () => {
  mockListsWithFolders([mockWorkflow], [mockFolder])
  await warmUpRoute({ path: '/app/workflows' }, (wait) => screen.findByText('Morning Routine', {}, wait))
  vi.restoreAllMocks()
})

function mockEmptyLists() {
  vi.spyOn(apiClient.workflows, 'list').mockResolvedValue([])
  vi.spyOn(apiClient.automationFolders, 'list').mockResolvedValue([])
  vi.spyOn(apiClient.workflowBlocks, 'list').mockResolvedValue([])
}

const mockWorkflow: WorkflowSummaryResponse = {
  id: '11111111-1111-1111-1111-111111111111',
  name: 'Morning Routine',
  description: 'Turns on the lights',
  hostMetadata: null,
  isEnabled: true,
  hasImportWarnings: false,
  importWarningsJson: null,
  hasInputParameters: false,
  hasOutputParameters: false,
  updatedAtUtc: new Date().toISOString(),
  lastExecutedAtUtc: null,
  executionCount: 0,
  lastExecutionStatus: null,
  hasUnpublishedChanges: false,
  currentVersionNumber: null,
}

function mockListsWith(workflows: WorkflowSummaryResponse[]) {
  vi.spyOn(apiClient.workflows, 'list').mockResolvedValue(workflows)
  vi.spyOn(apiClient.automationFolders, 'list').mockResolvedValue([])
  vi.spyOn(apiClient.workflowBlocks, 'list').mockResolvedValue([])
}

function mockListsWithFolders(
  workflows: WorkflowSummaryResponse[],
  folders: AutomationFolderResponse[],
) {
  vi.spyOn(apiClient.workflows, 'list').mockResolvedValue(workflows)
  vi.spyOn(apiClient.automationFolders, 'list').mockResolvedValue(folders)
  vi.spyOn(apiClient.workflowBlocks, 'list').mockResolvedValue([])
}

const mockFolder: AutomationFolderResponse = {
  id: '22222222-2222-2222-2222-222222222222',
  name: 'Mornings',
  icon: null,
  color: null,
  createdByUserId: '33333333-3333-3333-3333-333333333333',
  createdAtUtc: new Date().toISOString(),
  updatedAtUtc: new Date().toISOString(),
}

describe('WorkflowsPage', () => {
  it('still lists a workflow whose folder no longer exists', async () => {
    mockListsWithFolders(
      [{ ...mockWorkflow, hostMetadata: { folderId: '99999999-9999-9999-9999-999999999999' } }],
      [mockFolder],
    )

    await renderApp({ path: '/app/workflows' })

    expect(await screen.findByText('Morning Routine')).toBeInTheDocument()
    expect(screen.queryByRole('heading', { name: 'Mornings' })).not.toBeInTheDocument()
  })

  it('shows the enabled state the list answers and asks for the opposite when the switch is used', async () => {
    const user = setupUser()
    mockListsWith([{ ...mockWorkflow, isEnabled: false }])
    const setEnabled = vi.spyOn(apiClient.workflows, 'setEnabled').mockResolvedValue({
      workflowId: mockWorkflow.id,
      isEnabled: true,
    })

    await renderApp({ path: '/app/workflows' })

    const toggle = await screen.findByRole('switch', { name: /enable morning routine/i })
    expect(toggle).not.toBeChecked()
    await user.click(toggle)

    await waitFor(() => expect(setEnabled).toHaveBeenCalledWith(mockWorkflow.id, { isEnabled: true }))
  })

  it('says so when the switch could not be applied', async () => {
    const user = setupUser()
    mockListsWith([mockWorkflow])
    vi.spyOn(apiClient.workflows, 'setEnabled').mockRejectedValue(new ApiError('Workflow not found', 404))

    await renderApp({ path: '/app/workflows' })
    await user.click(await screen.findByRole('switch', { name: /enable morning routine/i }))

    expect(await screen.findByTestId('workflow-enabled-error')).toHaveTextContent(/workflow not found/i)
  })

  it('groups a workflow under its folder when that folder does exist', async () => {
    mockListsWithFolders([{ ...mockWorkflow, hostMetadata: { folderId: mockFolder.id } }], [mockFolder])

    await renderApp({ path: '/app/workflows' })

    expect(await screen.findByRole('heading', { name: 'Mornings' })).toBeInTheDocument()
    expect(screen.getByText('Morning Routine')).toBeInTheDocument()
  })

  it('creates a workflow in the chosen folder through its host metadata', async () => {
    const user = setupUser()
    mockListsWithFolders([], [mockFolder])
    const createSpy = vi.spyOn(apiClient.workflows, 'create').mockRejectedValue(new ApiError('stop here', 400))

    await renderApp({ path: '/app/workflows' })
    await user.click(await screen.findByTestId('create-workflow-button'))
    const dialog = await screen.findByRole('dialog')
    await user.type(within(dialog).getByLabelText(/workflow name/i), 'My Workflow')
    await user.click(within(dialog).getByRole('combobox'))
    await user.click(await screen.findByRole('option', { name: 'Mornings' }))
    await user.click(within(dialog).getByRole('button', { name: /create workflow/i }))

    await waitFor(() => expect(createSpy).toHaveBeenCalledTimes(1))
    expect(createSpy.mock.calls[0][0]).toMatchObject({ name: 'My Workflow', hostMetadata: { folderId: mockFolder.id } })
  })

  it('creates a workflow outside every folder with no host metadata', async () => {
    const user = setupUser()
    mockListsWithFolders([], [mockFolder])
    const createSpy = vi.spyOn(apiClient.workflows, 'create').mockRejectedValue(new ApiError('stop here', 400))

    await renderApp({ path: '/app/workflows' })
    await user.click(await screen.findByTestId('create-workflow-button'))
    const dialog = await screen.findByRole('dialog')
    await user.type(within(dialog).getByLabelText(/workflow name/i), 'My Workflow')
    await user.click(within(dialog).getByRole('button', { name: /create workflow/i }))

    await waitFor(() => expect(createSpy).toHaveBeenCalledTimes(1))
    expect(createSpy.mock.calls[0][0].hostMetadata).toBeNull()
  })

  it('surfaces the create error in the Create New Workflow dialog when createMutation rejects', async () => {
    const user = setupUser()
    mockEmptyLists()
    vi.spyOn(apiClient.workflows, 'create').mockRejectedValue(
      new ApiError('Name must not exceed 200 characters.', 400),
    )

    await renderApp({ path: '/app/workflows' })

    await user.click(await screen.findByTestId('create-workflow-button'))

    const dialog = await screen.findByRole('dialog')
    await user.type(within(dialog).getByLabelText(/workflow name/i), 'My Workflow')
    await user.click(within(dialog).getByRole('button', { name: /create workflow/i }))

    const alert = await within(dialog).findByTestId('create-workflow-error')
    expect(alert).toHaveTextContent(/must not exceed 200 characters/i)
  })

  it('opens the stored draft when the create answers 503, and never sends the create again', async () => {
    const user = setupUser()
    mockEmptyLists()
    const stored: WorkflowResponse = {
      id: '6b1a0000-0000-4000-8000-0000000000c1', name: 'My Workflow', description: null, hostMetadata: null,
      definitionJson: JSON.stringify({ nodes: [], edges: [] }), inputParametersJson: '[]', outputParametersJson: '[]',
      hasImportWarnings: false, revision: 3, importWarningsJson: null,
      createdByUserId: '11111111-0000-4000-8000-000000000001', createdAtUtc: '2026-09-28T10:00:00Z', updatedAtUtc: '2026-09-28T10:00:00Z',
      mode: 'Single', maxConcurrentRuns: 1, maxQueuedRuns: 10, overflowBehavior: 'Drop',
      currentVersionNumber: null, draftVersionId: 'cccccccc-0000-4000-8000-000000000001', draftVersionNumber: 1,
    }
    const detail = `The save is stored as the draft of workflow '${stored.id}', and publishing it could not be finished. Publish the draft again later.`
    const createSpy = vi.spyOn(apiClient.workflows, 'create').mockRejectedValue(new ApiError(detail, 503, undefined, {
      title: 'Service Unavailable', status: 503, detail, workflow: stored, outcome: 'PublishDeferred',
      versionId: 'cccccccc-0000-4000-8000-000000000001', versionNumber: 1, diagnostics: [], versionPublished: false, publishDeferred: true, droppedSecrets: [],
    }, 5))
    vi.spyOn(apiClient.workflows, 'get').mockResolvedValue(stored)

    await renderApp({ path: '/app/workflows' })
    await user.click(await screen.findByTestId('create-workflow-button'))
    const dialog = await screen.findByRole('dialog')
    await user.type(within(dialog).getByLabelText(/workflow name/i), 'My Workflow')
    await user.click(within(dialog).getByRole('button', { name: /create workflow/i }))

    await waitFor(() => expect(screen.getByTestId('editor-workflow-id')).toHaveTextContent(stored.id))
    expect(screen.queryByRole('button', { name: /create workflow/i })).not.toBeInTheDocument()
    expect(createSpy).toHaveBeenCalledTimes(1)
  })

  it('asks for confirmation before deleting a workflow and only deletes after the user confirms', async () => {
    const user = setupUser()
    mockListsWith([mockWorkflow])
    const deleteSpy = vi.spyOn(apiClient.workflows, 'delete').mockResolvedValue(undefined)

    await renderApp({ path: '/app/workflows' })

    await screen.findByText('Morning Routine')
    await user.click(screen.getByLabelText(/delete morning routine/i))

    expect(deleteSpy).not.toHaveBeenCalled()

    const dialog = await screen.findByRole('dialog')
    await user.click(within(dialog).getByRole('button', { name: /^delete$/i }))

    expect(deleteSpy).toHaveBeenCalledTimes(1)
    expect(deleteSpy.mock.calls[0][0]).toBe(mockWorkflow.id)
  })

  it('shows the reason the server gives when a workflow cannot be deleted', async () => {
    const user = setupUser()
    mockListsWith([mockWorkflow])
    const reason = 'The workflow was installed from a blueprint. Uninstall the blueprint installation(s) first.'
    server.use(http.delete('*/api/workflows/:id', () => HttpResponse.json({ title: 'Conflict', detail: reason, status: 409 }, { status: 409 })))

    await renderApp({ path: '/app/workflows' })

    await screen.findByText('Morning Routine')
    await user.click(screen.getByLabelText(/delete morning routine/i))
    const dialog = await screen.findByRole('dialog')
    await user.click(within(dialog).getByRole('button', { name: /^delete$/i }))

    expect(await screen.findByTestId('workflow-delete-error')).toHaveTextContent(reason)
  })

  it('does not delete the workflow when the confirmation is cancelled', async () => {
    const user = setupUser()
    mockListsWith([mockWorkflow])
    const deleteSpy = vi.spyOn(apiClient.workflows, 'delete').mockResolvedValue(undefined)

    await renderApp({ path: '/app/workflows' })

    await screen.findByText('Morning Routine')
    await user.click(screen.getByLabelText(/delete morning routine/i))

    const dialog = await screen.findByRole('dialog')
    await user.click(within(dialog).getByRole('button', { name: /cancel/i }))

    expect(deleteSpy).not.toHaveBeenCalled()
    await waitFor(() => expect(screen.queryByRole('dialog')).not.toBeInTheDocument())
  })
})

describe('WorkflowsPage — exporting', () => {
  const problem = (detail: string, status: number) =>
    HttpResponse.json({ title: 'Refused', detail, status }, { status, headers: { 'Content-Type': 'application/problem+json' } })

  async function selectFirstWorkflow(user: ReturnType<typeof setupUser>) {
    await user.click(screen.getAllByRole('checkbox').find((box) => !box.closest('.MuiSwitch-root'))!)
  }

  it('shows the reason the server gives when a workflow cannot be exported', async () => {
    const user = setupUser()
    mockListsWith([mockWorkflow])
    server.use(http.get('*/api/workflows/:id/export', () => problem('The workflow is being deleted.', 409)))

    await renderApp({ path: '/app/workflows' })

    await screen.findByText('Morning Routine')
    await user.click(screen.getByRole('button', { name: 'Export' }))

    expect(await screen.findByTestId('workflow-export-error')).toHaveTextContent('The workflow is being deleted.')
  })

  it('shows the reason the server gives when a bundle cannot be exported, and closes the notice', async () => {
    const user = setupUser()
    mockListsWith([mockWorkflow])
    server.use(http.get('*/api/workflows/bundle/export', () => problem('The bundle is too large.', 413)))

    await renderApp({ path: '/app/workflows' })

    await screen.findByText('Morning Routine')
    await selectFirstWorkflow(user)
    await user.click(await screen.findByRole('button', { name: /export as bundle/i }))

    const notice = await screen.findByTestId('workflow-bundle-export-error')
    expect(notice).toHaveTextContent('The bundle is too large.')

    await user.click(within(notice).getByRole('button', { name: /close/i }))
    await waitFor(() => expect(screen.queryByTestId('workflow-bundle-export-error')).not.toBeInTheDocument())
  })

  it('shows both failures when an export and then a bundle export fail, and closes each on its own', async () => {
    const user = setupUser()
    mockListsWith([mockWorkflow])
    server.use(
      http.get('*/api/workflows/bundle/export', () => problem('The bundle is too large.', 413)),
      http.get('*/api/workflows/:id/export', () => problem('The workflow is being deleted.', 409)),
    )

    await renderApp({ path: '/app/workflows' })

    await screen.findByText('Morning Routine')
    await user.click(screen.getByRole('button', { name: 'Export' }))
    await screen.findByTestId('workflow-export-error')
    await selectFirstWorkflow(user)
    await user.click(await screen.findByRole('button', { name: /export as bundle/i }))
    await screen.findByTestId('workflow-bundle-export-error')

    expect(screen.getByTestId('workflow-export-error')).toHaveTextContent('The workflow is being deleted.')
    expect(screen.getByTestId('workflow-bundle-export-error')).toHaveTextContent('The bundle is too large.')

    await user.click(within(screen.getByTestId('workflow-export-error')).getByRole('button', { name: /close/i }))
    await waitFor(() => expect(screen.queryByTestId('workflow-export-error')).not.toBeInTheDocument())
    expect(screen.getByTestId('workflow-bundle-export-error')).toBeInTheDocument()
  })
})

describe('WorkflowsPage — a workflow holding a C# script block', () => {
  const scripted: WorkflowSummaryResponse = { ...mockWorkflow, id: '44444444-4444-4444-4444-444444444444', name: 'Emergency response (script)', currentVersionNumber: 1 }
  const drafted: WorkflowSummaryResponse = { ...mockWorkflow, id: '55555555-5555-5555-5555-555555555555', name: 'Draft with a script', currentVersionNumber: 2, hasUnpublishedChanges: true }
  const rowOf = async (name: string) => (await screen.findByText(name)).closest('.MuiCard-root') as HTMLElement
  const scriptingUser = (cSharpScripting: boolean) =>
    buildUser(undefined, ['Administrator'], { matterBridge: true, managedFeatures: [], cSharpScripting })

  it('marks only the script holders while the deployment turned scripting off, saying which version holds the block', async () => {
    mockListsWith([mockWorkflow, scripted, drafted])
    vi.spyOn(apiClient.workflows, 'scriptHolders').mockResolvedValue({ publishedHolderIds: [scripted.id], draftHolderIds: [drafted.id] })

    await renderApp({ path: '/app/workflows', user: scriptingUser(false) })

    const scriptedRow = await rowOf('Emergency response (script)')
    expect(await within(scriptedRow).findByText('Scripting off')).toBeInTheDocument()
    expect(within(scriptedRow).getByLabelText(/published version of this workflow contains a C# script block.*cannot run/)).toBeInTheDocument()
    const draftRow = await rowOf('Draft with a script')
    expect(within(draftRow).getByLabelText(/unpublished draft .* cannot be saved or published .* published version does not hold it and still runs/)).toBeInTheDocument()
    expect(within(await rowOf('Morning Routine')).queryByText('Scripting off')).not.toBeInTheDocument()
  })

  it('says the script-holder check failed instead of showing an unmarked list as complete', async () => {
    mockListsWith([mockWorkflow, scripted])
    vi.spyOn(apiClient.workflows, 'scriptHolders').mockRejectedValue(new Error('Request failed with status 503'))

    await renderApp({ path: '/app/workflows', user: scriptingUser(false) })

    expect(await screen.findByTestId('workflow-script-holders-error')).toHaveTextContent(/check for workflows that hold a C# script block failed/)
    expect(within(await rowOf('Emergency response (script)')).queryByText('Scripting off')).not.toBeInTheDocument()
  })

  it('neither asks for the script holders nor marks a row while scripting is on', async () => {
    mockListsWith([mockWorkflow, scripted])
    const scriptHolders = vi.spyOn(apiClient.workflows, 'scriptHolders').mockResolvedValue({ publishedHolderIds: [scripted.id], draftHolderIds: [] })

    await renderApp({ path: '/app/workflows', user: scriptingUser(true) })

    expect(await screen.findByText('Emergency response (script)')).toBeInTheDocument()
    expect(screen.queryByText('Scripting off')).not.toBeInTheDocument()
    expect(scriptHolders).not.toHaveBeenCalled()
  })
})

describe('WorkflowsPage — publish cascade', () => {
  const summaryA: WorkflowSummaryResponse = {
    ...mockWorkflow,
    id: 'aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa',
    name: 'Alpha Flow',
  }
  const summaryB: WorkflowSummaryResponse = {
    ...mockWorkflow,
    id: 'bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb',
    name: 'Beta Flow',
  }

  const detailFor = (id: string, name: string): WorkflowResponse => ({
    id,
    name,
    description: null,
    hostMetadata: null,
    hasImportWarnings: false,
    revision: 3,
    importWarningsJson: null,
    mode: 'Single',
    executionTimeoutSeconds: null,
    retryPolicyJson: null,
    maxConcurrentRuns: 1,
    maxQueuedRuns: 10,
    overflowBehavior: 'Drop',
    currentVersionNumber: 1,
    definitionJson: JSON.stringify({ nodes: [], edges: [] }),
    inputParametersJson: '[]',
    outputParametersJson: '[]',
    draftVersionId: null,
    draftVersionNumber: null,
    createdByUserId: '11111111-0000-4000-8000-000000000001',
    createdAtUtc: '2026-09-28T10:00:00Z',
    updatedAtUtc: '2026-09-28T10:00:00Z',
  })

  const PUBLISHED_VERSION_ID = 'cccccccc-0000-4000-8000-000000000001'
  const saveMembers = (outcome: WorkflowSaveOutcome) => ({
    outcome,
    versionId: outcome === 'Unchanged' || outcome === 'DraftUnchanged' ? null : PUBLISHED_VERSION_ID,
    versionNumber: outcome === 'Unchanged' || outcome === 'DraftUnchanged' ? null : 2,
    diagnostics: [],
    versionPublished: outcome === 'Published',
    publishDeferred: outcome === 'PublishDeferred',
  })

  const cascadeWithDisabled = (workflow: WorkflowResponse) => ({
    workflow,
    ...saveMembers('Published'),
    cascade: {
      hasErrors: true,
      disabledAutomations: [
        {
          automationId: '99999999-9999-9999-9999-999999999999',
          automationName: 'Nightly Lights',
          reason: 'Required input is no longer produced by the workflow.',
        },
      ],
    },
  })

  function mockEditorEnvironment() {
    vi.spyOn(apiClient.workflows, 'list').mockResolvedValue([summaryA, summaryB])
    vi.spyOn(apiClient.automationFolders, 'list').mockResolvedValue([])
    vi.spyOn(apiClient.workflowBlocks, 'list').mockResolvedValue([])
    vi.spyOn(apiClient.workflows, 'get').mockImplementation((id: string) =>
      Promise.resolve(id === summaryA.id ? detailFor(summaryA.id, summaryA.name) : detailFor(summaryB.id, summaryB.name)),
    )
  }

  it('renders the cascade alert and keeps the editor open when publishing disables automations', async () => {
    const user = setupUser()
    mockEditorEnvironment()
    const updateSpy = vi
      .spyOn(apiClient.workflows, 'update')
      .mockResolvedValue(cascadeWithDisabled(detailFor(summaryA.id, summaryA.name)))

    await renderApp({ path: '/app/workflows' })

    await user.click(await screen.findByLabelText(/edit alpha flow/i))
    await screen.findByTestId('mock-workflow-editor')

    await user.click(screen.getByTestId('mock-save-publish'))

    await waitFor(() => expect(updateSpy).toHaveBeenCalledTimes(1))
    expect(updateSpy.mock.calls[0][1]).toMatchObject({ autoPublish: true })

    const alert = await screen.findByTestId('cascade-validation-alert')
    expect(alert).toHaveTextContent(/Nightly Lights/)
    expect(alert).toHaveTextContent(/are on hold/)
    expect(screen.getByTestId('mock-workflow-editor')).toBeInTheDocument()
  })

  it('keeps loaded execution policies in the update request', async () => {
    const user = setupUser()
    mockEditorEnvironment()
    vi.spyOn(apiClient.workflows, 'get').mockResolvedValue({
      ...detailFor(summaryA.id, summaryA.name),
      executionTimeoutSeconds: 45,
      retryPolicyJson: '{"MaxAttempts":3}',
    })
    const updateSpy = vi.spyOn(apiClient.workflows, 'update').mockResolvedValue({
      workflow: detailFor(summaryA.id, summaryA.name),
      cascade: null,
      ...saveMembers('Published'),
    })

    await renderApp({ path: '/app/workflows' })
    await user.click(await screen.findByLabelText(/edit alpha flow/i))
    await user.click(await screen.findByTestId('mock-save-publish'))

    await waitFor(() => expect(updateSpy).toHaveBeenCalledTimes(1))
    expect(updateSpy.mock.calls[0][1]).toMatchObject({
      executionTimeoutSeconds: 45,
      retryPolicyJson: '{"MaxAttempts":3}',
    })
  })

  it('does not render the cascade alert on a clean publish, and leaves closing to the editor', async () => {
    const user = setupUser()
    mockEditorEnvironment()
    vi.spyOn(apiClient.workflows, 'update').mockResolvedValue({
      workflow: detailFor(summaryA.id, summaryA.name),
      cascade: null,
      ...saveMembers('Published'),
    })

    await renderApp({ path: '/app/workflows' })

    await user.click(await screen.findByLabelText(/edit alpha flow/i))
    await screen.findByTestId('mock-workflow-editor')

    await user.click(screen.getByTestId('mock-save-publish'))

    await waitFor(() => expect(apiClient.workflows.update).toHaveBeenCalledTimes(1))
    await waitFor(() => expect(screen.getByTestId('editor-workflow-id')).toHaveTextContent(summaryA.id))
    expect(screen.queryByTestId('cascade-validation-alert')).not.toBeInTheDocument()
    await setupUser().click(screen.getByTestId('mock-close'))
    expect(await screen.findByText('Alpha Flow')).toBeInTheDocument()
  })

  it('keeps the loaded folder in the update request', async () => {
    const user = setupUser()
    mockEditorEnvironment()
    const updateSpy = vi.spyOn(apiClient.workflows, 'update').mockResolvedValue({
      workflow: detailFor(summaryA.id, summaryA.name),
      cascade: null,
      ...saveMembers('Published'),
    })
    const getSpy = vi.spyOn(apiClient.workflows, 'get')
    getSpy.mockResolvedValue({
      ...detailFor(summaryA.id, summaryA.name),
      hostMetadata: { folderId: '22222222-2222-2222-2222-222222222222' },
    })

    await renderApp({ path: '/app/workflows' })
    await user.click(await screen.findByLabelText(/edit alpha flow/i))
    await user.click(await screen.findByTestId('mock-save-publish'))
    await waitFor(() => expect(updateSpy).toHaveBeenCalledTimes(1))
    expect(updateSpy.mock.calls[0][1].hostMetadata).toEqual({ folderId: '22222222-2222-2222-2222-222222222222' })
  })

  it('clears the folder in the update request when the editor saves without one', async () => {
    const user = setupUser()
    mockEditorEnvironment()
    const updateSpy = vi.spyOn(apiClient.workflows, 'update').mockResolvedValue({
      workflow: detailFor(summaryA.id, summaryA.name),
      cascade: null,
      ...saveMembers('Published'),
    })
    vi.spyOn(apiClient.workflows, 'get').mockResolvedValue({
      ...detailFor(summaryA.id, summaryA.name),
      hostMetadata: { folderId: '22222222-2222-2222-2222-222222222222' },
    })

    await renderApp({ path: '/app/workflows' })
    await user.click(await screen.findByLabelText(/edit alpha flow/i))
    await user.click(await screen.findByTestId('mock-save-without-folder'))
    await waitFor(() => expect(updateSpy).toHaveBeenCalledTimes(1))
    expect(updateSpy.mock.calls[0][1].hostMetadata).toBeNull()
  })

  it('opens the editor of the workflow a finding links to, and returns to the list on close', async () => {
    const user = setupUser()
    mockEditorEnvironment()

    await renderApp({ path: findingEditorRoute({ objectType: 'workflow', objectId: summaryB.id }) })

    await waitFor(() => expect(screen.getByTestId('editor-workflow-id')).toHaveTextContent(summaryB.id))
    await user.click(screen.getByTestId('mock-close'))
    expect(await screen.findByText('Alpha Flow')).toBeInTheDocument()
    expect(screen.queryByTestId('mock-workflow-editor')).not.toBeInTheDocument()
  })

  it('gives the open editor an address, which back leaves and forward opens again', async () => {
    const user = setupUser()
    mockEditorEnvironment()
    const { router } = await renderApp({ path: '/app/workflows' })

    await user.click(await screen.findByLabelText(/edit alpha flow/i))
    await waitFor(() => expect(screen.getByTestId('editor-workflow-id')).toHaveTextContent(summaryA.id))
    expect(router.state.location.search).toBe(`?edit=${summaryA.id}`)

    await act(() => router.navigate(-1))
    expect(await screen.findByText('Beta Flow')).toBeInTheDocument()
    expect(screen.queryByTestId('mock-workflow-editor')).not.toBeInTheDocument()

    await act(() => router.navigate(1))
    await waitFor(() => expect(screen.getByTestId('editor-workflow-id')).toHaveTextContent(summaryA.id))
  })

  it('takes the workflow out of the address when the editor closes', async () => {
    const user = setupUser()
    mockEditorEnvironment()
    const { router } = await renderApp({ path: '/app/workflows' })

    await user.click(await screen.findByLabelText(/edit alpha flow/i))
    await user.click(await screen.findByTestId('mock-close'))

    expect(await screen.findByText('Beta Flow')).toBeInTheDocument()
    expect(router.state.location.search).toBe('')
  })

  it('says that a workflow at an unknown address does not exist, above the list', async () => {
    const user = setupUser()
    mockEditorEnvironment()
    vi.spyOn(apiClient.workflows, 'get').mockRejectedValue(new ApiError('Not Found', 404))

    const { router } = await renderApp({ path: '/app/workflows?edit=cccccccc-cccc-cccc-cccc-cccccccccccc' })

    const notice = await screen.findByTestId('workflow-open-error', {}, { timeout: 4_000 })
    expect(notice).toHaveTextContent('This workflow does not exist')
    expect(await screen.findByText('Alpha Flow')).toBeInTheDocument()
    await user.click(within(notice).getByRole('button', { name: /close/i }))
    expect(screen.queryByTestId('workflow-open-error')).not.toBeInTheDocument()
    expect(router.state.location.search).toBe('')
  })

  it('says a workflow deleted while open no longer exists, once it is read again', async () => {
    mockEditorEnvironment()
    await renderApp({ path: `/app/workflows?edit=${summaryA.id}` })
    await waitFor(() => expect(screen.getByTestId('editor-workflow-id')).toHaveTextContent(summaryA.id))
    vi.spyOn(apiClient.workflows, 'get').mockRejectedValue(new ApiError('Not Found', 404))

    changesFrom()('Workflow')

    expect(await screen.findByTestId('workflow-open-error', {}, { timeout: 4_000 })).toHaveTextContent('This workflow does not exist')
    expect(screen.queryByTestId('mock-workflow-editor')).not.toBeInTheDocument()
  })

  it('says why a workflow could not be opened when the server fails', async () => {
    mockEditorEnvironment()
    vi.spyOn(apiClient.workflows, 'get').mockRejectedValue(new ApiError('The database is away.', 503))

    await renderApp({ path: `/app/workflows?edit=${summaryA.id}` })

    expect(await screen.findByTestId('workflow-open-error', {}, { timeout: 4_000 }))
      .toHaveTextContent('The workflow could not be opened: The database is away.')
  })

  it('does not carry one workflow\'s cascade alert into another workflow\'s editor', async () => {
    const user = setupUser()
    mockEditorEnvironment()
    vi.spyOn(apiClient.workflows, 'update').mockResolvedValue(cascadeWithDisabled(detailFor(summaryA.id, summaryA.name)))

    await renderApp({ path: '/app/workflows' })

    await user.click(await screen.findByLabelText(/edit alpha flow/i))
    await screen.findByTestId('mock-workflow-editor')
    await user.click(screen.getByTestId('mock-save-publish'))
    await screen.findByTestId('cascade-validation-alert')

    await user.click(screen.getByTestId('mock-close'))
    await screen.findByText('Beta Flow')

    await user.click(screen.getByLabelText(/edit beta flow/i))
    await waitFor(() => expect(screen.getByTestId('editor-workflow-id')).toHaveTextContent(summaryB.id))
    expect(screen.queryByTestId('cascade-validation-alert')).not.toBeInTheDocument()
  })

  it.each(['Published', 'Unchanged', 'DraftDoesNotCompile', 'DraftCompiles', 'DraftNotJudged', 'DraftUnchanged'] as const)(
    'keeps the editor open when the save answers %s',
    async (outcome) => {
      const user = setupUser()
      mockEditorEnvironment()
      const updateSpy = vi.spyOn(apiClient.workflows, 'update').mockResolvedValue({
        workflow: detailFor(summaryA.id, summaryA.name),
        cascade: null,
        ...saveMembers(outcome),
        diagnostics: outcome === 'DraftDoesNotCompile'
          ? [{ ruleId: 'cycle', message: 'A cycle.', nodeId: 'n1', portName: null, canvasPath: [], blockSource: null }]
          : [],
      })

      await renderApp({ path: '/app/workflows' })
      await user.click(await screen.findByLabelText(/edit alpha flow/i))
      await screen.findByTestId('mock-workflow-editor')
      await user.click(screen.getByTestId('mock-save-publish'))

      await waitFor(() => expect(updateSpy).toHaveBeenCalledTimes(1))
      await waitFor(() => expect(screen.getByTestId('editor-workflow-id')).toHaveTextContent(summaryA.id))
      expect(screen.getByTestId('mock-workflow-editor')).toBeInTheDocument()
    },
  )
})
