import { screen, waitFor } from '@testing-library/react'
import { findEnabled, setupUser } from '../../test/userEvent'
import { afterEach, describe, expect, it, vi } from 'vitest'
import { apiClient } from '../../lib/api'
import { queryClient } from '../../lib/queryClient'
import { useAuthStore } from '../auth/authStore'
import {
  buildUser,
  geofencesFixture,
  triggerTypesFixture,
  workflowsFixture,
  automationFoldersFixture,
} from '../../test/fixtures'
import { render } from '../../test/render'
import { AutomationForm } from './AutomationForm'
import type { TypedDeviceSummary } from '../../contracts/typedDeviceContracts'
import type { AutomationResponse, WorkflowResponse, WorkflowSummaryResponse } from '../../contracts/automationContracts'

function getComboboxAt(index: number) {
  return screen.getAllByRole('combobox')[index]
}

afterEach(() => {
  vi.restoreAllMocks()
  queryClient.clear()
})

describe('AutomationForm trigger type list', () => {
  it('lists the trigger types by name, whatever order the server returns them in', async () => {
    const named = (triggerTypeId: string, displayName: string) =>
      ({ triggerTypeId, displayName, description: '', configurationSchema: [] })
    vi.spyOn(apiClient.workflows, 'list').mockResolvedValue(workflowsFixture)
    vi.spyOn(apiClient.automationFolders, 'list').mockResolvedValue(automationFoldersFixture)
    vi.spyOn(apiClient.triggerTypes, 'list').mockResolvedValue([
      named('Webhook', 'Webhook Trigger'),
      named('CameraSoundDetected', 'Camera — motion'),
      named('Sun', 'Sun Trigger'),
      named('DeviceEvent', 'device Event Trigger'),
      named('Cron', 'Schedule Trigger'),
      named('CameraMotion', 'Camera — motion'),
      named('plugin.b', 'Plugin Trigger'),
    ])
    useAuthStore.setState({ status: 'authenticated', user: buildUser() })
    const user = setupUser()

    render(<AutomationForm isPending={false} onCancel={() => {}} onSubmit={vi.fn()} />)

    await user.click(await findEnabled(() => screen.getByRole('button', { name: /add trigger/i })))
    await user.click(getComboboxAt(2))
    const options = await screen.findAllByRole('option')

    expect(options.map((option) => option.getAttribute('data-value'))).toEqual(
      ['CameraMotion', 'CameraSoundDetected', 'DeviceEvent', 'Cron', 'Sun', 'Webhook'],
    )
  })
})

describe('AutomationForm geofence triggers', () => {
  it('blocks invalid explicit owner IDs for geofence triggers', async () => {
    vi.spyOn(apiClient.workflows, 'list').mockResolvedValue(workflowsFixture)
    vi.spyOn(apiClient.automationFolders, 'list').mockResolvedValue(automationFoldersFixture)
    vi.spyOn(apiClient.triggerTypes, 'list').mockResolvedValue(triggerTypesFixture)
    vi.spyOn(apiClient.geofences, 'list').mockResolvedValue(geofencesFixture)

    useAuthStore.setState({
      status: 'authenticated',
      user: buildUser(),
    })

    const onSubmit = vi.fn()
    const user = setupUser()

    render(
      <AutomationForm
        isPending={false}
        onCancel={() => {}}
        onSubmit={onSubmit}
      />,
    )

    await user.type(await screen.findByRole('textbox', { name: /^name/i }), 'Arrival automation')
    await user.click(getComboboxAt(1))
    await user.click(await screen.findByRole('option', { name: 'Test Workflow' }))

    await user.click(screen.getByRole('button', { name: /add trigger/i }))
    await user.click(getComboboxAt(2))
    await user.click(await screen.findByRole('option', { name: 'Geofence Enter Trigger' }))
    await user.click(getComboboxAt(4))
    await user.click(await screen.findByRole('option', { name: 'Explicit owner ID' }))
    await user.clear(screen.getByRole('textbox', { name: /owner user id/i }))
    await user.type(screen.getByRole('textbox', { name: /owner user id/i }), 'not-a-guid')
    await user.click(screen.getByRole('button', { name: /create automation/i }))

    expect(await screen.findByText('User ID must be a valid ID')).toBeInTheDocument()
    expect(onSubmit).not.toHaveBeenCalled()
  })

  it('submits geofence trigger configuration with selected geofence', async () => {
    vi.spyOn(apiClient.workflows, 'list').mockResolvedValue(workflowsFixture)
    vi.spyOn(apiClient.automationFolders, 'list').mockResolvedValue(automationFoldersFixture)
    vi.spyOn(apiClient.triggerTypes, 'list').mockResolvedValue(triggerTypesFixture)
    vi.spyOn(apiClient.geofences, 'list').mockResolvedValue(geofencesFixture)

    useAuthStore.setState({
      status: 'authenticated',
      user: buildUser(),
    })

    const onSubmit = vi.fn()
    const user = setupUser()

    render(
      <AutomationForm
        isPending={false}
        onCancel={() => {}}
        onSubmit={onSubmit}
      />,
    )

    await user.type(await screen.findByRole('textbox', { name: /^name/i }), 'Leaving home')
    await user.click(getComboboxAt(1))
    await user.click(await screen.findByRole('option', { name: 'Test Workflow' }))

    await user.click(screen.getByRole('button', { name: /add trigger/i }))
    await user.click(getComboboxAt(2))
    await user.click(await screen.findByRole('option', { name: 'Geofence Leave Trigger' }))
    await user.click(getComboboxAt(3))
    await user.click(await screen.findByRole('option', { name: 'Home' }))
    await user.click(screen.getByRole('button', { name: /create automation/i }))

    await waitFor(() => {
      expect(onSubmit).toHaveBeenCalledWith(expect.objectContaining({
        name: 'Leaving home',
        workflowId: workflowsFixture[0].id,
        triggers: [
          {
            triggerTypeId: 'GeofenceLeave',
            configurationJson: JSON.stringify({ geofenceId: geofencesFixture[0].id }),
          },
        ],
      }))
    })
  })
})

const REMOTE_DEVICE = {
  id: '99999999-9999-4999-8999-999999999999',
  sourceId: 'src-remote',
  friendlyName: 'Hallway Remote',
  deviceType: 'SceneController',
  roomId: null,
  roomName: null,
  availability: 'Online',
  capturedAtUtc: null,
  lastSeenAtUtc: null,
  freshness: 'Fresh',
  isControllable: false,
  capabilities: [],
  effectiveAccess: {
    deviceId: '99999999-9999-4999-8999-999999999999',
    canView: true,
    canControl: true,
    resolutionSource: 'RolePermissions',
    overrideMode: null,
  },
  unmappedProperties: [],
} as unknown as TypedDeviceSummary

describe('AutomationForm device-event triggers', () => {
  it('adds a Device Event trigger, picks the device + event type, and persists the plugin config', async () => {
    vi.spyOn(apiClient.workflows, 'list').mockResolvedValue(workflowsFixture)
    vi.spyOn(apiClient.automationFolders, 'list').mockResolvedValue(automationFoldersFixture)
    vi.spyOn(apiClient.triggerTypes, 'list').mockResolvedValue(triggerTypesFixture)
    vi.spyOn(apiClient.geofences, 'list').mockResolvedValue(geofencesFixture)
    vi.spyOn(apiClient.devices, 'getTypedDevices').mockResolvedValue([REMOTE_DEVICE])

    useAuthStore.setState({ status: 'authenticated', user: buildUser() })

    const onSubmit = vi.fn()
    const user = setupUser()

    render(<AutomationForm isPending={false} onCancel={() => {}} onSubmit={onSubmit} />)

    await user.type(await screen.findByRole('textbox', { name: /^name/i }), 'Remote double-click')
    await user.click(getComboboxAt(1))
    await user.click(await screen.findByRole('option', { name: 'Test Workflow' }))

    await user.click(screen.getByRole('button', { name: /add trigger/i }))
    await user.click(getComboboxAt(2))
    await user.click(await screen.findByRole('option', { name: 'Device Event Trigger' }))

    await user.click(getComboboxAt(3))
    await user.click(await screen.findByRole('option', { name: 'Hallway Remote' }))
    await user.click(getComboboxAt(4))
    await user.click(await screen.findByRole('option', { name: 'Double click' }))

    await user.click(screen.getByRole('button', { name: /create automation/i }))

    await waitFor(() => {
      expect(onSubmit).toHaveBeenCalledWith(expect.objectContaining({
        name: 'Remote double-click',
        workflowId: workflowsFixture[0].id,
        triggers: [
          {
            triggerTypeId: 'DeviceEvent',
            configurationJson: JSON.stringify({ deviceId: REMOTE_DEVICE.id, eventType: 'button.doubleClick' }),
          },
        ],
      }))
    })
  })

  it('preserves a saved Device Event trigger config across a reload (hydrate → re-submit unchanged)', async () => {
    vi.spyOn(apiClient.workflows, 'list').mockResolvedValue(workflowsFixture)
    vi.spyOn(apiClient.automationFolders, 'list').mockResolvedValue(automationFoldersFixture)
    vi.spyOn(apiClient.triggerTypes, 'list').mockResolvedValue(triggerTypesFixture)
    vi.spyOn(apiClient.geofences, 'list').mockResolvedValue(geofencesFixture)
    vi.spyOn(apiClient.devices, 'getTypedDevices').mockResolvedValue([REMOTE_DEVICE])

    useAuthStore.setState({ status: 'authenticated', user: buildUser() })

    const savedConfig = JSON.stringify({ deviceId: REMOTE_DEVICE.id, eventType: 'sceneController.scene', buttonIndex: 1 })
    const existingAutomation = {
      id: '88888888-8888-4888-8888-888888888888',
      name: 'Scene remote',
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
      inputParametersJson: null,
      triggers: [
        {
          id: '77777777-7777-4777-8777-777777777777',
          triggerTypeId: 'DeviceEvent',
          triggerDisplayName: 'Device Event Trigger',
          configurationJson: savedConfig,
          isEnabled: true,
          createdAtUtc: '2026-06-09T00:00:00Z',
        },
      ],
    } as unknown as AutomationResponse

    const onSubmit = vi.fn()
    const user = setupUser()

    render(
      <AutomationForm
        existingAutomation={existingAutomation}
        isPending={false}
        onCancel={() => {}}
        onSubmit={onSubmit}
      />,
    )

    await waitFor(() => {
      expect(screen.getByLabelText('Button index (optional)')).toHaveValue(1)
    })

    await user.click(screen.getByRole('button', { name: /update automation/i }))

    await waitFor(() => {
      expect(onSubmit).toHaveBeenCalledWith(expect.objectContaining({
        triggers: [
          {
            id: '77777777-7777-4777-8777-777777777777',
            triggerTypeId: 'DeviceEvent',
            configurationJson: savedConfig,
          },
        ],
      }))
    })
  })
})

const UNPUBLISHED_WORKFLOW: WorkflowSummaryResponse = {
  id: 'aaaa1111-aaaa-4aaa-8aaa-aaaaaaaaaaaa',
  name: 'Draft Workflow',
  description: 'Has an unpublished draft',
  folderId: null,
  isEnabled: true,
  hasImportWarnings: false,
  revision: 3,
  hasInputParameters: false,
  hasOutputParameters: false,
  updatedAtUtc: '2026-04-11T10:00:00Z',
  lastExecutedAtUtc: null,
  executionCount: 0,
  lastExecutionStatus: null,
  hasUnpublishedChanges: true,
}

const PARAM_WORKFLOW: WorkflowSummaryResponse = {
  id: 'bbbb2222-bbbb-4bbb-8bbb-bbbbbbbbbbbb',
  name: 'Required-Input Workflow',
  description: 'Declares a required input',
  folderId: null,
  isEnabled: true,
  hasImportWarnings: false,
  revision: 3,
  hasInputParameters: true,
  hasOutputParameters: false,
  updatedAtUtc: '2026-04-12T10:00:00Z',
  lastExecutedAtUtc: null,
  executionCount: 0,
  lastExecutionStatus: null,
  hasUnpublishedChanges: false,
}

type DeclaredParam = { name: string; displayName: string; type: string; isRequired: boolean }

function workflowDetailWithParams(params: DeclaredParam[], id: string = PARAM_WORKFLOW.id): WorkflowResponse {
  return {
    id,
    name: PARAM_WORKFLOW.name,
    description: PARAM_WORKFLOW.description,
    folderId: null,
    definitionJson: '{"nodes":[],"edges":[]}',
    inputParametersJson: JSON.stringify(params),
    outputParametersJson: null,
    isEnabled: true,
    hasImportWarnings: false,
    revision: 3,
    importWarningsJson: null,
    createdByUserId: buildUser().id,
    createdAtUtc: '2026-04-12T10:00:00Z',
    updatedAtUtc: '2026-04-12T10:00:00Z',
  } as unknown as WorkflowResponse
}

function paramWorkflowDetail(): WorkflowResponse {
  return workflowDetailWithParams([
    { name: 'threshold', displayName: 'Threshold', type: 'string', isRequired: true },
  ])
}

const CAP_DEVICE = {
  id: 'cccc3333-cccc-4ccc-8ccc-cccccccccccc',
  sourceId: 'src-lamp',
  friendlyName: 'Lamp',
  deviceType: 'Light',
  roomId: null,
  roomName: null,
  availability: 'Online',
  capturedAtUtc: null,
  lastSeenAtUtc: null,
  freshness: 'Fresh',
  isControllable: true,
  effectiveAccess: {
    deviceId: 'cccc3333-cccc-4ccc-8ccc-cccccccccccc',
    canView: true,
    canControl: true,
    resolutionSource: 'RolePermissions',
    overrideMode: null,
  },
  unmappedProperties: [],
  availabilityDescriptor: {
    deviceType: 'Light',
    capabilities: [{ key: 'light.brightness', kind: 'Number', controllable: true, label: 'Brightness' }],
  },
} as unknown as TypedDeviceSummary

describe('AutomationForm unpublished-changes warning', () => {
  it('warns that the published version runs when the selected workflow has unpublished changes', async () => {
    vi.spyOn(apiClient.workflows, 'list').mockResolvedValue([UNPUBLISHED_WORKFLOW, ...workflowsFixture])
    vi.spyOn(apiClient.automationFolders, 'list').mockResolvedValue(automationFoldersFixture)
    vi.spyOn(apiClient.triggerTypes, 'list').mockResolvedValue(triggerTypesFixture)
    vi.spyOn(apiClient.geofences, 'list').mockResolvedValue(geofencesFixture)

    useAuthStore.setState({ status: 'authenticated', user: buildUser() })

    const user = setupUser()
    render(<AutomationForm isPending={false} onCancel={() => {}} onSubmit={vi.fn()} />)

    expect(screen.queryByTestId('automation-workflow-unpublished-warning')).not.toBeInTheDocument()

    await user.click(getComboboxAt(1))
    await user.click(await screen.findByRole('option', { name: 'Draft Workflow' }))

    const warning = await screen.findByTestId('automation-workflow-unpublished-warning')
    expect(warning).toBeInTheDocument()
    expect(warning).toHaveTextContent(/published version/i)
    expect(warning).toHaveTextContent(/draft/i)
  })

  it('does not warn when the selected workflow has no unpublished changes', async () => {
    vi.spyOn(apiClient.workflows, 'list').mockResolvedValue([UNPUBLISHED_WORKFLOW, ...workflowsFixture])
    vi.spyOn(apiClient.automationFolders, 'list').mockResolvedValue(automationFoldersFixture)
    vi.spyOn(apiClient.triggerTypes, 'list').mockResolvedValue(triggerTypesFixture)
    vi.spyOn(apiClient.geofences, 'list').mockResolvedValue(geofencesFixture)

    useAuthStore.setState({ status: 'authenticated', user: buildUser() })

    const user = setupUser()
    render(<AutomationForm isPending={false} onCancel={() => {}} onSubmit={vi.fn()} />)

    await user.click(getComboboxAt(1))
    await user.click(await screen.findByRole('option', { name: 'Test Workflow' }))

    expect(screen.queryByTestId('automation-workflow-unpublished-warning')).not.toBeInTheDocument()
  })
})

describe('AutomationForm required-input validation', () => {
  it('blocks submit and shows a message when a required declared input is empty', async () => {
    vi.spyOn(apiClient.workflows, 'list').mockResolvedValue([PARAM_WORKFLOW, ...workflowsFixture])
    vi.spyOn(apiClient.workflows, 'get').mockResolvedValue(paramWorkflowDetail())
    vi.spyOn(apiClient.automationFolders, 'list').mockResolvedValue(automationFoldersFixture)
    vi.spyOn(apiClient.triggerTypes, 'list').mockResolvedValue(triggerTypesFixture)
    vi.spyOn(apiClient.geofences, 'list').mockResolvedValue(geofencesFixture)
    vi.spyOn(apiClient.devices, 'getTypedDevices').mockResolvedValue([])
    vi.spyOn(apiClient.scenes, 'list').mockResolvedValue([])

    useAuthStore.setState({ status: 'authenticated', user: buildUser() })

    const onSubmit = vi.fn()
    const user = setupUser()
    render(<AutomationForm isPending={false} onCancel={() => {}} onSubmit={onSubmit} />)

    await user.type(await screen.findByRole('textbox', { name: /^name/i }), 'Needs a threshold')
    await user.click(getComboboxAt(1))
    await user.click(await screen.findByRole('option', { name: 'Required-Input Workflow' }))

    await screen.findByRole('textbox', { name: /threshold/i })

    await user.click(screen.getByRole('button', { name: /create automation/i }))

    const error = await screen.findByTestId('automation-required-parameters-error')
    expect(error).toBeInTheDocument()
    expect(error).toHaveTextContent(/threshold/i)
    expect(onSubmit).not.toHaveBeenCalled()
  })

  it('allows submit once the required declared input is filled', async () => {
    vi.spyOn(apiClient.workflows, 'list').mockResolvedValue([PARAM_WORKFLOW, ...workflowsFixture])
    vi.spyOn(apiClient.workflows, 'get').mockResolvedValue(paramWorkflowDetail())
    vi.spyOn(apiClient.automationFolders, 'list').mockResolvedValue(automationFoldersFixture)
    vi.spyOn(apiClient.triggerTypes, 'list').mockResolvedValue(triggerTypesFixture)
    vi.spyOn(apiClient.geofences, 'list').mockResolvedValue(geofencesFixture)
    vi.spyOn(apiClient.devices, 'getTypedDevices').mockResolvedValue([])
    vi.spyOn(apiClient.scenes, 'list').mockResolvedValue([])

    useAuthStore.setState({ status: 'authenticated', user: buildUser() })

    const onSubmit = vi.fn()
    const user = setupUser()
    render(<AutomationForm isPending={false} onCancel={() => {}} onSubmit={onSubmit} />)

    await user.type(await screen.findByRole('textbox', { name: /^name/i }), 'Has a threshold')
    await user.click(getComboboxAt(1))
    await user.click(await screen.findByRole('option', { name: 'Required-Input Workflow' }))

    await user.type(await screen.findByRole('textbox', { name: /threshold/i }), '42')

    await user.click(screen.getByRole('button', { name: /create automation/i }))

    await waitFor(() => {
      expect(onSubmit).toHaveBeenCalledWith(expect.objectContaining({
        name: 'Has a threshold',
        workflowId: PARAM_WORKFLOW.id,
        inputParametersJson: expect.stringContaining('42'),
      }))
    })
    expect(screen.queryByTestId('automation-required-parameters-error')).not.toBeInTheDocument()
  })

  it('allows submit when a required boolean input is left false', async () => {
    vi.spyOn(apiClient.workflows, 'list').mockResolvedValue([PARAM_WORKFLOW, ...workflowsFixture])
    vi.spyOn(apiClient.workflows, 'get').mockResolvedValue(
      workflowDetailWithParams([{ name: 'enabled', displayName: 'Enabled', type: 'boolean', isRequired: true }]),
    )
    vi.spyOn(apiClient.automationFolders, 'list').mockResolvedValue(automationFoldersFixture)
    vi.spyOn(apiClient.triggerTypes, 'list').mockResolvedValue(triggerTypesFixture)
    vi.spyOn(apiClient.geofences, 'list').mockResolvedValue(geofencesFixture)
    vi.spyOn(apiClient.devices, 'getTypedDevices').mockResolvedValue([])
    vi.spyOn(apiClient.scenes, 'list').mockResolvedValue([])

    useAuthStore.setState({ status: 'authenticated', user: buildUser() })

    const onSubmit = vi.fn()
    const user = setupUser()
    render(<AutomationForm isPending={false} onCancel={() => {}} onSubmit={onSubmit} />)

    await user.type(await screen.findByRole('textbox', { name: /^name/i }), 'Boolean off is fine')
    await user.click(getComboboxAt(1))
    await user.click(await screen.findByRole('option', { name: 'Required-Input Workflow' }))

    await screen.findByText('Enabled')

    await user.click(screen.getByRole('button', { name: /create automation/i }))

    await waitFor(() => {
      expect(onSubmit).toHaveBeenCalledWith(expect.objectContaining({
        inputParametersJson: expect.stringContaining('"enabled":false'),
      }))
    })
    expect(screen.queryByTestId('automation-required-parameters-error')).not.toBeInTheDocument()
  })

  describe('an optional Boolean parameter', () => {
    function serveOptionalBoolean() {
      vi.spyOn(apiClient.workflows, 'list').mockResolvedValue([PARAM_WORKFLOW, ...workflowsFixture])
      vi.spyOn(apiClient.workflows, 'get').mockResolvedValue(
        workflowDetailWithParams([{ name: 'armed', displayName: 'Armed', type: 'boolean', isRequired: false }]),
      )
      vi.spyOn(apiClient.automationFolders, 'list').mockResolvedValue(automationFoldersFixture)
      vi.spyOn(apiClient.triggerTypes, 'list').mockResolvedValue(triggerTypesFixture)
      vi.spyOn(apiClient.geofences, 'list').mockResolvedValue(geofencesFixture)
      vi.spyOn(apiClient.devices, 'getTypedDevices').mockResolvedValue([])
      vi.spyOn(apiClient.scenes, 'list').mockResolvedValue([])
      useAuthStore.setState({ status: 'authenticated', user: buildUser() })
    }

    it('is stored absent when left untouched, so the workflow\'s own fallback applies', async () => {
      serveOptionalBoolean()
      const onSubmit = vi.fn()
      const user = setupUser()
      render(<AutomationForm isPending={false} onCancel={() => {}} onSubmit={onSubmit} />)

      await user.type(await screen.findByRole('textbox', { name: /^name/i }), 'Untouched optional')
      await user.click(getComboboxAt(1))
      await user.click(await screen.findByRole('option', { name: 'Required-Input Workflow' }))
      await screen.findByRole('combobox', { name: /Armed/ })
      await user.click(screen.getByRole('button', { name: /create automation/i }))

      await waitFor(() => expect(onSubmit).toHaveBeenCalled())
      expect(JSON.parse(onSubmit.mock.calls[0][0].inputParametersJson as string)).toEqual({})
    })

    it('keeps a stored false when the automation is edited', async () => {
      serveOptionalBoolean()
      const existingAutomation = {
        id: '88888888-8888-4888-8888-888888888888',
        name: 'Stored false',
        description: null,
        folderId: null,
        workflowId: PARAM_WORKFLOW.id,
        workflowName: PARAM_WORKFLOW.name,
        isEnabled: true,
        isSwitchedOn: true,
        holds: [],
        isDebugMode: false,
        createdByUserId: buildUser().id,
        createdAtUtc: '2026-06-09T00:00:00Z',
        updatedAtUtc: '2026-06-09T00:00:00Z',
        inputParametersJson: '{"armed":false}',
        triggers: [],
      } as unknown as AutomationResponse
      const onSubmit = vi.fn()
      const user = setupUser()
      render(<AutomationForm existingAutomation={existingAutomation} isPending={false} onCancel={() => {}} onSubmit={onSubmit} />)

      expect(await screen.findByRole('combobox', { name: /Armed/ })).toHaveTextContent('Off')
      await user.click(screen.getByRole('button', { name: /update automation/i }))

      await waitFor(() => expect(onSubmit).toHaveBeenCalled())
      expect(JSON.parse(onSubmit.mock.calls[0][0].inputParametersJson as string)).toEqual({ armed: false })
    })
  })

  it('stores no key for an optional number input that was typed and then cleared', async () => {
    vi.spyOn(apiClient.workflows, 'list').mockResolvedValue([PARAM_WORKFLOW, ...workflowsFixture])
    vi.spyOn(apiClient.workflows, 'get').mockResolvedValue(
      workflowDetailWithParams([{ name: 'count', displayName: 'Count', type: 'number', isRequired: false }]),
    )
    vi.spyOn(apiClient.automationFolders, 'list').mockResolvedValue(automationFoldersFixture)
    vi.spyOn(apiClient.triggerTypes, 'list').mockResolvedValue(triggerTypesFixture)
    vi.spyOn(apiClient.geofences, 'list').mockResolvedValue(geofencesFixture)
    vi.spyOn(apiClient.devices, 'getTypedDevices').mockResolvedValue([])
    vi.spyOn(apiClient.scenes, 'list').mockResolvedValue([])

    useAuthStore.setState({ status: 'authenticated', user: buildUser() })

    const onSubmit = vi.fn()
    const user = setupUser()
    render(<AutomationForm isPending={false} onCancel={() => {}} onSubmit={onSubmit} />)

    await user.type(await screen.findByRole('textbox', { name: /^name/i }), 'Cleared count')
    await user.click(getComboboxAt(1))
    await user.click(await screen.findByRole('option', { name: 'Required-Input Workflow' }))
    const count = await screen.findByRole('textbox', { name: /count/i })
    await user.type(count, '5')
    await user.clear(count)

    await user.click(screen.getByRole('button', { name: /create automation/i }))

    await waitFor(() => expect(onSubmit).toHaveBeenCalled())
    expect(JSON.parse(onSubmit.mock.calls[0][0].inputParametersJson as string)).toEqual({})
  })

  it('allows submit when a required number input is set to 0', async () => {
    vi.spyOn(apiClient.workflows, 'list').mockResolvedValue([PARAM_WORKFLOW, ...workflowsFixture])
    vi.spyOn(apiClient.workflows, 'get').mockResolvedValue(
      workflowDetailWithParams([{ name: 'count', displayName: 'Count', type: 'number', isRequired: true }]),
    )
    vi.spyOn(apiClient.automationFolders, 'list').mockResolvedValue(automationFoldersFixture)
    vi.spyOn(apiClient.triggerTypes, 'list').mockResolvedValue(triggerTypesFixture)
    vi.spyOn(apiClient.geofences, 'list').mockResolvedValue(geofencesFixture)
    vi.spyOn(apiClient.devices, 'getTypedDevices').mockResolvedValue([])
    vi.spyOn(apiClient.scenes, 'list').mockResolvedValue([])

    useAuthStore.setState({ status: 'authenticated', user: buildUser() })

    const onSubmit = vi.fn()
    const user = setupUser()
    render(<AutomationForm isPending={false} onCancel={() => {}} onSubmit={onSubmit} />)

    await user.type(await screen.findByRole('textbox', { name: /^name/i }), 'Zero is a value')
    await user.click(getComboboxAt(1))
    await user.click(await screen.findByRole('option', { name: 'Required-Input Workflow' }))

    await user.type(await screen.findByRole('textbox', { name: /count/i }), '0')

    await user.click(screen.getByRole('button', { name: /create automation/i }))

    await waitFor(() => {
      expect(onSubmit).toHaveBeenCalledWith(expect.objectContaining({
        inputParametersJson: expect.stringContaining('"count":0'),
      }))
    })
    expect(screen.queryByTestId('automation-required-parameters-error')).not.toBeInTheDocument()
  })

  it('blocks submit when a required Property parameter has a device but no property', async () => {
    vi.spyOn(apiClient.workflows, 'list').mockResolvedValue([PARAM_WORKFLOW, ...workflowsFixture])
    vi.spyOn(apiClient.workflows, 'get').mockResolvedValue(
      workflowDetailWithParams([{ name: 'target', displayName: 'Target', type: 'Property<Number>', isRequired: true }]),
    )
    vi.spyOn(apiClient.automationFolders, 'list').mockResolvedValue(automationFoldersFixture)
    vi.spyOn(apiClient.triggerTypes, 'list').mockResolvedValue(triggerTypesFixture)
    vi.spyOn(apiClient.geofences, 'list').mockResolvedValue(geofencesFixture)
    vi.spyOn(apiClient.devices, 'getTypedDevices').mockResolvedValue([CAP_DEVICE])
    vi.spyOn(apiClient.scenes, 'list').mockResolvedValue([])

    useAuthStore.setState({ status: 'authenticated', user: buildUser() })

    const onSubmit = vi.fn()
    const user = setupUser()
    render(<AutomationForm isPending={false} onCancel={() => {}} onSubmit={onSubmit} />)

    await user.type(await screen.findByRole('textbox', { name: /^name/i }), 'Half-filled target')
    await user.click(getComboboxAt(1))
    await user.click(await screen.findByRole('option', { name: 'Required-Input Workflow' }))

    await user.click(getComboboxAt(2))
    await user.click(await screen.findByRole('option', { name: 'Lamp' }))

    await user.click(screen.getByRole('button', { name: /create automation/i }))

    const error = await screen.findByTestId('automation-required-parameters-error')
    expect(error).toHaveTextContent(/target/i)
    expect(onSubmit).not.toHaveBeenCalled()

    await user.click(getComboboxAt(3))
    await user.click(await screen.findByRole('option', { name: 'Brightness' }))
    await user.click(screen.getByRole('button', { name: /create automation/i }))

    await waitFor(() => expect(onSubmit).toHaveBeenCalled())
    const submitted = JSON.parse(onSubmit.mock.calls[0]![0].inputParametersJson as string) as Record<string, unknown>
    expect(submitted.target).toEqual({ deviceId: CAP_DEVICE.id, key: 'light.brightness' })
  })

  it('blocks submit on a half-filled optional Property binding until it is unbound', async () => {
    vi.spyOn(apiClient.workflows, 'list').mockResolvedValue([PARAM_WORKFLOW, ...workflowsFixture])
    vi.spyOn(apiClient.workflows, 'get').mockResolvedValue(
      workflowDetailWithParams([{ name: 'target', displayName: 'Target', type: 'Property<Number>', isRequired: false }]),
    )
    vi.spyOn(apiClient.automationFolders, 'list').mockResolvedValue(automationFoldersFixture)
    vi.spyOn(apiClient.triggerTypes, 'list').mockResolvedValue(triggerTypesFixture)
    vi.spyOn(apiClient.geofences, 'list').mockResolvedValue(geofencesFixture)
    vi.spyOn(apiClient.devices, 'getTypedDevices').mockResolvedValue([CAP_DEVICE])
    vi.spyOn(apiClient.scenes, 'list').mockResolvedValue([])
    useAuthStore.setState({ status: 'authenticated', user: buildUser() })
    const existingAutomation = {
      id: '88888888-8888-4888-8888-888888888888',
      name: 'Half-filled optional',
      description: null,
      folderId: null,
      workflowId: PARAM_WORKFLOW.id,
      workflowName: PARAM_WORKFLOW.name,
      isEnabled: true,
      isSwitchedOn: true,
      holds: [],
      isDebugMode: false,
      createdByUserId: buildUser().id,
      createdAtUtc: '2026-06-09T00:00:00Z',
      updatedAtUtc: '2026-06-09T00:00:00Z',
      inputParametersJson: JSON.stringify({ target: { deviceId: CAP_DEVICE.id, key: '' } }),
      triggers: [],
    } as unknown as AutomationResponse

    const onSubmit = vi.fn()
    const user = setupUser()
    render(<AutomationForm existingAutomation={existingAutomation} isPending={false} onCancel={() => {}} onSubmit={onSubmit} />)

    await screen.findByText('Target (device)', { selector: 'label' })
    await user.click(screen.getByRole('button', { name: /update automation/i }))
    expect(await screen.findByTestId('automation-required-parameters-error')).toHaveTextContent(/target/i)
    expect(onSubmit).not.toHaveBeenCalled()

    await user.click(screen.getByRole('combobox', { name: /Target \(device\)/ }))
    await user.click(await screen.findByRole('option', { name: 'None' }))
    await user.click(screen.getByRole('button', { name: /update automation/i }))

    await waitFor(() => expect(onSubmit).toHaveBeenCalled())
    const submitted = JSON.parse(onSubmit.mock.calls[0]![0].inputParametersJson as string) as Record<string, unknown>
    expect(submitted).not.toHaveProperty('target')
  })

  it('blocks submit while the declared parameters are still loading', async () => {
    vi.spyOn(apiClient.workflows, 'list').mockResolvedValue([PARAM_WORKFLOW, ...workflowsFixture])
    vi.spyOn(apiClient.workflows, 'get').mockReturnValue(new Promise<WorkflowResponse>(() => {}))
    vi.spyOn(apiClient.automationFolders, 'list').mockResolvedValue(automationFoldersFixture)
    vi.spyOn(apiClient.triggerTypes, 'list').mockResolvedValue(triggerTypesFixture)
    vi.spyOn(apiClient.geofences, 'list').mockResolvedValue(geofencesFixture)
    vi.spyOn(apiClient.devices, 'getTypedDevices').mockResolvedValue([])
    vi.spyOn(apiClient.scenes, 'list').mockResolvedValue([])

    useAuthStore.setState({ status: 'authenticated', user: buildUser() })

    const onSubmit = vi.fn()
    const user = setupUser()
    render(<AutomationForm isPending={false} onCancel={() => {}} onSubmit={onSubmit} />)

    await user.type(await screen.findByRole('textbox', { name: /^name/i }), 'Too fast')
    await user.click(getComboboxAt(1))
    await user.click(await screen.findByRole('option', { name: 'Required-Input Workflow' }))

    await user.click(screen.getByRole('button', { name: /create automation/i }))

    const error = await screen.findByTestId('automation-required-parameters-error')
    expect(error).toHaveTextContent(/loading/i)
    expect(onSubmit).not.toHaveBeenCalled()
  })

  it('clears the required-input error when switching to a different workflow', async () => {
    const OTHER_PARAM_WORKFLOW: WorkflowSummaryResponse = {
      ...PARAM_WORKFLOW,
      id: 'dddd4444-dddd-4ddd-8ddd-dddddddddddd',
      name: 'Other Param Workflow',
    }
    vi.spyOn(apiClient.workflows, 'list').mockResolvedValue([PARAM_WORKFLOW, OTHER_PARAM_WORKFLOW, ...workflowsFixture])
    vi.spyOn(apiClient.workflows, 'get').mockImplementation((id: string) =>
      Promise.resolve(
        id === PARAM_WORKFLOW.id
          ? workflowDetailWithParams([{ name: 'threshold', displayName: 'Threshold', type: 'string', isRequired: true }])
          : workflowDetailWithParams(
              [{ name: 'duration', displayName: 'Duration', type: 'string', isRequired: true }],
              OTHER_PARAM_WORKFLOW.id,
            ),
      ),
    )
    vi.spyOn(apiClient.automationFolders, 'list').mockResolvedValue(automationFoldersFixture)
    vi.spyOn(apiClient.triggerTypes, 'list').mockResolvedValue(triggerTypesFixture)
    vi.spyOn(apiClient.geofences, 'list').mockResolvedValue(geofencesFixture)
    vi.spyOn(apiClient.devices, 'getTypedDevices').mockResolvedValue([])
    vi.spyOn(apiClient.scenes, 'list').mockResolvedValue([])

    useAuthStore.setState({ status: 'authenticated', user: buildUser() })

    const user = setupUser()
    render(<AutomationForm isPending={false} onCancel={() => {}} onSubmit={vi.fn()} />)

    await user.type(await screen.findByRole('textbox', { name: /^name/i }), 'Switcher')
    await user.click(getComboboxAt(1))
    await user.click(await screen.findByRole('option', { name: 'Required-Input Workflow' }))
    await screen.findByRole('textbox', { name: /threshold/i })

    await user.click(screen.getByRole('button', { name: /create automation/i }))
    expect(await screen.findByTestId('automation-required-parameters-error')).toBeInTheDocument()

    await user.click(getComboboxAt(1))
    await user.click(await screen.findByRole('option', { name: 'Other Param Workflow' }))

    await waitFor(() => {
      expect(screen.queryByTestId('automation-required-parameters-error')).not.toBeInTheDocument()
    })
  })
})

const CAMERA_DEVICE = {
  ...REMOTE_DEVICE,
  id: '44444444-4444-4444-8444-444444444444',
  friendlyName: 'Driveway Camera',
  deviceType: 'Camera',
  effectiveAccess: {
    deviceId: '44444444-4444-4444-8444-444444444444',
    canView: true,
    canControl: true,
    resolutionSource: 'RolePermissions',
    overrideMode: null,
  },
} as unknown as TypedDeviceSummary

function mockAutomationFormApis() {
  vi.spyOn(apiClient.workflows, 'list').mockResolvedValue(workflowsFixture)
  vi.spyOn(apiClient.automationFolders, 'list').mockResolvedValue(automationFoldersFixture)
  vi.spyOn(apiClient.triggerTypes, 'list').mockResolvedValue(triggerTypesFixture)
  vi.spyOn(apiClient.geofences, 'list').mockResolvedValue(geofencesFixture)
  vi.spyOn(apiClient.devices, 'getTypedDevices').mockResolvedValue([CAMERA_DEVICE, REMOTE_DEVICE])
  useAuthStore.setState({ status: 'authenticated', user: buildUser() })
}

describe('AutomationForm camera triggers', () => {
  it('adds a "Camera — object detected" trigger and persists the plugin config', async () => {
    mockAutomationFormApis()
    const onSubmit = vi.fn()
    const user = setupUser()

    render(<AutomationForm isPending={false} onCancel={() => {}} onSubmit={onSubmit} />)

    await user.type(await screen.findByRole('textbox', { name: /^name/i }), 'Someone in the driveway')
    await user.click(getComboboxAt(1))
    await user.click(await screen.findByRole('option', { name: 'Test Workflow' }))

    await user.click(screen.getByRole('button', { name: /add trigger/i }))
    await user.click(getComboboxAt(2))
    await user.click(await screen.findByRole('option', { name: 'Camera — object detected' }))

    await user.click(getComboboxAt(3))
    await user.click(await screen.findByRole('option', { name: 'Driveway Camera' }))
    expect(
      screen.queryByText('This trigger type has no settings to configure.'),
    ).not.toBeInTheDocument()
    await user.type(screen.getByLabelText('Object class (optional)'), 'person')
    await user.type(screen.getByLabelText('Zone (optional)'), 'driveway')
    await user.type(screen.getByLabelText('Minimum interval between fires (seconds)'), '30')

    await user.click(screen.getByRole('button', { name: /create automation/i }))

    await waitFor(() => expect(onSubmit).toHaveBeenCalled())
    const submitted = onSubmit.mock.calls[0][0]
    expect(submitted.triggers).toHaveLength(1)
    expect(submitted.triggers[0].triggerTypeId).toBe('CameraObjectDetected')
    expect(JSON.parse(submitted.triggers[0].configurationJson)).toEqual({
      deviceId: CAMERA_DEVICE.id,
      objectClass: 'person',
      zone: 'driveway',
      cooldownSeconds: 30,
    })
  })

  it('adds a "Camera — plate recognised" trigger and persists the watched list', async () => {
    mockAutomationFormApis()
    const onSubmit = vi.fn()
    const user = setupUser()

    render(<AutomationForm isPending={false} onCancel={() => {}} onSubmit={onSubmit} />)

    await user.type(await screen.findByRole('textbox', { name: /^name/i }), 'Open the gate')
    await user.click(getComboboxAt(1))
    await user.click(await screen.findByRole('option', { name: 'Test Workflow' }))

    await user.click(screen.getByRole('button', { name: /add trigger/i }))
    await user.click(getComboboxAt(2))
    await user.click(await screen.findByRole('option', { name: 'Camera — plate recognised' }))

    await user.click(getComboboxAt(3))
    await user.click(await screen.findByRole('option', { name: 'Driveway Camera' }))
    await user.type(screen.getByLabelText('Watched plates (one per line)'), 'AB12345{Enter}CD6789')
    expect(
      screen.queryByText('This trigger type has no settings to configure.'),
    ).not.toBeInTheDocument()

    await user.click(screen.getByRole('button', { name: /create automation/i }))

    await waitFor(() => expect(onSubmit).toHaveBeenCalled())
    const submitted = onSubmit.mock.calls[0][0]
    expect(submitted.triggers[0].triggerTypeId).toBe('CameraPlateRecognized')
    expect(JSON.parse(submitted.triggers[0].configurationJson)).toEqual({
      deviceId: CAMERA_DEVICE.id,
      matchMode: 'inList',
      plates: 'AB12345\nCD6789',
    })
  })

  it('adds a "Camera — sound detected" trigger and persists the sound filter', async () => {
    mockAutomationFormApis()
    const onSubmit = vi.fn()
    const user = setupUser()

    render(<AutomationForm isPending={false} onCancel={() => {}} onSubmit={onSubmit} />)

    await user.type(await screen.findByRole('textbox', { name: /^name/i }), 'Baby is crying')
    await user.click(getComboboxAt(1))
    await user.click(await screen.findByRole('option', { name: 'Test Workflow' }))

    await user.click(screen.getByRole('button', { name: /add trigger/i }))
    await user.click(getComboboxAt(2))
    await user.click(await screen.findByRole('option', { name: 'Camera — sound detected' }))

    await user.click(getComboboxAt(3))
    await user.click(await screen.findByRole('option', { name: 'Driveway Camera' }))
    expect(
      screen.queryByText('This trigger type has no settings to configure.'),
    ).not.toBeInTheDocument()
    await user.type(screen.getByLabelText('Sounds (optional)'), 'crying')
    await user.type(screen.getByLabelText('Minimum interval between fires (seconds)'), '60')

    await user.click(screen.getByRole('button', { name: /create automation/i }))

    await waitFor(() => expect(onSubmit).toHaveBeenCalled())
    const submitted = onSubmit.mock.calls[0][0]
    expect(submitted.triggers[0].triggerTypeId).toBe('CameraSoundDetected')
    expect(JSON.parse(submitted.triggers[0].configurationJson)).toEqual({
      deviceId: CAMERA_DEVICE.id,
      soundClass: 'crying',
      cooldownSeconds: 60,
    })
  })

  it('adds a "Camera — motion" trigger, defaults to the started edge and persists the stopped edge', async () => {
    mockAutomationFormApis()
    const onSubmit = vi.fn()
    const user = setupUser()

    render(<AutomationForm isPending={false} onCancel={() => {}} onSubmit={onSubmit} />)

    await user.type(await screen.findByRole('textbox', { name: /^name/i }), 'Driveway motion')
    await user.click(getComboboxAt(1))
    await user.click(await screen.findByRole('option', { name: 'Test Workflow' }))

    await user.click(screen.getByRole('button', { name: /add trigger/i }))
    await user.click(getComboboxAt(2))
    await user.click(await screen.findByRole('option', { name: 'Camera — motion' }))

    await user.click(getComboboxAt(3))
    await user.click(await screen.findByRole('option', { name: 'Driveway Camera' }))
    expect(
      screen.queryByText('This trigger type has no settings to configure.'),
    ).not.toBeInTheDocument()
    expect(getComboboxAt(4)).toHaveTextContent('Motion started')

    await user.click(getComboboxAt(4))
    await user.click(await screen.findByRole('option', { name: 'Motion stopped' }))
    await user.type(screen.getByLabelText('Minimum interval between fires (seconds)'), '30')

    await user.click(screen.getByRole('button', { name: /create automation/i }))

    await waitFor(() => expect(onSubmit).toHaveBeenCalled())
    const submitted = onSubmit.mock.calls[0][0]
    expect(submitted.triggers[0].triggerTypeId).toBe('CameraMotion')
    expect(JSON.parse(submitted.triggers[0].configurationJson)).toEqual({
      deviceId: CAMERA_DEVICE.id,
      edge: 'stopped',
      cooldownSeconds: 30,
    })
  })

  it('round-trips a saved "Camera — motion" trigger through an edit', async () => {
    mockAutomationFormApis()
    const savedConfig = JSON.stringify({ deviceId: CAMERA_DEVICE.id, edge: 'stopped', cooldownSeconds: 45 })
    const existingAutomation = {
      id: '88888888-8888-4888-8888-888888888888',
      name: 'Driveway motion',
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
      inputParametersJson: null,
      triggers: [
        {
          id: '77777777-7777-4777-8777-777777777777',
          triggerTypeId: 'CameraMotion',
          triggerDisplayName: 'Camera — motion',
          configurationJson: savedConfig,
          isEnabled: true,
          createdAtUtc: '2026-06-09T00:00:00Z',
        },
      ],
    } as unknown as AutomationResponse
    const onSubmit = vi.fn()
    const user = setupUser()

    render(
      <AutomationForm
        existingAutomation={existingAutomation}
        isPending={false}
        onCancel={() => {}}
        onSubmit={onSubmit}
      />,
    )

    await waitFor(() => expect(screen.getByLabelText('Minimum interval between fires (seconds)')).toHaveValue(45))
    expect(screen.getByText('Motion stopped')).toBeInTheDocument()

    await user.click(screen.getByRole('button', { name: /update automation/i }))

    await waitFor(() => {
      expect(onSubmit).toHaveBeenCalledWith(expect.objectContaining({
        triggers: [
          { id: '77777777-7777-4777-8777-777777777777', triggerTypeId: 'CameraMotion', configurationJson: savedConfig },
        ],
      }))
    })
  })

  it('keeps "Camera is required" for the save and prints an interval error once', async () => {
    mockAutomationFormApis()
    const onSubmit = vi.fn()
    const user = setupUser()
    const consoleError = vi.spyOn(console, 'error')

    render(<AutomationForm isPending={false} onCancel={() => {}} onSubmit={onSubmit} />)

    await user.type(await screen.findByRole('textbox', { name: /^name/i }), 'Quiet rule')
    await user.click(getComboboxAt(1))
    await user.click(await screen.findByRole('option', { name: 'Test Workflow' }))

    await user.click(screen.getByRole('button', { name: /add trigger/i }))
    await user.click(getComboboxAt(2))
    await user.click(await screen.findByRole('option', { name: 'Camera — motion' }))
    expect(await screen.findByLabelText('Minimum interval between fires (seconds)')).toBeInTheDocument()
    expect(screen.queryByText('Camera is required')).not.toBeInTheDocument()

    await user.click(getComboboxAt(3))
    await user.click(await screen.findByRole('option', { name: 'Driveway Camera' }))
    await user.type(screen.getByLabelText('Minimum interval between fires (seconds)'), '-5')

    expect(consoleError).not.toHaveBeenCalledWith(expect.stringContaining('Maximum update depth'))

    await user.click(screen.getByRole('button', { name: /create automation/i }))

    await waitFor(() => expect(onSubmit).not.toHaveBeenCalled())
    expect(await screen.findAllByText(/Minimum interval must be/)).toHaveLength(1)
  })

  it.each([
    ['motion', 'Camera — motion', 'Blind rule'],
    ['sound', 'Camera — sound detected', 'Deaf rule'],
    ['camera', 'Camera — object detected', 'Cameraless rule'],
  ])('blocks the save when a %s trigger has no camera', async (_kind, triggerLabel, ruleName) => {
    mockAutomationFormApis()
    const onSubmit = vi.fn()
    const user = setupUser()

    render(<AutomationForm isPending={false} onCancel={() => {}} onSubmit={onSubmit} />)

    await user.type(await screen.findByRole('textbox', { name: /^name/i }), ruleName)
    await user.click(getComboboxAt(1))
    await user.click(await screen.findByRole('option', { name: 'Test Workflow' }))

    await user.click(screen.getByRole('button', { name: /add trigger/i }))
    await user.click(getComboboxAt(2))
    await user.click(await screen.findByRole('option', { name: triggerLabel }))

    await user.click(screen.getByRole('button', { name: /create automation/i }))

    expect(await screen.findByText('Camera is required')).toBeInTheDocument()
    expect(onSubmit).not.toHaveBeenCalled()
  })

  it('blocks the save when a plate trigger has a list mode and no plates', async () => {
    mockAutomationFormApis()
    const onSubmit = vi.fn()
    const user = setupUser()

    render(<AutomationForm isPending={false} onCancel={() => {}} onSubmit={onSubmit} />)

    await user.type(await screen.findByRole('textbox', { name: /^name/i }), 'Half-built gate rule')
    await user.click(getComboboxAt(1))
    await user.click(await screen.findByRole('option', { name: 'Test Workflow' }))

    await user.click(screen.getByRole('button', { name: /add trigger/i }))
    await user.click(getComboboxAt(2))
    await user.click(await screen.findByRole('option', { name: 'Camera — plate recognised' }))
    await user.click(getComboboxAt(3))
    await user.click(await screen.findByRole('option', { name: 'Driveway Camera' }))

    await user.click(screen.getByRole('button', { name: /create automation/i }))

    expect(await screen.findByText('Enter at least one plate, one per line.')).toBeInTheDocument()
    expect(onSubmit).not.toHaveBeenCalled()
  })

  it('blocks the save when a camera trigger has an out-of-range confidence', async () => {
    mockAutomationFormApis()
    const onSubmit = vi.fn()
    const user = setupUser()

    render(<AutomationForm isPending={false} onCancel={() => {}} onSubmit={onSubmit} />)

    await user.type(await screen.findByRole('textbox', { name: /^name/i }), 'Percentage mistake')
    await user.click(getComboboxAt(1))
    await user.click(await screen.findByRole('option', { name: 'Test Workflow' }))

    await user.click(screen.getByRole('button', { name: /add trigger/i }))
    await user.click(getComboboxAt(2))
    await user.click(await screen.findByRole('option', { name: 'Camera — object detected' }))
    await user.click(getComboboxAt(3))
    await user.click(await screen.findByRole('option', { name: 'Driveway Camera' }))
    await user.type(screen.getByLabelText(/minimum confidence/i), '73')

    expect(screen.getByRole('button', { name: /create automation/i })).toBeDisabled()
    expect(onSubmit).not.toHaveBeenCalled()
  })
})

describe('AutomationForm trigger match mode', () => {
  function existingWith(
    triggers: { id: string; triggerTypeId: string; configurationJson: string }[],
    triggerMatchMode: 'Any' | 'All',
  ) {
    return {
      id: '99999999-9999-4999-8999-999999999999',
      name: 'Heating',
      description: null,
      folderId: null,
      workflowId: workflowsFixture[0].id,
      workflowName: workflowsFixture[0].name,
      isEnabled: true,
      isSwitchedOn: true,
      holds: [],
      isDebugMode: false,
      createdByUserId: buildUser().id,
      createdAtUtc: '2026-09-10T00:00:00Z',
      updatedAtUtc: '2026-09-10T00:00:00Z',
      inputParametersJson: null,
      triggerMatchMode,
      triggers: triggers.map((t) => ({
        ...t,
        triggerDisplayName: 'Trigger',
        isEnabled: true,
        createdAtUtc: '2026-09-10T00:00:00Z',
      })),
    } as unknown as AutomationResponse
  }

  function mockLists() {
    vi.spyOn(apiClient.workflows, 'list').mockResolvedValue(workflowsFixture)
    vi.spyOn(apiClient.automationFolders, 'list').mockResolvedValue(automationFoldersFixture)
    vi.spyOn(apiClient.triggerTypes, 'list').mockResolvedValue(triggerTypesFixture)
    vi.spyOn(apiClient.geofences, 'list').mockResolvedValue(geofencesFixture)
    vi.spyOn(apiClient.devices, 'getTypedDevices').mockResolvedValue([])
    useAuthStore.setState({ status: 'authenticated', user: buildUser() })
  }

  const CRON_A = { id: 'aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa', triggerTypeId: 'Cron', configurationJson: '{"cronExpression":"0 7 * * *"}' }
  const CRON_B = { id: 'bbbbbbbb-bbbb-4bbb-8bbb-bbbbbbbbbbbb', triggerTypeId: 'Cron', configurationJson: '{"cronExpression":"0 8 * * *"}' }

  it('says that a stored trigger type is gone and saves once another type is chosen', async () => {
    mockLists()
    const onSubmit = vi.fn()
    const user = setupUser()
    const stored = { id: 'cccccccc-cccc-4ccc-8ccc-cccccccccccc', triggerTypeId: 'MqttTopic', configurationJson: '{"topic":"a"}' }

    render(
      <AutomationForm
        existingAutomation={existingWith([stored], 'Any')}
        isPending={false}
        onCancel={() => {}}
        onSubmit={onSubmit}
      />,
    )

    const gone = 'This trigger type does not exist any more. Remove it or choose another one.'
    expect(await screen.findByText(gone)).toBeInTheDocument()

    await user.click(getComboboxAt(2))
    await user.click(await screen.findByRole('option', { name: 'Schedule' }))
    expect(screen.queryByText(gone)).not.toBeInTheDocument()
    await user.click(screen.getByRole('button', { name: /update automation/i }))

    await waitFor(() => expect(onSubmit).toHaveBeenCalledTimes(1))
    expect(onSubmit.mock.calls[0][0].triggers).toEqual([
      expect.objectContaining({ id: stored.id, triggerTypeId: 'Cron' }),
    ])
  })

  it('does not offer the mode before any trigger exists, where there is nothing to combine', async () => {
    mockLists()
    render(
      <AutomationForm
        isPending={false}
        onCancel={() => {}}
        onSubmit={vi.fn()}
      />,
    )

    await waitFor(() => expect(screen.getByRole('button', { name: /add trigger/i })).toBeInTheDocument())
    expect(screen.queryByTestId('trigger-match-mode')).not.toBeInTheDocument()
  })

  it('offers the mode on a single-trigger automation, so it can be found without knowing it exists', async () => {
    mockLists()
    render(
      <AutomationForm
        existingAutomation={existingWith([CRON_A], 'Any')}
        isPending={false}
        onCancel={() => {}}
        onSubmit={vi.fn()}
      />,
    )

    expect(await screen.findByTestId('trigger-match-mode')).toBeInTheDocument()
    expect(screen.getByText(/add a second trigger/i)).toBeInTheDocument()
  })

  it('offers the mode on the new-automation path, after the first Add Trigger click', async () => {
    mockLists()
    const user = setupUser()

    render(
      <AutomationForm
        isPending={false}
        onCancel={() => {}}
        onSubmit={vi.fn()}
      />,
    )

    await user.click(await screen.findByRole('button', { name: /add trigger/i }))

    expect(await screen.findByTestId('trigger-match-mode')).toBeInTheDocument()
  })

  it('offers the mode once a second trigger is present, defaulting to any', async () => {
    mockLists()
    render(
      <AutomationForm
        existingAutomation={existingWith([CRON_A, CRON_B], 'Any')}
        isPending={false}
        onCancel={() => {}}
        onSubmit={vi.fn()}
      />,
    )

    const group = await screen.findByTestId('trigger-match-mode')
    expect(group).toBeInTheDocument()
    expect(screen.getByRole('radio', { name: /any trigger fires/i })).toBeChecked()
  })

  it('stays visible for a stored all-match automation whose set was trimmed to one', async () => {
    mockLists()
    render(
      <AutomationForm
        existingAutomation={existingWith([CRON_A], 'All')}
        isPending={false}
        onCancel={() => {}}
        onSubmit={vi.fn()}
      />,
    )

    expect(await screen.findByTestId('trigger-match-mode')).toBeInTheDocument()
    expect(screen.getByRole('radio', { name: /all of them hold/i })).toBeChecked()
  })

  it('submits the chosen mode', async () => {
    mockLists()
    const onSubmit = vi.fn()
    const user = setupUser()

    render(
      <AutomationForm
        existingAutomation={existingWith([CRON_A, CRON_B], 'Any')}
        isPending={false}
        onCancel={() => {}}
        onSubmit={onSubmit}
      />,
    )

    await user.click(await screen.findByRole('radio', { name: /all of them hold/i }))
    await user.click(screen.getByRole('button', { name: /update automation/i }))

    await waitFor(() => {
      expect(onSubmit).toHaveBeenCalledWith(expect.objectContaining({ triggerMatchMode: 'All' }))
    })
  })

  it('round-trips a stored all-match automation unchanged', async () => {
    mockLists()
    const onSubmit = vi.fn()
    const user = setupUser()

    render(
      <AutomationForm
        existingAutomation={existingWith([CRON_A, CRON_B], 'All')}
        isPending={false}
        onCancel={() => {}}
        onSubmit={onSubmit}
      />,
    )

    await user.click(await screen.findByRole('button', { name: /update automation/i }))

    await waitFor(() => {
      expect(onSubmit).toHaveBeenCalledWith(expect.objectContaining({ triggerMatchMode: 'All' }))
    })
  })
})


describe('AutomationForm helper state-change trigger', () => {
  const GUESTS_HELPER_ID = 'abababab-abab-4bab-8bab-abababababab'
  const HELPER_TRIGGER = {
    id: 'eeeeeeee-eeee-4eee-8eee-eeeeeeeeeeee',
    triggerTypeId: 'StateChange',
    configurationJson: JSON.stringify({ helperId: GUESTS_HELPER_ID, capabilityKey: 'value', toValue: '5' }),
    triggerDisplayName: 'Trigger',
    isEnabled: true,
    createdAtUtc: '2026-11-18T00:00:00Z',
  }
  const existing = {
    id: '99999999-9999-4999-8999-999999999997',
    name: 'Full house',
    description: null,
    folderId: null,
    workflowId: workflowsFixture[0].id,
    workflowName: workflowsFixture[0].name,
    isEnabled: true,
    isSwitchedOn: true,
    holds: [],
    isDebugMode: false,
    createdByUserId: buildUser().id,
    createdAtUtc: '2026-11-18T00:00:00Z',
    updatedAtUtc: '2026-11-18T00:00:00Z',
    inputParametersJson: null,
    triggerMatchMode: 'Any',
    triggers: [HELPER_TRIGGER],
  } as unknown as AutomationResponse

  it('opens a helper-based trigger, edits its value and saves it on the same helper', async () => {
    mockStateChangeFormApis()
    vi.spyOn(apiClient.helpers, 'list').mockResolvedValue([
      {
        id: GUESTS_HELPER_ID,
        type: 'Counter',
        name: 'guests',
        displayName: 'Guests',
        valueJson: '3',
        configJson: '{}',
        attachedToLogicalDeviceId: null,
        createdAtUtc: '2026-11-18T00:00:00Z',
        updatedAtUtc: '2026-11-18T00:00:00Z',
      },
    ])
    const onSubmit = vi.fn()
    const user = setupUser()

    render(<AutomationForm existingAutomation={existing} isPending={false} onCancel={() => {}} onSubmit={onSubmit} />)

    const value = await findEnabled(() => screen.getByRole('textbox', { name: 'To state' }))
    expect(value).toHaveValue('5')
    await user.clear(value)
    await user.type(value, '8')
    await user.click(screen.getByRole('button', { name: /update automation/i }))

    await waitFor(() => expect(onSubmit).toHaveBeenCalledTimes(1))
    const trigger = onSubmit.mock.calls[0][0].triggers[0]
    expect(trigger.id).toBe(HELPER_TRIGGER.id)
    expect(JSON.parse(trigger.configurationJson)).toEqual({ helperId: GUESTS_HELPER_ID, capabilityKey: 'value', toValue: '8' })
  })
})

describe('AutomationForm number trigger values', () => {
  const STATE_CHANGE = {
    id: 'dddddddd-dddd-4ddd-8ddd-dddddddddddd',
    triggerTypeId: 'StateChange',
    configurationJson: JSON.stringify({ deviceId: CAP_DEVICE.id, canonicalCapabilityKey: 'light.brightness', fromValue: null, toValue: '21.5.1' }),
    triggerDisplayName: 'Trigger',
    isEnabled: true,
    createdAtUtc: '2026-09-10T00:00:00Z',
  }
  const existing = {
    id: '99999999-9999-4999-8999-999999999998',
    name: 'Dimmed',
    description: null,
    folderId: null,
    workflowId: workflowsFixture[0].id,
    workflowName: workflowsFixture[0].name,
    isEnabled: true,
    isSwitchedOn: true,
    holds: [],
    isDebugMode: false,
    createdByUserId: buildUser().id,
    createdAtUtc: '2026-09-10T00:00:00Z',
    updatedAtUtc: '2026-09-10T00:00:00Z',
    inputParametersJson: null,
    triggerMatchMode: 'Any',
    triggers: [STATE_CHANGE],
  } as unknown as AutomationResponse

  it('flags an unreadable stored value and refuses to save until it reads as a number', async () => {
    vi.spyOn(apiClient.workflows, 'list').mockResolvedValue(workflowsFixture)
    vi.spyOn(apiClient.automationFolders, 'list').mockResolvedValue(automationFoldersFixture)
    vi.spyOn(apiClient.triggerTypes, 'list').mockResolvedValue(triggerTypesFixture)
    vi.spyOn(apiClient.geofences, 'list').mockResolvedValue(geofencesFixture)
    vi.spyOn(apiClient.devices, 'getTypedDevices').mockResolvedValue([CAP_DEVICE])
    useAuthStore.setState({ status: 'authenticated', user: buildUser() })
    const onSubmit = vi.fn()
    const user = setupUser()

    render(<AutomationForm existingAutomation={existing} isPending={false} onCancel={() => {}} onSubmit={onSubmit} />)

    expect(await screen.findByText('Enter a number, e.g. 1.5 or 1,5')).toBeInTheDocument()
    const value = screen.getByRole('textbox', { name: 'To state' })
    expect(value).toHaveValue('')
    await waitFor(() => expect(screen.getByRole('button', { name: /update automation/i })).toBeDisabled())

    await user.clear(value)
    await user.type(value, '21,5')
    await waitFor(() => expect(screen.getByRole('button', { name: /update automation/i })).toBeEnabled())
    await user.click(screen.getByRole('button', { name: /update automation/i }))

    await waitFor(() => expect(onSubmit).toHaveBeenCalledTimes(1))
    const trigger = onSubmit.mock.calls[0][0].triggers[0]
    expect(JSON.parse(trigger.configurationJson).toValue).toBe('21.5')
  })
})

const TEXT_CAP_DEVICE = {
  ...CAP_DEVICE,
  id: 'cccc4444-cccc-4ccc-8ccc-cccccccccccc',
  friendlyName: 'Display',
  effectiveAccess: { ...CAP_DEVICE.effectiveAccess, deviceId: 'cccc4444-cccc-4ccc-8ccc-cccccccccccc' },
  availabilityDescriptor: {
    deviceType: 'Light',
    capabilities: [{ key: 'light.effect', kind: 'Text', controllable: true, label: 'Effect' }],
  },
} as unknown as TypedDeviceSummary

function mockStateChangeFormApis() {
  vi.spyOn(apiClient.workflows, 'list').mockResolvedValue(workflowsFixture)
  vi.spyOn(apiClient.automationFolders, 'list').mockResolvedValue(automationFoldersFixture)
  vi.spyOn(apiClient.triggerTypes, 'list').mockResolvedValue(triggerTypesFixture)
  vi.spyOn(apiClient.geofences, 'list').mockResolvedValue(geofencesFixture)
  vi.spyOn(apiClient.devices, 'getTypedDevices').mockResolvedValue([CAP_DEVICE, TEXT_CAP_DEVICE])
  useAuthStore.setState({ status: 'authenticated', user: buildUser() })
}

describe('AutomationForm state-change trigger target', () => {
  async function fillNameAndWorkflow(user: ReturnType<typeof setupUser>) {
    await user.type(await screen.findByRole('textbox', { name: /^name/i }), 'Bright lamp')
    await user.click(getComboboxAt(1))
    await user.click(await screen.findByRole('option', { name: 'Test Workflow' }))
  }

  async function addStateChangeTrigger(user: ReturnType<typeof setupUser>, triggerIndex: number) {
    await user.click(screen.getByRole('button', { name: /add trigger/i }))
    await user.click(getComboboxAt(2 + triggerIndex * 5))
    await user.click(await screen.findByRole('option', { name: 'State Change' }))
  }

  async function chooseDeviceAndCapability(user: ReturnType<typeof setupUser>, device: string, capability: string) {
    await user.click(getComboboxAt(3))
    await user.click(await screen.findByRole('option', { name: device }))
    await user.click(getComboboxAt(4))
    await user.click(await screen.findByRole('option', { name: capability }))
  }

  async function addStateChangeOnLampBrightness(user: ReturnType<typeof setupUser>) {
    await fillNameAndWorkflow(user)
    await addStateChangeTrigger(user, 0)
    await chooseDeviceAndCapability(user, 'Lamp', 'Brightness')
  }

  it('keeps an empty To state from being sent and shows it on the field, then saves once it is filled', async () => {
    mockStateChangeFormApis()
    const onSubmit = vi.fn()
    const user = setupUser()

    render(<AutomationForm isPending={false} onCancel={() => {}} onSubmit={onSubmit} />)
    await addStateChangeOnLampBrightness(user)

    const toState = screen.getByRole('textbox', { name: 'To state' })
    expect(toState).toBeRequired()
    expect(screen.queryByText('To state is required')).not.toBeInTheDocument()

    await user.click(screen.getByRole('button', { name: /create automation/i }))

    expect(await screen.findAllByText('To state is required')).toHaveLength(1)
    expect(onSubmit).not.toHaveBeenCalled()

    await user.type(toState, '80')
    await waitFor(() => expect(screen.queryByText('To state is required')).not.toBeInTheDocument())
    await user.click(screen.getByRole('button', { name: /create automation/i }))

    await waitFor(() => expect(onSubmit).toHaveBeenCalledTimes(1))
    const trigger = onSubmit.mock.calls[0][0].triggers[0]
    expect(trigger.triggerTypeId).toBe('StateChange')
    expect(JSON.parse(trigger.configurationJson)).toEqual({
      deviceId: CAP_DEVICE.id,
      canonicalCapabilityKey: 'light.brightness',
      toValue: '80',
    })
  })

  it('refuses a blank To state', async () => {
    mockStateChangeFormApis()
    const onSubmit = vi.fn()
    const user = setupUser()

    render(<AutomationForm isPending={false} onCancel={() => {}} onSubmit={onSubmit} />)
    await fillNameAndWorkflow(user)
    await addStateChangeTrigger(user, 0)
    await chooseDeviceAndCapability(user, 'Display', 'Effect')
    await user.type(screen.getByRole('textbox', { name: 'To state' }), '   ')
    await user.click(screen.getByRole('button', { name: /create automation/i }))

    expect(await screen.findAllByText('To state is required')).toHaveLength(1)
    expect(onSubmit).not.toHaveBeenCalled()
  })

  it('names the missing device rather than the value it cannot take yet', async () => {
    mockStateChangeFormApis()
    const onSubmit = vi.fn()
    const user = setupUser()

    render(<AutomationForm isPending={false} onCancel={() => {}} onSubmit={onSubmit} />)
    await fillNameAndWorkflow(user)
    await addStateChangeTrigger(user, 0)
    await user.click(screen.getByRole('button', { name: /create automation/i }))

    expect(await screen.findByText('Device or helper is required')).toBeInTheDocument()
    expect(screen.queryByText('To state is required')).not.toBeInTheDocument()
    expect(onSubmit).not.toHaveBeenCalled()
  })

  it('does not flag a trigger added after a failed save until the next save', async () => {
    mockStateChangeFormApis()
    const user = setupUser()

    render(<AutomationForm isPending={false} onCancel={() => {}} onSubmit={vi.fn()} />)
    await addStateChangeOnLampBrightness(user)
    await user.clear(screen.getByRole('textbox', { name: /^name/i }))
    await user.click(screen.getByRole('button', { name: /create automation/i }))
    expect(await screen.findAllByText('To state is required')).toHaveLength(1)

    await addStateChangeTrigger(user, 1)
    await user.click(getComboboxAt(8))
    await user.click(await screen.findByRole('option', { name: 'Lamp' }))
    await user.click(getComboboxAt(9))
    await user.click(await screen.findByRole('option', { name: 'Brightness' }))
    expect(screen.getAllByRole('textbox', { name: 'To state' })).toHaveLength(2)
    expect(screen.getAllByText('To state is required')).toHaveLength(1)

    await user.click(screen.getByRole('button', { name: /create automation/i }))
    await waitFor(() => expect(screen.getAllByText('To state is required')).toHaveLength(2))
  })

  it('loads a saved trigger without an error and refuses the update once its value is cleared', async () => {
    mockStateChangeFormApis()
    const onSubmit = vi.fn()
    const user = setupUser()
    const existing = {
      id: '99999999-9999-4999-8999-999999999997',
      name: 'Bright lamp',
      description: null,
      folderId: null,
      workflowId: workflowsFixture[0].id,
      workflowName: workflowsFixture[0].name,
      isEnabled: true,
      isSwitchedOn: true,
      holds: [],
      isDebugMode: false,
      createdByUserId: buildUser().id,
      createdAtUtc: '2026-09-10T00:00:00Z',
      updatedAtUtc: '2026-09-10T00:00:00Z',
      inputParametersJson: null,
      triggerMatchMode: 'Any',
      triggers: [{
        id: 'eeeeeeee-eeee-4eee-8eee-eeeeeeeeeeee',
        triggerTypeId: 'StateChange',
        configurationJson: JSON.stringify({ deviceId: CAP_DEVICE.id, canonicalCapabilityKey: 'light.brightness', toValue: '30' }),
        triggerDisplayName: 'Trigger',
        isEnabled: true,
        createdAtUtc: '2026-09-10T00:00:00Z',
      }],
    } as unknown as AutomationResponse

    render(<AutomationForm existingAutomation={existing} isPending={false} onCancel={() => {}} onSubmit={onSubmit} />)

    expect(await screen.findByText('Lamp')).toBeInTheDocument()
    const toState = screen.getByRole('textbox', { name: 'To state' })
    expect(toState).toHaveValue('30')
    expect(screen.queryByText('To state is required')).not.toBeInTheDocument()

    await user.clear(toState)
    await user.click(screen.getByRole('button', { name: /update automation/i }))

    expect(await screen.findAllByText('To state is required')).toHaveLength(1)
    expect(onSubmit).not.toHaveBeenCalled()
  })
})

describe('AutomationForm saving a held automation without an edit', () => {
  it.each([
    { declared: 'one other input', params: [{ name: 'lamp', displayName: 'Lamp', type: 'string', isRequired: true }] },
    { declared: 'no input', params: [] },
  ])('sends the stored inputs when the workflow now declares $declared', async ({ params }) => {
    const workflow = { ...PARAM_WORKFLOW, hasInputParameters: params.length > 0 }
    vi.spyOn(apiClient.workflows, 'list').mockResolvedValue([workflow])
    vi.spyOn(apiClient.workflows, 'get').mockResolvedValue(workflowDetailWithParams(params))
    vi.spyOn(apiClient.automationFolders, 'list').mockResolvedValue(automationFoldersFixture)
    vi.spyOn(apiClient.triggerTypes, 'list').mockResolvedValue(triggerTypesFixture)
    vi.spyOn(apiClient.geofences, 'list').mockResolvedValue(geofencesFixture)
    vi.spyOn(apiClient.devices, 'getTypedDevices').mockResolvedValue([])
    vi.spyOn(apiClient.scenes, 'list').mockResolvedValue([])

    useAuthStore.setState({ status: 'authenticated', user: buildUser() })

    const stored = JSON.stringify({ lamp: 'hall', level: 4 })
    const existingAutomation = {
      id: '99999999-9999-4999-8999-999999999999',
      name: 'Hall light',
      description: null,
      folderId: null,
      workflowId: workflow.id,
      workflowName: workflow.name,
      isEnabled: false,
      isSwitchedOn: true,
      holds: [{ reason: 'workflow inputs changed', detail: null, placedAtUtc: '2026-04-12T10:00:00Z' }],
      isDebugMode: false,
      createdByUserId: buildUser().id,
      createdAtUtc: '2026-04-12T10:00:00Z',
      updatedAtUtc: '2026-04-12T10:00:00Z',
      inputParametersJson: stored,
      triggers: [],
    } as unknown as AutomationResponse

    const onSubmit = vi.fn()
    const user = setupUser()
    render(
      <AutomationForm
        existingAutomation={existingAutomation}
        isPending={false}
        onCancel={() => {}}
        onSubmit={onSubmit}
      />,
    )

    if (params.length > 0) await screen.findByRole('textbox', { name: /lamp/i })
    await user.click(await findEnabled(() => screen.getByRole('button', { name: /update automation/i })))

    await waitFor(() => expect(onSubmit).toHaveBeenCalledWith(expect.objectContaining({ inputParametersJson: stored })))
  })
})
