import { screen, waitFor, within } from '@testing-library/react'
import { afterEach, describe, expect, it, vi } from 'vitest'
import { apiClient } from '../../lib/api'
import { queryClient } from '../../lib/queryClient'
import { useAuthStore } from '../auth/authStore'
import { automationFoldersFixture, buildUser, triggerTypesFixture, workflowsFixture } from '../../test/fixtures'
import { render } from '../../test/render'
import type { AutomationResponse } from '../../contracts/automationContracts'
import { AutomationForm } from './AutomationForm'

const FIRST_TRIGGER = '77777777-7777-4777-8777-777777777771'
const SECOND_TRIGGER = '77777777-7777-4777-8777-777777777772'
const REMOVED_DEVICE = '22222222-2222-4222-8222-222222222222'
const REMOVED_HELPER = '33333333-3333-4333-8333-333333333333'

function trigger(id: string) {
  return { id, triggerTypeId: 'Cron', triggerDisplayName: 'Schedule', configurationJson: '{}', isEnabled: true, createdAtUtc: '2026-06-09T00:00:00Z' }
}

function automation(missingReferences: unknown[], inputParametersJson: string | null = null): AutomationResponse {
  return {
    id: '88888888-8888-4888-8888-888888888888',
    name: 'Hall lights',
    description: null,
    folderId: null,
    workflowId: workflowsFixture[0].id,
    workflowName: workflowsFixture[0].name,
    isEnabled: true,
    isSwitchedOn: true,
    holds: [],
    isDebugMode: false,
    createdByUserId: buildUser().id,
    createdAtUtc: '2026-06-09T00:00:00Z',
    updatedAtUtc: '2026-06-09T00:00:00Z',
    inputParametersJson,
    triggers: [trigger(FIRST_TRIGGER), trigger(SECOND_TRIGGER)],
    missingReferences,
  } as unknown as AutomationResponse
}

function renderForm(missingReferences: unknown[], inputParametersJson: string | null = null) {
  vi.spyOn(apiClient.workflows, 'list').mockResolvedValue([{ ...workflowsFixture[0], hasInputParameters: true }, ...workflowsFixture.slice(1)])
  vi.spyOn(apiClient.workflows, 'get').mockResolvedValue({
    ...workflowsFixture[0],
    inputParametersJson: JSON.stringify([{ name: 'hallLight', displayName: 'Hall light', type: 'Device', isRequired: false }]),
  } as never)
  vi.spyOn(apiClient.automationFolders, 'list').mockResolvedValue(automationFoldersFixture)
  vi.spyOn(apiClient.triggerTypes, 'list').mockResolvedValue(triggerTypesFixture)
  useAuthStore.setState({ status: 'authenticated', user: buildUser() })
  render(<AutomationForm existingAutomation={automation(missingReferences, inputParametersJson)} isPending={false} onCancel={() => {}} onSubmit={vi.fn()} />)
}

afterEach(() => {
  vi.restoreAllMocks()
  queryClient.clear()
})

describe('AutomationForm — references to removed devices', () => {
  it('lists each missing reference by its place', async () => {
    renderForm([
      { location: `trigger:${SECOND_TRIGGER}`, kind: 'device', targetId: REMOVED_DEVICE },
      { location: 'input:hallLight', kind: 'device', targetId: REMOVED_DEVICE },
      { location: 'workflow:node:a1', kind: 'helper', targetId: REMOVED_HELPER },
    ])

    const list = await screen.findByTestId('automation-missing-references')
    expect(list).toHaveTextContent('Refers to 1 removed device and 1 removed helper')
    expect(list).toHaveTextContent('Trigger 2: removed device')
    expect(await within(list).findByText('Input “Hall light”: removed device')).toBeInTheDocument()
    expect(list).toHaveTextContent('Workflow block “a1”: removed helper')
    expect(within(list).getByRole('link', { name: 'edit the workflow' }))
      .toHaveAttribute('href', `/app/workflows?edit=${workflowsFixture[0].id}`)
  })

  it('labels the bound input as a removed device rather than an unknown id', async () => {
    renderForm(
      [{ location: 'input:hallLight', kind: 'device', targetId: REMOVED_DEVICE }],
      JSON.stringify({ hallLight: REMOVED_DEVICE }),
    )

    const picker = await screen.findByRole('combobox', { name: 'Hall light' })
    await waitFor(() => expect(picker).toHaveTextContent('Removed device'))
    expect(picker).not.toHaveTextContent(REMOVED_DEVICE)
  })

  it('names the called workflow a reference is missing in and links to it', async () => {
    renderForm([
      { location: 'workflow:node:a1', kind: 'scene', targetId: REMOVED_HELPER, calledWorkflowId: workflowsFixture[1].id, calledWorkflowName: 'Leaving' },
    ])

    const list = await screen.findByTestId('automation-missing-references')

    expect(list).toHaveTextContent('Block “a1” of the called workflow “Leaving”: removed scene')
    expect(within(list).getByRole('link', { name: 'Edit Leaving' })).toHaveAttribute('href', expect.stringContaining(workflowsFixture[1].id))
    expect(within(list).queryByRole('link', { name: 'edit the workflow' })).not.toBeInTheDocument()
    expect(list).toHaveTextContent('A run that needs one fails. Edit the called workflow.')
    expect(list).not.toHaveTextContent('Point the trigger or input')
  })

  it('gives the advice for both when a reference is missing here and in a called workflow', async () => {
    renderForm([
      { location: `trigger:${FIRST_TRIGGER}`, kind: 'device', targetId: REMOVED_DEVICE },
      { location: 'workflow:node:a1', kind: 'scene', targetId: REMOVED_HELPER, calledWorkflowId: workflowsFixture[1].id, calledWorkflowName: 'Leaving' },
    ])

    const list = await screen.findByTestId('automation-missing-references')

    expect(list).toHaveTextContent('Point the trigger or input at something that exists, or edit the called workflow.')
  })

  it('shows nothing when every reference resolves', async () => {
    renderForm([])

    await waitFor(() => expect(screen.getByTestId('automation-form')).toBeInTheDocument())
    expect(screen.queryByTestId('automation-missing-references')).not.toBeInTheDocument()
  })
})
