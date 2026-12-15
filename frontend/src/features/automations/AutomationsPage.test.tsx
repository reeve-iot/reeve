import { act, screen, waitFor, within } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
import { http, HttpResponse } from 'msw'
import { afterEach, beforeAll, beforeEach, describe, expect, it, vi } from 'vitest'
import { apiClient } from '../../lib/api'
import { queryClient } from '../../lib/queryClient'
import { queryKeys } from '../../lib/queryKeys'
import {
  automationFoldersFixture,
  automationsFixture,
  testIds,
  triggerTypesFixture,
  workflowsFixture,
} from '../../test/fixtures'
import { renderApp, warmUpRoute } from '../../test/render'
import { server } from '../../test/server'
import { flushPending } from '../../test/settle'
import { relayDeviceModelFindingsChanged } from '../../lib/deviceFindingsEvents'
import { findingEditorRoute } from '../alerts/findingLinks'
import { resetViewModeStore, useViewModeStore } from '../viewMode/viewModeStore'

function seedAdvanced() {
  useViewModeStore.setState({ mode: 'advanced' })
  queryClient.clear()
  server.use(
    http.get('/api/users/me/preferences', () =>
      HttpResponse.json({ favoriteDeviceIds: [], customProperties: { viewMode: 'advanced' } }),
    ),
  )
}

beforeEach(() => {
  seedAdvanced()
})

afterEach(() => {
  vi.restoreAllMocks()
  resetViewModeStore()
})

describe('AutomationsPage', () => {
  beforeAll(async () => {
    seedAdvanced()
    vi.spyOn(apiClient.automations, 'list').mockResolvedValue(automationsFixture)
    vi.spyOn(apiClient.automationFolders, 'list').mockResolvedValue([])
    await warmUpRoute({ path: '/app/automations' }, (wait) => screen.findByText('Test Automation', {}, wait))
    vi.restoreAllMocks()
  })

  it('lists automations and shows their status', async () => {
    vi.spyOn(apiClient.automations, 'list').mockResolvedValue(automationsFixture)
    vi.spyOn(apiClient.automationFolders, 'list').mockResolvedValue([])

    await renderApp({ path: '/app/automations' })

    expect(await screen.findByText('Test Automation')).toBeInTheDocument()
    expect(screen.getByText(/Workflow Test Workflow/)).toBeInTheDocument()
    expect(screen.getByText('1 trigger')).toBeInTheDocument()

    const toggle = screen.getByRole('switch', { name: /enabled/i })
    expect(toggle).toBeChecked()
  })

  it('names the workflow only when it differs from the automation, and omits an empty description', async () => {
    vi.spyOn(apiClient.automations, 'list').mockResolvedValue([
      { ...automationsFixture[0], workflowName: automationsFixture[0].name, description: '' },
    ])
    vi.spyOn(apiClient.automationFolders, 'list').mockResolvedValue([])

    await renderApp({ path: '/app/automations' })

    await screen.findByText('Test Automation')
    expect(screen.queryByText(/^Workflow /)).not.toBeInTheDocument()
    expect(screen.queryByText('No description provided.')).not.toBeInTheDocument()
  })

  it('shows empty state when no automations exist', async () => {
    vi.spyOn(apiClient.automations, 'list').mockResolvedValue([])
    vi.spyOn(apiClient.automationFolders, 'list').mockResolvedValue([])

    await renderApp({ path: '/app/automations' })

    expect(await screen.findByText(/no automations found/i)).toBeInTheDocument()
  })

  it('shows restricted message when user lacks automations.manage permission', async () => {
    vi.spyOn(apiClient.automations, 'list').mockResolvedValue([])
    vi.spyOn(apiClient.automationFolders, 'list').mockResolvedValue([])

    await renderApp({
      path: '/app/automations',
      user: {
        id: 'user-1',
        userName: 'user',
        displayName: 'User',
        email: null,
        mustChangePassword: false,
        roles: [],
        permissions: ['audit.view'],
      },
    })

    expect(await screen.findByText(/automation management is restricted/i)).toBeInTheDocument()
  })

  it('renders New automation button', async () => {
    vi.spyOn(apiClient.automations, 'list').mockResolvedValue([])
    vi.spyOn(apiClient.automationFolders, 'list').mockResolvedValue([])

    await renderApp({ path: '/app/automations' })

    expect(await screen.findByRole('button', { name: /new automation/i })).toBeInTheDocument()
  })

  it('shows automation form when New automation is clicked', async () => {
    vi.spyOn(apiClient.automations, 'list').mockResolvedValue([])
    vi.spyOn(apiClient.automationFolders, 'list').mockResolvedValue([])
    vi.spyOn(apiClient.workflows, 'list').mockResolvedValue([])
    vi.spyOn(apiClient.triggerTypes, 'list').mockResolvedValue([])

    await renderApp({ path: '/app/automations' })

    const btn = await screen.findByRole('button', { name: /new automation/i })
    await userEvent.click(btn)

    expect(screen.getByText('New automation')).toBeInTheDocument()
  })

  it('offers the form as Advanced (form), not as a canvas, and opens it', async () => {
    vi.spyOn(apiClient.automations, 'list').mockResolvedValue([])
    vi.spyOn(apiClient.automationFolders, 'list').mockResolvedValue([])
    vi.spyOn(apiClient.workflows, 'list').mockResolvedValue(workflowsFixture)
    vi.spyOn(apiClient.triggerTypes, 'list').mockResolvedValue(triggerTypesFixture)

    await renderApp({ path: '/app/automations' })

    await userEvent.click(await screen.findByRole('button', { name: /new automation/i }))
    expect(screen.queryByRole('menuitem', { name: /\(canvas\)/i })).not.toBeInTheDocument()
    await userEvent.click(screen.getByRole('menuitem', { name: /^Advanced \(form\)/ }))

    expect(await screen.findByRole('button', { name: /create automation/i })).toBeInTheDocument()
    expect(screen.getByText(/^Workflow/, { selector: 'label' })).toBeInTheDocument()
  })

  it('says the automation was created once the form saves it', async () => {
    vi.spyOn(apiClient.automations, 'list').mockResolvedValue([])
    vi.spyOn(apiClient.automationFolders, 'list').mockResolvedValue([])
    vi.spyOn(apiClient.workflows, 'list').mockResolvedValue(workflowsFixture)
    vi.spyOn(apiClient.triggerTypes, 'list').mockResolvedValue(triggerTypesFixture)
    const createSpy = vi.spyOn(apiClient.automations, 'create').mockImplementation(async (payload) => ({
      ...automationsFixture[0],
      name: payload.name,
    }) as never)

    await renderApp({ path: '/app/automations' })

    await userEvent.click(await screen.findByRole('button', { name: /new automation/i }))
    await userEvent.click(screen.getByRole('menuitem', { name: /^Advanced \(form\)/ }))
    await userEvent.type(await screen.findByRole('textbox', { name: /^name/i }), 'Hall light at dusk')
    const workflowField = screen.getByText(/^Workflow/, { selector: 'label' }).parentElement!
    await userEvent.click(within(workflowField).getByRole('combobox'))
    await userEvent.click(await screen.findByRole('option', { name: 'Test Workflow' }))
    await userEvent.click(screen.getByRole('button', { name: /create automation/i }))

    await vi.waitFor(() => expect(createSpy).toHaveBeenCalled())
    expect(await screen.findByText('Automation "Hall light at dusk" created.')).toBeInTheDocument()
  })

  it('shows delete confirmation when delete button clicked', async () => {
    vi.spyOn(apiClient.automations, 'list').mockResolvedValue(automationsFixture)
    vi.spyOn(apiClient.automationFolders, 'list').mockResolvedValue([])

    await renderApp({ path: '/app/automations' })

    await screen.findByText('Test Automation')
    const deleteBtn = screen.getByTitle(/delete automation/i)
    await userEvent.click(deleteBtn)

    expect(screen.getByText(/permanently delete this automation/i)).toBeInTheDocument()
  })

  it('cancels delete confirmation', async () => {
    vi.spyOn(apiClient.automations, 'list').mockResolvedValue(automationsFixture)
    vi.spyOn(apiClient.automationFolders, 'list').mockResolvedValue([])

    await renderApp({ path: '/app/automations' })

    await screen.findByText('Test Automation')
    const deleteBtn = screen.getByTitle(/delete automation/i)
    await userEvent.click(deleteBtn)

    expect(screen.getByText(/permanently delete this automation/i)).toBeInTheDocument()
    const cancelBtn = screen.getByRole('button', { name: /cancel/i })
    await userEvent.click(cancelBtn)

    expect(screen.queryByText(/permanently delete this automation/i)).not.toBeInTheDocument()
  })

  it('does not carry a failed delete error over to another automation confirmation', async () => {
    const second = { ...automationsFixture[0], id: '99999999-9999-4999-8999-999999999999', name: 'Second Automation' }
    vi.spyOn(apiClient.automations, 'list').mockResolvedValue([automationsFixture[0], second])
    vi.spyOn(apiClient.automationFolders, 'list').mockResolvedValue([])
    vi.spyOn(apiClient.automations, 'delete').mockRejectedValue(new Error('Delete refused by the server'))

    await renderApp({ path: '/app/automations' })

    await screen.findByText('Test Automation')
    const deleteButtons = screen.getAllByTitle(/delete automation/i)
    await userEvent.click(deleteButtons[0])
    await userEvent.click(screen.getByRole('button', { name: /confirm delete/i }))
    const firstConfirmation = screen.getByText(/permanently delete this automation/i).parentElement!
    expect(await within(firstConfirmation).findByText('Delete refused by the server')).toBeInTheDocument()

    await userEvent.click(screen.getAllByTitle(/delete automation/i)[1])

    const secondConfirmation = screen.getByText(/permanently delete this automation/i).parentElement!
    expect(within(secondConfirmation).getByRole('button', { name: /confirm delete/i })).toBeInTheDocument()
    expect(within(secondConfirmation).queryByText('Delete refused by the server')).not.toBeInTheDocument()
  })

  it('shows history view when history button clicked', async () => {
    vi.spyOn(apiClient.automations, 'list').mockResolvedValue(automationsFixture)
    vi.spyOn(apiClient.automationFolders, 'list').mockResolvedValue([])
    vi.spyOn(apiClient.automations, 'getExecutions').mockResolvedValue([])

    await renderApp({ path: '/app/automations' })

    await screen.findByText('Test Automation')
    const historyBtn = screen.getByTitle(/execution history/i)
    await userEvent.click(historyBtn)

    expect(await screen.findByText(/history: test automation/i)).toBeInTheDocument()
  })

  it('shows description when available', async () => {
    vi.spyOn(apiClient.automations, 'list').mockResolvedValue(automationsFixture)
    vi.spyOn(apiClient.automationFolders, 'list').mockResolvedValue([])

    await renderApp({ path: '/app/automations' })

    expect(await screen.findByText('A test automation')).toBeInTheDocument()
  })

  it('shows debug mode icon when automation is in debug mode', async () => {
    vi.spyOn(apiClient.automations, 'list').mockResolvedValue([
      { ...automationsFixture[0], isDebugMode: true },
    ])
    vi.spyOn(apiClient.automationFolders, 'list').mockResolvedValue([])

    await renderApp({ path: '/app/automations' })

    await screen.findByText('Test Automation')
    expect(screen.getByTitle(/debug mode on/i)).toBeInTheDocument()
  })

  it('warns when a trigger references a device that no longer exists', async () => {
    vi.spyOn(apiClient.automations, 'list').mockResolvedValue([
      { ...automationsFixture[0], triggerCount: 1, brokenTriggerCount: 1 },
    ])
    vi.spyOn(apiClient.automationFolders, 'list').mockResolvedValue([])

    await renderApp({ path: '/app/automations' })

    await screen.findByText('Test Automation')
    expect(await screen.findByTestId('automation-broken-trigger-warning'))
      .toHaveTextContent(/cannot run.*removed device or helper/i)
    expect(screen.getByText('References a removed device or helper')).toBeInTheDocument()
  })

  it('warns when only an input or workflow block names a removed device', async () => {
    vi.spyOn(apiClient.automations, 'list').mockResolvedValue([
      { ...automationsFixture[0], triggerCount: 1, brokenTriggerCount: 0, missingReferenceCount: 3, missingInputCount: 1, missingBlockCount: 2 },
    ])
    vi.spyOn(apiClient.automationFolders, 'list').mockResolvedValue([])

    await renderApp({ path: '/app/automations' })

    const warning = await screen.findByTestId('automation-broken-trigger-warning')
    expect(warning).toHaveTextContent(/1 input and 2 workflow blocks name a removed device or helper; runs that need them fail/)
    expect(warning).not.toHaveTextContent(/cannot run/)
    expect(screen.getByText('References a removed device or helper')).toBeInTheDocument()
  })

  it('says so on the card when every trigger has to hold', async () => {
    vi.spyOn(apiClient.automations, 'list').mockResolvedValue([
      { ...automationsFixture[0], triggerCount: 2, triggerMatchMode: 'All' },
    ])
    vi.spyOn(apiClient.automationFolders, 'list').mockResolvedValue([])

    await renderApp({ path: '/app/automations' })

    await screen.findByText('Test Automation')
    expect(await screen.findByText('2 triggers — all must hold')).toBeInTheDocument()
  })

  it('shows a bare count for an any-match automation', async () => {
    vi.spyOn(apiClient.automations, 'list').mockResolvedValue([
      { ...automationsFixture[0], triggerCount: 2, triggerMatchMode: 'Any' },
    ])
    vi.spyOn(apiClient.automationFolders, 'list').mockResolvedValue([])

    await renderApp({ path: '/app/automations' })

    await screen.findByText('Test Automation')
    expect(screen.queryByText(/all must hold/)).not.toBeInTheDocument()
  })

  it('does not warn when every trigger resolves', async () => {
    vi.spyOn(apiClient.automations, 'list').mockResolvedValue(automationsFixture)
    vi.spyOn(apiClient.automationFolders, 'list').mockResolvedValue([])

    await renderApp({ path: '/app/automations' })

    await screen.findByText('Test Automation')
    expect(screen.queryByTestId('automation-broken-trigger-warning')).not.toBeInTheDocument()
  })

  it('filters execution history by errors when "Errors only" is toggled', async () => {
    vi.spyOn(apiClient.automations, 'list').mockResolvedValue(automationsFixture)
    vi.spyOn(apiClient.automationFolders, 'list').mockResolvedValue([])
    const emptyPaged = { items: [], totalCount: 0, skip: 0, take: 50 }
    const getExecutionsSpy = vi
      .spyOn(apiClient.automations, 'getExecutions')
      .mockResolvedValue(emptyPaged as never)

    await renderApp({ path: '/app/automations' })

    await screen.findByText('Test Automation')
    const historyBtn = screen.getByTitle(/execution history/i)
    await userEvent.click(historyBtn)

    expect(await screen.findByText(/history: test automation/i)).toBeInTheDocument()

    expect(getExecutionsSpy).toHaveBeenCalledWith(
      automationsFixture[0].id,
      undefined,
      undefined,
      0,
      50,
    )

    const errorToggle = await screen.findByLabelText(/errors only/i)
    await userEvent.click(errorToggle)

    expect(getExecutionsSpy).toHaveBeenCalledWith(
      automationsFixture[0].id,
      true,
      undefined,
      0,
      50,
    )
  })

  it('sends the trigger list with an automation update', async () => {
    vi.spyOn(apiClient.automations, 'list').mockResolvedValue(automationsFixture)
    vi.spyOn(apiClient.automationFolders, 'list').mockResolvedValue(automationFoldersFixture)
    vi.spyOn(apiClient.workflows, 'list').mockResolvedValue(workflowsFixture)
    vi.spyOn(apiClient.triggerTypes, 'list').mockResolvedValue(triggerTypesFixture)
    vi.spyOn(apiClient.devices, 'getTypedDevices').mockResolvedValue([])

    const triggerId = '77777777-7777-4777-8777-777777777777'
    const configurationJson = JSON.stringify({
      deviceId: '99999999-9999-4999-8999-999999999999',
      canonicalCapabilityKey: 'sensor.motionDetected',
      toValue: 'true',
    })
    const summary = automationsFixture[0]
    vi.spyOn(apiClient.automations, 'get').mockResolvedValue({
      ...summary,
      inputParametersJson: null,
      createdByUserId: testIds.adminUser,
      createdAtUtc: '2026-04-09T10:00:00Z',
      triggers: [
        {
          id: triggerId,
          triggerTypeId: 'StateChange',
          triggerDisplayName: 'State Change',
          configurationJson,
          isEnabled: true,
          createdAtUtc: '2026-04-09T10:00:00Z',
        },
      ],
    } as never)
    const updateSpy = vi.spyOn(apiClient.automations, 'update').mockResolvedValue({ ...summary } as never)

    await renderApp({ path: '/app/automations' })

    await screen.findByText('Test Automation')
    await userEvent.click(screen.getByTestId('automation-edit-button'))
    await userEvent.click(await screen.findByRole('button', { name: /update automation/i }))

    await vi.waitFor(() => expect(updateSpy).toHaveBeenCalled())

    const [updatedId, payload] = updateSpy.mock.calls[0]
    expect(updatedId).toBe(summary.id)
    expect(payload.triggers).toHaveLength(1)
    expect(payload.triggers![0]).toMatchObject({ id: triggerId, triggerTypeId: 'StateChange' })
    expect(JSON.parse(payload.triggers![0].configurationJson)).toEqual(JSON.parse(configurationJson))
    expect(await screen.findByText(`Automation "${summary.name}" saved.`)).toBeInTheDocument()
  })

  describe('device-model findings', () => {
    const deviceId = '99999999-9999-4999-8999-999999999999'
    const finding = {
      id: '12121212-1212-4121-8121-121212121212', deviceId, objectType: 'automation', objectId: testIds.testAutomation,
      reference: 'trigger:1', code: 'device.channel.missing', message: 'Channel 2 no longer exists', severity: 'Error',
      modelEventId: null, createdAtUtc: '2026-04-09T10:00:00Z', clearedAtUtc: null,
    }

    it('drops the findings badge when a push finds the automation clean, while it stays disabled with its reason', async () => {
      const blocked = { ...automationsFixture[0], isEnabled: false, modelFindingCount: 2, modelWarningCount: 1, modelDisabled: true, disabledReason: 'device model' }
      let findingsCleared = false
      const cleared = { ...blocked, modelFindingCount: 0, modelWarningCount: 0, modelDisabled: false }
      vi.spyOn(apiClient.automations, 'list').mockImplementation(async () => [findingsCleared ? cleared : blocked])
      vi.spyOn(apiClient.automationFolders, 'list').mockResolvedValue([])

      await renderApp({ path: '/app/automations' })

      expect(await screen.findByText('Device model: 2 errors, 1 warning')).toBeInTheDocument()
      expect(screen.getByText('Disabled because a device it uses changed')).toBeInTheDocument()

      findingsCleared = true
      act(() => relayDeviceModelFindingsChanged({ deviceId, objects: [{ objectType: 'automation', objectId: testIds.testAutomation }] }))

      await waitFor(() => expect(screen.queryByTestId('model-finding-badge')).not.toBeInTheDocument())
      expect(screen.getByText('Disabled because a device it uses changed')).toBeInTheDocument()
    })

    const states = [
      { name: 'enabled', isEnabled: true, modelDisabled: false, disabledReason: null, says: null },
      { name: 'operator-disabled', isEnabled: false, modelDisabled: false, disabledReason: null, says: null },
      { name: 'operator-disabled and model-blocked', isEnabled: false, modelDisabled: true, disabledReason: null, says: 'Disabled, and blocked because a device it uses changed' },
      { name: 'model-disabled by a device change', isEnabled: false, modelDisabled: true, disabledReason: 'device model', says: 'Disabled because a device it uses changed' },
      { name: 'disabled by a workflow-inputs change', isEnabled: false, modelDisabled: false, disabledReason: 'workflow inputs changed', says: "Disabled because its workflow's inputs changed" },
      { name: 'stopped because a device it uses was removed', isEnabled: false, modelDisabled: false, disabledReason: 'device removed', says: 'Disabled because a device it uses was removed' },
      { name: 'disabled with an unknown reason', isEnabled: false, modelDisabled: false, disabledReason: 'some stored value', says: 'Disabled because something it depends on changed' },
    ]

    it.each(states)('the list says the same as the edit form for an automation that is $name', async (state) => {
      const summary = { ...automationsFixture[0], isEnabled: state.isEnabled, modelDisabled: state.modelDisabled, disabledReason: state.disabledReason }
      vi.spyOn(apiClient.automations, 'list').mockResolvedValue([summary])
      vi.spyOn(apiClient.automationFolders, 'list').mockResolvedValue(automationFoldersFixture)
      vi.spyOn(apiClient.workflows, 'list').mockResolvedValue(workflowsFixture)
      vi.spyOn(apiClient.triggerTypes, 'list').mockResolvedValue(triggerTypesFixture)
      vi.spyOn(apiClient.devices, 'getTypedDevices').mockResolvedValue([])
      vi.spyOn(apiClient.automations, 'get').mockResolvedValue({
        ...summary, modelFindingCount: 0, modelWarningCount: 0, repairable: false, inputParametersJson: null,
        createdByUserId: testIds.adminUser, createdAtUtc: '2026-04-09T10:00:00Z', triggers: [],
      } as never)
      await renderApp({ path: '/app/automations' })
      const card = await screen.findByTestId('automation-card')
      const raw = /device model$|workflow inputs changed|device removed$|some stored value/

      if (state.says === null) expect(within(card).queryByText(/^Disabled[ ,]/)).not.toBeInTheDocument()
      else expect(within(card).getByText(state.says)).toBeInTheDocument()
      expect(within(card).queryByText(raw)).not.toBeInTheDocument()

      await userEvent.click(screen.getByTestId('automation-edit-button'))
      await screen.findByTestId('automation-form')
      if (state.says === null) expect(screen.queryByTestId('automation-model-findings')).not.toBeInTheDocument()
      else {
        const section = await screen.findByTestId('automation-model-findings')
        expect(within(section).getByText(`${state.says}.`)).toBeInTheDocument()
        expect(within(section).queryByText(raw)).not.toBeInTheDocument()
      }
    })

    it('badges an automation that carries only warnings, without calling it blocked', async () => {
      vi.spyOn(apiClient.automations, 'list').mockResolvedValue([{ ...automationsFixture[0], modelWarningCount: 2 }])
      vi.spyOn(apiClient.automationFolders, 'list').mockResolvedValue([])

      await renderApp({ path: '/app/automations' })

      expect(await screen.findByText('Device model: 2 warnings')).toBeInTheDocument()
      expect(screen.queryByText('Disabled because a device it uses changed')).not.toBeInTheDocument()
    })

    it('refetches the list but leaves cached execution history alone when a finding push arrives', async () => {
      const list = vi.spyOn(apiClient.automations, 'list').mockResolvedValue(automationsFixture)
      vi.spyOn(apiClient.automationFolders, 'list').mockResolvedValue([])
      await renderApp({ path: '/app/automations' })
      await screen.findByText('Test Automation')
      const history = [...queryKeys.automationExecutions(testIds.testAutomation), 'page-0']
      queryClient.setQueryData(history, { items: [] })
      const before = list.mock.calls.length

      act(() => relayDeviceModelFindingsChanged({ deviceId, objects: [{ objectType: 'automation', objectId: testIds.testAutomation }] }))

      await waitFor(() => expect(list.mock.calls.length).toBeGreaterThan(before))
      expect(queryClient.getQueryState(history)?.isInvalidated).toBe(false)
    })

    it('ignores a push about a scene', async () => {
      const list = vi.spyOn(apiClient.automations, 'list').mockResolvedValue(automationsFixture)
      vi.spyOn(apiClient.automationFolders, 'list').mockResolvedValue([])
      await renderApp({ path: '/app/automations' })
      await screen.findByText('Test Automation')
      const before = list.mock.calls.length

      act(() => relayDeviceModelFindingsChanged({ deviceId, objects: [{ objectType: 'scene', objectId: testIds.testAutomation }] }))
      await flushPending()

      expect(list.mock.calls).toHaveLength(before)
    })

    it('shows no badge for an automation without findings', async () => {
      vi.spyOn(apiClient.automations, 'list').mockResolvedValue(automationsFixture)
      vi.spyOn(apiClient.automationFolders, 'list').mockResolvedValue([])

      await renderApp({ path: '/app/automations' })

      await screen.findByText('Test Automation')
      expect(screen.queryByTestId('model-finding-badge')).not.toBeInTheDocument()
    })

    async function openEditForm(detail: Record<string, unknown>) {
      const summary = automationsFixture[0]
      vi.spyOn(apiClient.automations, 'list').mockResolvedValue([{ ...summary, isEnabled: false }])
      vi.spyOn(apiClient.automationFolders, 'list').mockResolvedValue(automationFoldersFixture)
      vi.spyOn(apiClient.workflows, 'list').mockResolvedValue(workflowsFixture)
      vi.spyOn(apiClient.triggerTypes, 'list').mockResolvedValue(triggerTypesFixture)
      vi.spyOn(apiClient.devices, 'getTypedDevices').mockResolvedValue([])
      vi.spyOn(apiClient.automations, 'get').mockResolvedValue({
        ...summary, isEnabled: false, modelFindingCount: 0, modelWarningCount: 0, modelDisabled: false, repairable: false,
        disabledReason: null, inputParametersJson: null, createdByUserId: testIds.adminUser,
        createdAtUtc: '2026-04-09T10:00:00Z', triggers: [], ...detail,
      } as never)
      server.use(http.get('/api/model-findings', () => HttpResponse.json([finding])))
      await renderApp({ path: '/app/automations' })
      await screen.findByText('Test Automation')
      await userEvent.click(screen.getByTestId('automation-edit-button'))
    }

    it('explains a block the device model still holds, lists the findings, and offers no Enable', async () => {
      await openEditForm({ modelFindingCount: 1, modelDisabled: true, repairable: false, disabledReason: 'device model' })

      const section = await screen.findByTestId('automation-model-findings')
      expect(await within(section).findByText('Disabled because a device it uses changed.')).toBeInTheDocument()
      expect(await within(section).findByText('Channel 2 no longer exists')).toBeInTheDocument()
      expect(within(section).queryByRole('button', { name: 'Enable' })).not.toBeInTheDocument()
    })

    it('names the device and the missing feature the disable recorded, and says nothing more for a row without a cause', async () => {
      await openEditForm({ modelFindingCount: 1, modelDisabled: true, repairable: false, disabledReason: 'device model',
        disabledDetail: "Channel 3 (Kitchen light) of device 'Hallway' is no longer declared." })

      const section = await screen.findByTestId('automation-model-findings')
      expect(await within(section).findByTestId('disabled-automation-cause')).toHaveTextContent("Channel 3 (Kitchen light) of device 'Hallway' is no longer declared.")
    })

    it('shows only the generic sentence for a disable written before its cause was recorded', async () => {
      await openEditForm({ modelFindingCount: 1, modelDisabled: true, repairable: false, disabledReason: 'device model', disabledDetail: null })

      const section = await screen.findByTestId('automation-model-findings')
      expect(await within(section).findByText('Disabled because a device it uses changed.')).toBeInTheDocument()
      expect(within(section).queryByTestId('disabled-automation-cause')).not.toBeInTheDocument()
    })

    it('offers Enable once the findings cleared and the disable is repairable', async () => {
      const enable = vi.spyOn(apiClient.automations, 'setEnabled').mockResolvedValue({} as never)
      await openEditForm({ modelDisabled: false, repairable: true, disabledReason: 'device model' })

      const section = await screen.findByTestId('automation-model-findings')
      await userEvent.click(await within(section).findByRole('button', { name: 'Enable' }))

      expect(enable).toHaveBeenCalledWith(testIds.testAutomation, { isEnabled: true })
    })

    it('shows the inputs-changed disable, with Enable only when it is repairable', async () => {
      await openEditForm({ modelDisabled: false, repairable: false, disabledReason: 'workflow inputs changed' })

      const section = await screen.findByTestId('automation-model-findings')
      expect(await within(section).findByText("Disabled because its workflow's inputs changed.")).toBeInTheDocument()
      expect(within(section).queryByRole('button', { name: 'Enable' })).not.toBeInTheDocument()
    })

    it('shows an unknown disabled reason as a generic sentence, never raw', async () => {
      await openEditForm({ modelDisabled: false, repairable: false, disabledReason: 'some stored value' })

      const section = await screen.findByTestId('automation-model-findings')
      expect(await within(section).findByText('Disabled because something it depends on changed.')).toBeInTheDocument()
      expect(within(section).queryByText(/some stored value/)).not.toBeInTheDocument()
    })

    it('shows the model notice when operator-disabled automation is blocked later', async () => {
      await openEditForm({ modelFindingCount: 1, modelDisabled: true, repairable: false, disabledReason: null })
      const section = await screen.findByTestId('automation-model-findings')
      expect(await within(section).findByText('Disabled, and blocked because a device it uses changed.')).toBeInTheDocument()
      expect(await within(section).findByText('Channel 2 no longer exists')).toBeInTheDocument()
      expect(within(section).queryByRole('button', { name: 'Enable' })).not.toBeInTheDocument()
    })

    describe('opening the editor a link names', () => {
      function serveEditor() {
        const summary = automationsFixture[0]
        vi.spyOn(apiClient.automations, 'list').mockResolvedValue([summary])
        vi.spyOn(apiClient.automationFolders, 'list').mockResolvedValue(automationFoldersFixture)
        vi.spyOn(apiClient.workflows, 'list').mockResolvedValue(workflowsFixture)
        vi.spyOn(apiClient.triggerTypes, 'list').mockResolvedValue(triggerTypesFixture)
        vi.spyOn(apiClient.devices, 'getTypedDevices').mockResolvedValue([])
        vi.spyOn(apiClient.automations, 'get').mockResolvedValue({
          ...summary, modelFindingCount: 1, modelWarningCount: 0, modelDisabled: false, repairable: false,
          disabledReason: null, inputParametersJson: null, createdByUserId: testIds.adminUser,
          createdAtUtc: '2026-04-09T10:00:00Z', triggers: [],
        } as never)
        server.use(http.get('/api/model-findings', () => HttpResponse.json([
          { ...finding, objectName: 'Test Automation' },
          { ...finding, id: testIds.testWorkflow, objectType: 'workflow', objectId: testIds.testWorkflow, objectName: 'Test Workflow', message: 'Workflow lost an input' },
        ])))
      }

      it('opens the automation a finding links to, names it as text inside its own editor and links the workflow', async () => {
        serveEditor()

        await renderApp({ path: findingEditorRoute({ objectType: 'automation', objectId: testIds.testAutomation }) })

        expect(await screen.findByText('Edit Test Automation')).toBeInTheDocument()
        const section = await screen.findByTestId('automation-model-findings')
        expect(await within(section).findByText('Channel 2 no longer exists')).toBeInTheDocument()
        expect(within(section).queryByRole('link', { name: 'Test Automation' })).not.toBeInTheDocument()
        expect(within(section).getByRole('link', { name: 'Test Workflow' })).toHaveAttribute('href', `/app/workflows?edit=${testIds.testWorkflow}`)
      })

      it('opens the same editor from the automation path an alert links to', async () => {
        serveEditor()

        await renderApp({ path: `/app/automations/${testIds.testAutomation}` })

        expect(await screen.findByText('Edit Test Automation')).toBeInTheDocument()
      })

      it.each([
        ['the ?edit link', findingEditorRoute({ objectType: 'automation', objectId: testIds.testAutomation })],
        ['the automation path', `/app/automations/${testIds.testAutomation}`],
      ])('returns to the plain list when the editor opened from %s is closed', async (_, path) => {
        serveEditor()
        const { router } = await renderApp({ path })
        await screen.findByTestId('automation-model-findings')
        await waitFor(() => expect(screen.getByTestId('automation-form-cancel')).toBeEnabled())

        await userEvent.click(screen.getByTestId('automation-form-cancel'))

        expect(await screen.findByTestId('automation-card')).toBeInTheDocument()
        expect(screen.queryByText('Edit Test Automation')).not.toBeInTheDocument()
        expect(router.state.location.pathname + router.state.location.search).toBe('/app/automations')
      })

      it('stays on the list for an automation that no longer exists', async () => {
        serveEditor()

        await renderApp({ path: findingEditorRoute({ objectType: 'automation', objectId: '00000000-0000-4000-8000-00000000dead' }) })

        expect(await screen.findByTestId('automation-card')).toBeInTheDocument()
        expect(screen.queryByTestId('automation-form')).not.toBeInTheDocument()
      })
    })

    it('lists warning-only findings on an enabled automation without a disable notice', async () => {
      await openEditForm({ isEnabled: true, modelWarningCount: 1 })

      const section = await screen.findByTestId('automation-model-findings')
      expect(await within(section).findByText('Channel 2 no longer exists')).toBeInTheDocument()
      expect(within(section).queryByRole('status')).not.toBeInTheDocument()
    })
  })
})
