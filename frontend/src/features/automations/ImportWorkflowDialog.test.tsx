import { fireEvent, screen } from '@testing-library/react'
import { setupUser } from '../../test/userEvent'
import { afterEach, describe, expect, it, vi } from 'vitest'
import { apiClient } from '../../lib/api'
import { ApiError } from '../../lib/http'
import { queryClient } from '../../lib/queryClient'
import { render } from '../../test/render'
import { ImportWorkflowDialog } from './ImportWorkflowDialog'
import type { ImportedWorkflowPublication, WorkflowResponse } from '../../contracts/automationContracts'
import type { WorkflowSaveOutcome } from '../../contracts/generated/automations'

const WF_ID = '6b1a0000-0000-4000-8000-000000000001'

const stored: WorkflowResponse = {
  id: WF_ID,
  name: 'Porch lights',
  description: null,
  hostMetadata: null,
  definitionJson: '{"nodes":[],"edges":[]}',
  inputParametersJson: '[]',
  outputParametersJson: '[]',
  hasImportWarnings: false,
  revision: 3,
  importWarningsJson: null,
  createdByUserId: '11111111-0000-4000-8000-000000000001',
  createdAtUtc: '2026-09-28T10:00:00Z',
  updatedAtUtc: '2026-09-28T10:00:00Z',
  mode: 'Single',
  maxConcurrentRuns: 1,
  maxQueuedRuns: 10,
  overflowBehavior: 'Drop',
}

const aDrop = { canvasPath: '', nodeId: 'http-1', input: 'Headers', key: 'Authorization', edgeId: null, reason: 'masked' }

const exported = JSON.stringify({
  schemaVersion: '1',
  exportedAtUtc: '2026-09-28T10:00:00Z',
  name: 'Porch lights',
  definitionJson: '{"nodes":[],"edges":[]}',
})

afterEach(() => {
  vi.restoreAllMocks()
  queryClient.clear()
})

async function importPasted(onImported = vi.fn()) {
  vi.spyOn(apiClient.workflows, 'validateImport').mockResolvedValue({
    missingBlockTypeIds: [], deviceReferenceIds: [], roomReferenceIds: [], missingWorkflowIds: [],
  })
  const user = setupUser()
  render(<ImportWorkflowDialog open onClose={vi.fn()} onImported={onImported} folders={[]} />)
  fireEvent.change(screen.getByLabelText('Or paste JSON here'), { target: { value: exported } })
  await user.click(screen.getByRole('button', { name: 'Next' }))
  await user.click(await screen.findByRole('button', { name: 'Import' }))
  return { user, onImported }
}

describe('ImportWorkflowDialog reads the import answer', () => {
  it('opens the editor straight away on an import that published', async () => {
    vi.spyOn(apiClient.workflows, 'import').mockResolvedValue({
      workflow: stored, outcome: 'Published', versionId: 'cccccccc-0000-4000-8000-000000000001', versionNumber: 1,
      diagnostics: [], versionPublished: true, publishDeferred: false, droppedSecrets: [],
    })

    const { onImported } = await importPasted()

    await vi.waitFor(() => expect(onImported).toHaveBeenCalledWith(WF_ID))
    expect(screen.queryByTestId('import-result')).not.toBeInTheDocument()
  })

  it('shows an import that does not compile as a draft, with its diagnostics, before opening it', async () => {
    vi.spyOn(apiClient.workflows, 'import').mockResolvedValue({
      workflow: stored, outcome: 'DraftDoesNotCompile', versionId: 'cccccccc-0000-4000-8000-000000000001', versionNumber: 1,
      diagnostics: [{ ruleId: 'expression-out-of-scope', message: "Reads 'x'.", nodeId: 'n1', portName: null, canvasPath: [], blockSource: null }],
      versionPublished: false, publishDeferred: false, droppedSecrets: [],
    })

    const { user, onImported } = await importPasted()

    const result = await screen.findByTestId('import-result')
    expect(result).toHaveTextContent(/not published: it does not compile/)
    expect(result).toHaveTextContent("Reads 'x'.")
    expect(onImported).not.toHaveBeenCalled()
    await user.click(screen.getByRole('button', { name: 'Open in editor' }))
    expect(onImported).toHaveBeenCalledWith(WF_ID)
  })

  it('on a 503 shows the stored draft and offers no second import', async () => {
    const detail = `The save is stored as the draft of workflow '${WF_ID}', and publishing it could not be finished. Publish the draft again later.`
    const importSpy = vi.spyOn(apiClient.workflows, 'import').mockRejectedValue(new ApiError(detail, 503, undefined, {
      title: 'Service Unavailable', status: 503, detail, workflow: stored, outcome: 'PublishDeferred',
      versionId: 'cccccccc-0000-4000-8000-000000000001', versionNumber: 1, diagnostics: [],
      versionPublished: false, publishDeferred: true, droppedSecrets: [],
    }, 5))

    await importPasted()

    const result = await screen.findByTestId('import-result')
    expect(result).toHaveTextContent(detail)
    expect(result).toHaveTextContent(/publishing it could not be finished yet/)
    expect(screen.queryByRole('button', { name: 'Import' })).not.toBeInTheDocument()
    expect(importSpy).toHaveBeenCalledTimes(1)
  })

  it('keeps the dialog open over an import that published but left a secret out, and names it', async () => {
    vi.spyOn(apiClient.workflows, 'import').mockResolvedValue({
      workflow: stored, outcome: 'Published', versionId: 'cccccccc-0000-4000-8000-000000000001', versionNumber: 1,
      diagnostics: [], versionPublished: true, publishDeferred: false, droppedSecrets: [aDrop],
    })

    const { user, onImported } = await importPasted()

    const result = await screen.findByTestId('import-result')
    expect(result).toHaveTextContent("header 'Authorization' of input 'Headers' on block 'http-1'")
    expect(result).toHaveTextContent('the file held only a masked value (***)')
    expect(result).not.toHaveTextContent(/not every workflow was published/i)
    expect(onImported).not.toHaveBeenCalled()
    await user.click(screen.getByRole('button', { name: 'Open in editor' }))
    expect(onImported).toHaveBeenCalledWith(WF_ID)
  })

  it('calls an entry of a plugin block input an entry, not a header', async () => {
    vi.spyOn(apiClient.workflows, 'import').mockResolvedValue({
      workflow: stored, outcome: 'Published', versionId: 'cccccccc-0000-4000-8000-000000000001', versionNumber: 1,
      diagnostics: [], versionPublished: true, publishDeferred: false,
      droppedSecrets: [{ ...aDrop, input: 'Credentials', key: 'Token' }],
    })

    await importPasted()

    const result = await screen.findByTestId('import-result')
    expect(result).toHaveTextContent("entry 'Token' of input 'Credentials' on block 'http-1'")
    expect(result).not.toHaveTextContent(/header/i)
  })

  it('names the secrets left out of an import whose publish is owed (503)', async () => {
    const detail = 'The save is stored as the draft, and publishing it could not be finished.'
    vi.spyOn(apiClient.workflows, 'import').mockRejectedValue(new ApiError(detail, 503, undefined, {
      title: 'Service Unavailable', status: 503, detail, workflow: stored, outcome: 'PublishDeferred',
      versionId: 'cccccccc-0000-4000-8000-000000000001', versionNumber: 1, diagnostics: [],
      versionPublished: false, publishDeferred: true, droppedSecrets: [{ ...aDrop, edgeId: 'e7', reason: 'codec-missing' }],
    }, 5))

    await importPasted()

    const result = await screen.findByTestId('import-result')
    expect(result).toHaveTextContent("on the edge 'e7'")
    expect(result).toHaveTextContent('this installation has no secret protection configured')
  })
})

describe('ImportWorkflowDialog shows an import refusal', () => {
  it('names each site of a validate the import order refused', async () => {
    const detail = 'The workflow does not compile: 1 problem(s), the first is port-type-unregistered: DeviceCapability is not registered.'
    vi.spyOn(apiClient.workflows, 'validateImport').mockRejectedValue(new ApiError(detail, 400, undefined, {
      title: 'Bad Request', status: 400, detail,
      diagnostics: [{ ruleId: 'port-type-unregistered', message: 'DeviceCapability is not registered.', nodeId: null, portName: 'lamp', canvasPath: [], blockSource: null }],
    }))
    const user = setupUser()
    render(<ImportWorkflowDialog open onClose={vi.fn()} onImported={vi.fn()} folders={[]} />)
    fireEvent.change(screen.getByLabelText('Or paste JSON here'), { target: { value: exported } })
    await user.click(screen.getByRole('button', { name: 'Next' }))

    const alert = await screen.findByRole('alert')
    expect(alert).toHaveTextContent(detail)
    expect(alert).toHaveTextContent('DeviceCapability is not registered.')
    expect(screen.queryByRole('button', { name: 'Import' })).not.toBeInTheDocument()
  })
})

describe('ImportWorkflowDialog reads a bundle import answer entry by entry', () => {
  const SECOND_ID = '6b1a0000-0000-4000-8000-000000000002'
  const entry = (workflowId: string, outcome: WorkflowSaveOutcome): ImportedWorkflowPublication => ({
    workflowId,
    workflowName: null,
    droppedSecrets: [],
    outcome,
    versionId: 'cccccccc-0000-4000-8000-000000000001',
    versionNumber: 1,
    diagnostics: outcome === 'DraftDoesNotCompile'
      ? [{ ruleId: 'cycle', message: 'A cycle.', nodeId: 'n1', portName: null, canvasPath: [], blockSource: null }]
      : [],
    versionPublished: outcome === 'Published',
    publishDeferred: outcome === 'PublishDeferred',
  })

  async function importBundle(entries: ImportedWorkflowPublication[], onImported = vi.fn()) {
    vi.spyOn(apiClient.workflows, 'validateBundle').mockResolvedValue({
      missingBlockTypeIds: [], missingSceneIds: [], workflowValidations: {}, deviceReferenceIds: [], roomReferenceIds: [],
    })
    vi.spyOn(apiClient.workflows, 'importBundle').mockResolvedValue({
      workflowIds: entries.map((e) => e.workflowId), sceneIds: [], workflows: entries,
    })
    const user = setupUser()
    render(<ImportWorkflowDialog open onClose={vi.fn()} onImported={onImported} folders={[]} />)
    const input = document.body.querySelector<HTMLInputElement>('input[type="file"]')
    if (input === null) throw new Error('The dialog has no file input.')
    await user.upload(input, new File(['zip'], 'bundle.zip', { type: 'application/zip' }))
    await user.click(screen.getByRole('button', { name: 'Next' }))
    await user.click(await screen.findByRole('button', { name: 'Import bundle' }))
    return { user, onImported }
  }

  it('shows the result when one entry of several did not publish', async () => {
    const { onImported } = await importBundle([entry(WF_ID, 'Published'), entry(SECOND_ID, 'DraftDoesNotCompile')])

    const result = await screen.findByTestId('import-result')
    expect(result).toHaveTextContent('A cycle.')
    expect(onImported).not.toHaveBeenCalled()
  })

  it('titles each entry by its workflow name and lists the secrets left out where they were', async () => {
    const { onImported } = await importBundle([
      { ...entry(WF_ID, 'Published'), workflowName: 'Porch light', droppedSecrets: [{ ...aDrop, canvasPath: 'n3/Then', reason: 'foreign-protected' }] },
      entry(SECOND_ID, 'Published'),
    ])

    const result = await screen.findByTestId('import-result')
    expect(result).toHaveTextContent('Porch light')
    expect(result).toHaveTextContent('in a nested canvas')
    expect(result).toHaveTextContent('it was protected for another workflow and cannot be carried over')
    expect(result).toHaveTextContent(`Workflow ${SECOND_ID}`)
    expect(screen.getAllByTestId('dropped-secrets')).toHaveLength(1)
    expect(result).toHaveTextContent('Imported and published.')
    expect(onImported).not.toHaveBeenCalled()
  })

  it('opens the first workflow straight away when every entry published', async () => {
    const { onImported } = await importBundle([entry(WF_ID, 'Published'), entry(SECOND_ID, 'Published')])

    await vi.waitFor(() => expect(onImported).toHaveBeenCalledWith(WF_ID))
    expect(screen.queryByTestId('import-result')).not.toBeInTheDocument()
  })
})
