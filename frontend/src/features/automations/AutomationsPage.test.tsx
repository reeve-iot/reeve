import { screen, waitFor, within } from '@testing-library/react'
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

import { changesFrom } from '../../test/changes'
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
      .toHaveTextContent(/cannot run.*something that was removed/i)
    expect(screen.getByText('Refers to something that was removed')).toBeInTheDocument()
  })

  it('warns when only an input or workflow block names something removed', async () => {
    vi.spyOn(apiClient.automations, 'list').mockResolvedValue([
      { ...automationsFixture[0], triggerCount: 1, brokenTriggerCount: 0, missingReferenceCount: 3, missingInputCount: 1, missingBlockCount: 2 },
    ])
    vi.spyOn(apiClient.automationFolders, 'list').mockResolvedValue([])

    await renderApp({ path: '/app/automations' })

    const warning = await screen.findByTestId('automation-broken-trigger-warning')
    expect(warning).toHaveTextContent(/1 input and 2 workflow blocks name something that was removed; runs that need them fail/)
    expect(warning).not.toHaveTextContent(/cannot run/)
    expect(screen.getByText('Refers to something that was removed')).toBeInTheDocument()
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

  describe('opening an automation again', () => {
    const stored = {
      ...automationsFixture[0],
      inputParametersJson: null,
      createdByUserId: testIds.adminUser,
      createdAtUtc: '2026-04-09T10:00:00Z',
      triggers: [],
    }
    const id = stored.id
    let current = stored
    let failing = false

    beforeEach(() => {
      current = stored
      failing = false
      vi.spyOn(apiClient.automations, 'list').mockResolvedValue(automationsFixture)
      vi.spyOn(apiClient.automationFolders, 'list').mockResolvedValue([])
      vi.spyOn(apiClient.workflows, 'list').mockResolvedValue(workflowsFixture)
      vi.spyOn(apiClient.triggerTypes, 'list').mockResolvedValue(triggerTypesFixture)
      vi.spyOn(apiClient.devices, 'getTypedDevices').mockResolvedValue([])
      vi.spyOn(apiClient.automations, 'get').mockImplementation(async () => {
        if (failing) throw new Error('The server did not answer')
        return current as never
      })
    })

    const open = async () => userEvent.click(await screen.findByTestId('automation-edit-button'))
    const close = async () => userEvent.click(await screen.findByRole('button', { name: /^cancel$/i }))
    const nameField = () => screen.findByRole('textbox', { name: /^name/i })
    const changeElsewhere = async (name: string) => {
      current = { ...stored, name }
      await changesFrom()('Automation', [id])
      await vi.waitFor(() => expect(queryClient.getQueryState(queryKeys.automation(id))?.isInvalidated).toBe(true))
    }

    it('shows what changed while the form was closed', async () => {
      await renderApp({ path: '/app/automations' })
      await open()
      expect(await nameField()).toHaveValue(stored.name)
      await close()

      await changeElsewhere('Renamed elsewhere')
      await open()

      expect(await nameField()).toHaveValue('Renamed elsewhere')
    })

    it('shows the own save when reopened at once', async () => {
      vi.spyOn(apiClient.automations, 'update').mockResolvedValue({ ...stored, name: 'Saved name' } as never)
      await renderApp({ path: '/app/automations' })
      await open()
      await userEvent.clear(await nameField())
      await userEvent.type(await nameField(), 'Saved name')
      await userEvent.click(screen.getByRole('button', { name: /update automation/i }))
      await screen.findByText('Automation "Saved name" saved.')

      await open()

      expect(await nameField()).toHaveValue('Saved name')
    })

    it('keeps what is typed when the automation changes while the form is open', async () => {
      await renderApp({ path: '/app/automations' })
      await open()
      await userEvent.clear(await nameField())
      await userEvent.type(await nameField(), 'Half typed')

      current = { ...stored, name: 'Renamed elsewhere' }
      await changesFrom()('Automation', [id])
      await vi.waitFor(() => expect(queryClient.getQueryData<typeof stored>(queryKeys.automation(id))?.name).toBe('Renamed elsewhere'))

      expect(await nameField()).toHaveValue('Half typed')
    })

    it('offers to try again, not the old values, when the new answer cannot be read', async () => {
      await renderApp({ path: '/app/automations' })
      await open()
      await nameField()
      await close()
      await changeElsewhere('Renamed elsewhere')
      failing = true

      await open()

      const retry = await screen.findByRole('button', { name: /try again/i }, { timeout: 10_000 })
      expect(screen.queryByRole('textbox', { name: /^name/i })).not.toBeInTheDocument()

      failing = false
      await userEvent.click(retry)
      expect(await nameField()).toHaveValue('Renamed elsewhere')
    })
  })

  describe('device-model findings', () => {
    const deviceId = '99999999-9999-4999-8999-999999999999'
    const finding = {
      id: '12121212-1212-4121-8121-121212121212', deviceId, objectType: 'automation', objectId: testIds.testAutomation,
      reference: 'trigger:1', code: 'device.channel.missing', message: 'Channel 2 no longer exists', severity: 'Error',
      modelEventId: null, createdAtUtc: '2026-04-09T10:00:00Z', clearedAtUtc: null,
    }

    const modelHold = { reason: 'device model' as const, detail: null, placedAtUtc: '2026-04-09T10:00:00Z' }
    const inputsHold = { reason: 'workflow inputs changed' as const, detail: 'Brightness', placedAtUtc: '2026-04-09T10:00:00Z' }
    const removedHold = { reason: 'device removed' as const, detail: 'Kitchen lamp', placedAtUtc: '2026-04-09T10:00:00Z' }
    const modelSentence = 'On hold because a device it uses changed.'
    const inputsSentence = "On hold because its workflow's inputs changed."
    const removedSentence = 'On hold because a device it uses was removed.'

    it('drops the findings badge when a push finds the automation clean, while it stays held with its reason', async () => {
      const blocked = { ...automationsFixture[0], isEnabled: false, holds: [modelHold], modelFindingCount: 2, modelWarningCount: 1 }
      let findingsCleared = false
      const cleared = { ...blocked, modelFindingCount: 0, modelWarningCount: 0 }
      vi.spyOn(apiClient.automations, 'list').mockImplementation(async () => [findingsCleared ? cleared : blocked])
      vi.spyOn(apiClient.automationFolders, 'list').mockResolvedValue([])

      await renderApp({ path: '/app/automations' })

      expect(await screen.findByText('Device model: 2 errors, 1 warning')).toBeInTheDocument()
      expect(screen.getByText(modelSentence)).toBeInTheDocument()

      findingsCleared = true
      const tellChanged = changesFrom()
      tellChanged('DeviceFinding')

      await waitFor(() => expect(screen.queryByTestId('model-finding-badge')).not.toBeInTheDocument())
      expect(screen.getByText(modelSentence)).toBeInTheDocument()
    })

    const states = [
      { name: 'running', isSwitchedOn: true, holds: [], pill: 'Enabled', says: [] },
      { name: 'switched off', isSwitchedOn: false, holds: [], pill: 'Disabled', says: [] },
      { name: 'held by the device model', isSwitchedOn: true, holds: [modelHold], pill: 'On hold', says: [modelSentence] },
      { name: 'held by changed workflow inputs', isSwitchedOn: true, holds: [inputsHold], pill: 'On hold', says: [inputsSentence, 'Brightness'] },
      { name: 'switched off and held for a removed device', isSwitchedOn: false, holds: [removedHold], pill: 'Disabled', says: [removedSentence, 'Kitchen lamp'] },
      { name: 'held for several reasons', isSwitchedOn: true, holds: [removedHold, modelHold, inputsHold], pill: 'On hold', says: [removedSentence, 'Kitchen lamp', modelSentence, inputsSentence, 'Brightness'] },
    ]

    it.each(states)('the list says the same as the edit form for an automation that is $name', async (state) => {
      const summary = { ...automationsFixture[0], isEnabled: state.isSwitchedOn && state.holds.length === 0, isSwitchedOn: state.isSwitchedOn, holds: state.holds }
      vi.spyOn(apiClient.automations, 'list').mockResolvedValue([summary])
      vi.spyOn(apiClient.automationFolders, 'list').mockResolvedValue(automationFoldersFixture)
      vi.spyOn(apiClient.workflows, 'list').mockResolvedValue(workflowsFixture)
      vi.spyOn(apiClient.triggerTypes, 'list').mockResolvedValue(triggerTypesFixture)
      vi.spyOn(apiClient.devices, 'getTypedDevices').mockResolvedValue([])
      vi.spyOn(apiClient.automations, 'get').mockResolvedValue({
        ...summary, modelFindingCount: 0, modelWarningCount: 0, inputParametersJson: null,
        createdByUserId: testIds.adminUser, createdAtUtc: '2026-04-09T10:00:00Z', triggers: [],
      } as never)
      await renderApp({ path: '/app/automations' })
      const card = await screen.findByTestId('automation-card')

      expect(within(card).getByText(state.pill)).toBeInTheDocument()
      const toggle = within(card).getByRole('switch', { name: 'Enabled: Test Automation' })
      if (state.isSwitchedOn) expect(toggle).toBeChecked()
      else expect(toggle).not.toBeChecked()
      for (const text of state.says) {
        expect(within(card).getByText(text)).toBeInTheDocument()
        expect(toggle).toHaveAccessibleDescription(expect.stringContaining(text))
      }
      if (state.says.length === 0) expect(within(card).queryByText(/On hold because/)).not.toBeInTheDocument()
      else expect(document.getElementById(toggle.getAttribute('aria-describedby')!)).not.toHaveAccessibleName()

      await userEvent.click(screen.getByTestId('automation-edit-button'))
      const formSwitch = await screen.findByRole('switch', { name: 'Switched on' })
      if (state.isSwitchedOn) expect(formSwitch).toBeChecked()
      else expect(formSwitch).not.toBeChecked()
      if (state.says.length === 0) expect(screen.queryByTestId('automation-model-findings')).not.toBeInTheDocument()
      else {
        const section = await screen.findByTestId('automation-model-findings')
        for (const text of state.says) expect(within(section).getByText(text)).toBeInTheDocument()
      }
    })

    it('still shows the list when a hold has a reason this build does not know', async () => {
      const hold = { reason: 'a reason from a later release', detail: 'Porch', placedAtUtc: '2026-04-09T10:00:00Z' }
      server.use(http.get('/api/automations', () => HttpResponse.json([{ ...automationsFixture[0], isEnabled: false, isSwitchedOn: true, holds: [hold] }])))
      vi.spyOn(apiClient.automationFolders, 'list').mockResolvedValue([])

      await renderApp({ path: '/app/automations' })

      expect(await screen.findByText('On hold because something it depends on changed.')).toBeInTheDocument()
      expect(screen.getByText('Porch')).toBeInTheDocument()
      expect(screen.getByText('Test Automation')).toBeInTheDocument()
    })

    it('switches a held automation off and on again, keeping the hold on screen', async () => {
      let isSwitchedOn = true
      const held = () => ({ ...automationsFixture[0], isEnabled: false, isSwitchedOn, holds: [modelHold] })
      vi.spyOn(apiClient.automations, 'list').mockImplementation(async () => [held()])
      vi.spyOn(apiClient.automationFolders, 'list').mockResolvedValue([])
      const setEnabled = vi.spyOn(apiClient.automations, 'setEnabled').mockImplementation(async (_, request) => {
        isSwitchedOn = request.isEnabled
        return held() as never
      })
      await renderApp({ path: '/app/automations' })
      const toggle = await screen.findByRole('switch', { name: 'Enabled: Test Automation' })

      await userEvent.click(toggle)

      await changesFrom()('Automation')
      await waitFor(() => expect(toggle).not.toBeChecked())
      expect(setEnabled).toHaveBeenLastCalledWith(testIds.testAutomation, { isEnabled: false })
      expect(screen.getByText(modelSentence)).toBeInTheDocument()
      expect(screen.getByText('Disabled')).toBeInTheDocument()

      await waitFor(() => expect(toggle).toBeEnabled())
      await userEvent.click(toggle)

      await changesFrom()('Automation')
      await waitFor(() => expect(toggle).toBeChecked())
      expect(setEnabled).toHaveBeenLastCalledWith(testIds.testAutomation, { isEnabled: true })
      expect(screen.getByText('On hold')).toBeInTheDocument()
    })

    it('removes the hold without a reload once the server says the cause ended', async () => {
      let holds = [modelHold]
      vi.spyOn(apiClient.automations, 'list').mockImplementation(async () => [{ ...automationsFixture[0], isEnabled: holds.length === 0, holds }])
      vi.spyOn(apiClient.automationFolders, 'list').mockResolvedValue([])
      await renderApp({ path: '/app/automations' })
      expect(await screen.findByText(modelSentence)).toBeInTheDocument()

      holds = []
      changesFrom()('Automation')

      await waitFor(() => expect(screen.queryByText(modelSentence)).not.toBeInTheDocument())
      expect(screen.getByText('Enabled')).toBeInTheDocument()
    })

    it('badges an automation that carries only warnings, without calling it blocked', async () => {
      vi.spyOn(apiClient.automations, 'list').mockResolvedValue([{ ...automationsFixture[0], modelWarningCount: 2 }])
      vi.spyOn(apiClient.automationFolders, 'list').mockResolvedValue([])

      await renderApp({ path: '/app/automations' })

      expect(await screen.findByText('Device model: 2 warnings')).toBeInTheDocument()
      expect(screen.queryByText(modelSentence)).not.toBeInTheDocument()
    })

    it('refetches the list but leaves cached execution history alone when a finding push arrives', async () => {
      const list = vi.spyOn(apiClient.automations, 'list').mockResolvedValue(automationsFixture)
      vi.spyOn(apiClient.automationFolders, 'list').mockResolvedValue([])
      await renderApp({ path: '/app/automations' })
      await screen.findByText('Test Automation')
      const history = [...queryKeys.automationExecutions(testIds.testAutomation), 'page-0']
      queryClient.setQueryData(history, { items: [] })
      const before = list.mock.calls.length
      const tellChanged = changesFrom()

      tellChanged('DeviceFinding')

      await waitFor(() => expect(list.mock.calls.length).toBeGreaterThan(before))
      expect(queryClient.getQueryState(history)?.isInvalidated).toBe(false)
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
        ...summary, isEnabled: false, modelFindingCount: 0, modelWarningCount: 0, inputParametersJson: null, createdByUserId: testIds.adminUser,
        createdAtUtc: '2026-04-09T10:00:00Z', triggers: [], ...detail,
      } as never)
      server.use(http.get('/api/model-findings', () => HttpResponse.json([finding])))
      await renderApp({ path: '/app/automations' })
      await screen.findByText('Test Automation')
      await userEvent.click(screen.getByTestId('automation-edit-button'))
    }

    it('explains a hold, lists the findings, says what to repair and offers no Enable', async () => {
      await openEditForm({ modelFindingCount: 1, holds: [modelHold] })

      const section = await screen.findByTestId('automation-model-findings')
      expect(await within(section).findByText(modelSentence)).toBeInTheDocument()
      expect(await within(section).findByText('Channel 2 no longer exists')).toBeInTheDocument()
      expect(within(section).getByText('It starts by itself once nothing holds it.')).toBeInTheDocument()
      expect(within(section).queryByRole('button', { name: 'Enable' })).not.toBeInTheDocument()
    })

    it('lets a person switch a held automation off from the edit form', async () => {
      const setEnabled = vi.spyOn(apiClient.automations, 'setEnabled').mockResolvedValue({} as never)
      await openEditForm({ holds: [modelHold] })

      const formSwitch = await screen.findByRole('switch', { name: 'Switched on' })
      expect(formSwitch).toHaveAccessibleDescription('Takes effect at once, also if you cancel the form.')
      await userEvent.click(formSwitch)

      expect(setEnabled).toHaveBeenCalledWith(testIds.testAutomation, { isEnabled: false })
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
          ...summary, modelFindingCount: 1, modelWarningCount: 0, inputParametersJson: null, createdByUserId: testIds.adminUser,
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

    it('lists warning-only findings on an enabled automation without a hold notice', async () => {
      await openEditForm({ isEnabled: true, modelWarningCount: 1 })

      const section = await screen.findByTestId('automation-model-findings')
      expect(await within(section).findByText('Channel 2 no longer exists')).toBeInTheDocument()
      expect(within(section).queryByRole('status')).not.toBeInTheDocument()
    })
  })
})
