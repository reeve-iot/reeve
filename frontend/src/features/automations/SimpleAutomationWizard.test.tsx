import { screen, waitFor, within } from '@testing-library/react'
import { setupUser } from '../../test/userEvent'
import { afterEach, describe, expect, it, vi } from 'vitest'
import { apiClient } from '../../lib/api'
import { ApiError } from '../../lib/http'
import { queryClient } from '../../lib/queryClient'
import { render } from '../../test/render'
import { SimpleAutomationWizard } from './SimpleAutomationWizard'
import { buildUser } from '../../test/fixtures'
import { useAuthStore } from '../auth/authStore'
import { CapabilityKind, CanonicalDeviceType } from '../../contracts/capabilityAvailability'
import type { TypedDeviceSummary } from '../../contracts/typedDeviceContracts'
import type { CreateWorkflowResponse, WorkflowResponse } from '../../contracts/automationContracts'
import { describeStoredDocumentFault, readStoredDefinitionText } from '@reeve-iot/workflow-core'
import type { WorkflowDefinition } from '@reeve-iot/workflow-core'
import { resetWorkflowEditorStore, useWorkflowEditorStore } from './workflow-editor/store/workflowEditorStore'
import { SEEDED_BLOCK_TYPES } from '../../test/seededBlockTypes'

function readWizardDefinition(text: string): WorkflowDefinition {
  const read = readStoredDefinitionText(text)
  if (!read.ok) throw new Error(describeStoredDocumentFault(read.fault))
  return read.definition
}

function publishedCreateAnswer(workflow: WorkflowResponse): CreateWorkflowResponse {
  return {
    workflow,
    outcome: 'Published',
    versionId: '99999999-0000-4000-8000-000000000001',
    versionNumber: 1,
    diagnostics: [],
    versionPublished: true,
    publishDeferred: false,
    droppedSecrets: [],
  }
}

const LIGHT_ID = '11111111-1111-4111-8111-111111111111'

const CANONICAL_LIGHT: TypedDeviceSummary = {
  id: LIGHT_ID,
  sourceId: 'src-light',
  friendlyName: 'Kitchen Light',
  deviceType: 'Light',
  roomId: null,
  roomName: null,
  availability: 'Online',
  capturedAtUtc: null,
  lastSeenAtUtc: null,
  freshness: 'Fresh',
  isControllable: true,
  capabilities: [],
  effectiveAccess: { deviceId: LIGHT_ID, canView: true, canControl: true, resolutionSource: 'RolePermissions', overrideMode: null },
  unmappedProperties: [],
  availabilityDescriptor: {
    deviceType: CanonicalDeviceType.Light,
    capabilities: [{ key: 'light.isOn', kind: CapabilityKind.Toggle, controllable: true, label: 'On' }],
  },
} as TypedDeviceSummary

const OUTLET_ID = '22222222-2222-4222-8222-222222222222'

const CANONICAL_OUTLET: TypedDeviceSummary = {
  ...CANONICAL_LIGHT,
  id: OUTLET_ID,
  friendlyName: 'Balcony Outlet',
  deviceType: 'Outlet',
  effectiveAccess: { deviceId: OUTLET_ID, canView: true, canControl: true, resolutionSource: 'RolePermissions', overrideMode: null },
  availabilityDescriptor: {
    deviceType: CanonicalDeviceType.Outlet,
    capabilities: [
      {
        key: 'outlet.channels',
        kind: CapabilityKind.Channel,
        controllable: true,
        label: 'Channels',
        channels: [{ number: 1, sourceId: 'one', label: 'State', controllable: true }, { number: 2, sourceId: 'two', label: 'State', controllable: true }],
      },
    ],
  },
} as TypedDeviceSummary

const MULTI_KIND_LIGHT = {
  ...CANONICAL_LIGHT,
  availabilityDescriptor: {
    deviceType: CanonicalDeviceType.Light,
    capabilities: [
      { key: 'light.isOn', kind: CapabilityKind.Toggle, controllable: true, label: 'On' },
      { key: 'light.brightness', kind: CapabilityKind.Number, controllable: true, label: 'Brightness', min: 0, max: 100 },
      { key: 'light.rooms', kind: CapabilityKind.TokenSet, controllable: true, label: 'Rooms', allowedTokens: ['kitchen', 'hall'] },
      { key: 'light.effect', kind: CapabilityKind.Enum, controllable: true, label: 'Effect', allowedTokens: ['none'] },
    ],
  },
} as TypedDeviceSummary

const VACUUM_ID = '33333333-3333-4333-8333-333333333333'

const CANONICAL_VACUUM = {
  ...CANONICAL_LIGHT,
  id: VACUUM_ID,
  friendlyName: 'Hall Vacuum',
  deviceType: 'Vacuum',
  effectiveAccess: { deviceId: VACUUM_ID, canView: true, canControl: true, resolutionSource: 'RolePermissions', overrideMode: null },
  availabilityDescriptor: {
    deviceType: CanonicalDeviceType.Vacuum,
    capabilities: [
      { key: 'vacuum.selectedAreas', kind: CapabilityKind.TokenSet, controllable: true, label: 'Areas', allowedTokens: ['kitchen', 'hall'] },
    ],
  },
} as TypedDeviceSummary

afterEach(() => {
  vi.restoreAllMocks()
  queryClient.clear()
})

function getComboboxAt(index: number) {
  return screen.getAllByRole('combobox')[index]
}

async function selectFromCombobox(user: ReturnType<typeof setupUser>, index: number, optionName: string) {
  await user.click(getComboboxAt(index))
  const listbox = await screen.findByRole('listbox')
  await within(listbox).findByRole('option', { name: optionName })
  await within(listbox).getByRole('option', { name: optionName }).click()
  await waitFor(() => expect(screen.queryByRole('listbox')).not.toBeInTheDocument())
}

async function driveWizardToFinish(
  user: ReturnType<typeof setupUser>,
  {
    deviceName = 'Kitchen Light',
    capabilityName = 'On',
    toState = 'True',
    actionDeviceName = deviceName,
    actionCapabilityName = 'On',
    actionValue = 'On',
  }: {
    deviceName?: string
    capabilityName?: string
    toState?: string
    actionDeviceName?: string
    actionCapabilityName?: string
    actionValue?: string
  } = {},
) {
  await user.type(screen.getByRole('textbox', { name: /automation name/i }), 'Lights on')
  await user.click(screen.getByRole('button', { name: /next/i }))

  await selectFromCombobox(user, 0, 'Device state change')
  await selectFromCombobox(user, 1, deviceName)
  await selectFromCombobox(user, 2, capabilityName)
  await selectFromCombobox(user, 5, toState)
  await user.click(screen.getByRole('button', { name: /next/i }))

  await selectFromCombobox(user, 0, actionDeviceName)
  await selectFromCombobox(user, 1, actionCapabilityName)
  await selectFromCombobox(user, 2, actionValue)
}

describe('SimpleAutomationWizard', () => {
  it('emits a SetProperty node with its target and value as literals from the descriptor-driven picker', async () => {
    vi.spyOn(apiClient.devices, 'getTypedDevices').mockResolvedValue([CANONICAL_LIGHT])

    const createWorkflowMock = vi.spyOn(apiClient.workflows, 'create').mockResolvedValue(publishedCreateAnswer({
      id: 'workflow-123',
      name: 'Test Workflow',
      description: null,
      hostMetadata: null,
      definitionJson: '{}',
      inputParametersJson: null,
      outputParametersJson: null,
      hasImportWarnings: false,
      revision: 3,
      importWarningsJson: null,
      createdByUserId: buildUser().id,
      createdAtUtc: new Date().toISOString(),
      updatedAtUtc: new Date().toISOString(),
      mode: 'Single',
      maxConcurrentRuns: 1,
      maxQueuedRuns: 10,
      overflowBehavior: 'Drop',
    }))

    const createAutomationMock = vi.spyOn(apiClient.automations, 'create').mockResolvedValue({
      id: 'automation-123',
      name: 'Test Automation',
      description: null,
      folderId: null,
      workflowId: 'workflow-123',
      workflowName: 'Test Workflow',
      isEnabled: true,
      isDebugMode: false,
      createdByUserId: buildUser().id,
      createdAtUtc: new Date().toISOString(),
      updatedAtUtc: new Date().toISOString(),
      inputParametersJson: null,
      triggers: [],
    })

    useAuthStore.setState({ status: 'authenticated', user: buildUser() })
    const user = setupUser()

    const onSuccess = vi.fn()
    render(<SimpleAutomationWizard onCancel={vi.fn()} onSuccess={onSuccess} />)

    await driveWizardToFinish(user)

    const finishBtn = screen.getByRole('button', { name: /finish/i })
    expect(finishBtn).not.toBeDisabled()
    await user.click(finishBtn)

    await waitFor(() => {
      expect(createWorkflowMock).toHaveBeenCalled()
      const definition = readWizardDefinition(createWorkflowMock.mock.calls[0][0].definitionJson)
      expect(definition.nodes).toHaveLength(3)
      const setNode = definition.nodes[1]!
      expect(setNode.blockTypeId).toBe('SetProperty')
      expect(setNode.typeArguments).toEqual({ T: 'Boolean' })
      expect(setNode.configuration).toEqual({})
      expect(definition.edges).toEqual([
        {
          id: 'c-in-act',
          sourceNodeId: '__workflow_input__',
          targetNodeId: 'act',
          mappings: {
            Target: { type: 'literal', literalValue: { deviceId: LIGHT_ID, key: 'light.isOn' } },
            Value: { type: 'literal', literalValue: true },
          },
        },
        { id: 'c-act-out', sourceNodeId: 'act', targetNodeId: 'out', mappings: {} },
      ])
      expect(createAutomationMock).toHaveBeenCalled()
    })
    await waitFor(() => expect(onSuccess).toHaveBeenCalledWith(expect.objectContaining({ name: 'Test Automation' })))
  })

  it('emits a per-gang SetProperty target and trigger for a multi-gang outlet', async () => {
    vi.spyOn(apiClient.devices, 'getTypedDevices').mockResolvedValue([CANONICAL_OUTLET])

    const createWorkflowMock = vi.spyOn(apiClient.workflows, 'create').mockResolvedValue(publishedCreateAnswer({
      id: 'workflow-123',
      name: 'Test Workflow',
      description: null,
      hostMetadata: null,
      definitionJson: '{}',
      inputParametersJson: null,
      outputParametersJson: null,
      hasImportWarnings: false,
      revision: 3,
      importWarningsJson: null,
      createdByUserId: buildUser().id,
      createdAtUtc: new Date().toISOString(),
      updatedAtUtc: new Date().toISOString(),
      mode: 'Single',
      maxConcurrentRuns: 1,
      maxQueuedRuns: 10,
      overflowBehavior: 'Drop',
    }))

    const createAutomationMock = vi.spyOn(apiClient.automations, 'create').mockResolvedValue({
      id: 'automation-123',
      name: 'Test Automation',
      description: null,
      folderId: null,
      workflowId: 'workflow-123',
      workflowName: 'Test Workflow',
      isEnabled: true,
      isDebugMode: false,
      createdByUserId: buildUser().id,
      createdAtUtc: new Date().toISOString(),
      updatedAtUtc: new Date().toISOString(),
      inputParametersJson: null,
      triggers: [],
    })

    useAuthStore.setState({ status: 'authenticated', user: buildUser() })
    const user = setupUser()

    render(<SimpleAutomationWizard onCancel={vi.fn()} onSuccess={vi.fn()} />)

    await driveWizardToFinish(user, {
      deviceName: 'Balcony Outlet',
      capabilityName: 'Channel 2',
      actionCapabilityName: 'Channel 1',
    })

    const finishBtn = screen.getByRole('button', { name: /finish/i })
    expect(finishBtn).not.toBeDisabled()
    await user.click(finishBtn)

    await waitFor(() => {
      expect(createWorkflowMock).toHaveBeenCalled()
      const definition = readWizardDefinition(createWorkflowMock.mock.calls[0][0].definitionJson)
      const setNode = definition.nodes[1]!
      expect(setNode.blockTypeId).toBe('SetProperty')
      expect(setNode.typeArguments).toEqual({ T: 'Boolean' })
      expect(definition.edges[0]!.mappings).toEqual({
        Target: { type: 'literal', literalValue: { deviceId: OUTLET_ID, key: 'outlet.channels[1].isOn' } },
        Value: { type: 'literal', literalValue: true },
      })

      expect(createAutomationMock).toHaveBeenCalled()
      const triggerConfig = JSON.parse(createAutomationMock.mock.calls[0][0].triggers[0].configurationJson)
      expect(triggerConfig.canonicalCapabilityKey).toBe('outlet.channels[2].isOn')
      expect(triggerConfig.toValue).toBe('true')
    })
  })

  it.each([
    ['Kitchen Light', 'Brightness', 'Number', async (user: ReturnType<typeof setupUser>) => {
      await user.type(screen.getByRole('textbox', { name: /command value/i }), '42')
    }, 42],
    ['Hall Vacuum', 'Areas', 'Collection<String>', async (user: ReturnType<typeof setupUser>) => {
      await user.click(screen.getByTestId('wizard-tokenset-token-kitchen'))
      await user.click(screen.getByTestId('wizard-tokenset-token-hall'))
    }, ['kitchen', 'hall']],
  ] as const)('emits a %s %s action with T %s and the value in its literal form', async (device, capability, argument, enterValue, literal) => {
    vi.spyOn(apiClient.devices, 'getTypedDevices').mockResolvedValue([MULTI_KIND_LIGHT, CANONICAL_VACUUM])
    const createWorkflowMock = vi.spyOn(apiClient.workflows, 'create').mockRejectedValue(new ApiError('stop here', 500))
    useAuthStore.setState({ status: 'authenticated', user: buildUser() })
    const user = setupUser()
    render(<SimpleAutomationWizard onCancel={vi.fn()} onSuccess={vi.fn()} />)

    await user.type(screen.getByRole('textbox', { name: /automation name/i }), 'Kinds')
    await user.click(screen.getByRole('button', { name: /next/i }))
    await selectFromCombobox(user, 1, 'Kitchen Light')
    await selectFromCombobox(user, 2, 'On')
    await selectFromCombobox(user, 5, 'True')
    await user.click(screen.getByRole('button', { name: /next/i }))
    await selectFromCombobox(user, 0, device)
    await selectFromCombobox(user, 1, capability)
    await enterValue(user)
    await user.click(screen.getByRole('button', { name: /finish/i }))

    await waitFor(() => expect(createWorkflowMock).toHaveBeenCalledTimes(1))
    const definition = readWizardDefinition(createWorkflowMock.mock.calls[0]![0].definitionJson)
    expect(definition.nodes[1]!.typeArguments).toEqual({ T: argument })
    expect(definition.edges[0]!.mappings.Value).toEqual({ type: 'literal', literalValue: literal })
  })

  it('creates a comparison trigger with no From state in its configuration', async () => {
    vi.spyOn(apiClient.devices, 'getTypedDevices').mockResolvedValue([MULTI_KIND_LIGHT])
    vi.spyOn(apiClient.workflows, 'create').mockResolvedValue(publishedCreateAnswer({
      id: 'workflow-123',
      name: 'Test Workflow',
      description: null,
      hostMetadata: null,
      definitionJson: '{}',
      inputParametersJson: null,
      outputParametersJson: null,
      hasImportWarnings: false,
      revision: 3,
      importWarningsJson: null,
      createdByUserId: buildUser().id,
      createdAtUtc: new Date().toISOString(),
      updatedAtUtc: new Date().toISOString(),
      mode: 'Single',
      maxConcurrentRuns: 1,
      maxQueuedRuns: 10,
      overflowBehavior: 'Drop',
    }))
    const createAutomationMock = vi.spyOn(apiClient.automations, 'create').mockResolvedValue({
      id: 'automation-123',
      name: 'Bright',
      description: null,
      folderId: null,
      workflowId: 'workflow-123',
      workflowName: 'Test Workflow',
      isEnabled: true,
      isDebugMode: false,
      createdByUserId: buildUser().id,
      createdAtUtc: new Date().toISOString(),
      updatedAtUtc: new Date().toISOString(),
      inputParametersJson: null,
      triggers: [],
    })
    useAuthStore.setState({ status: 'authenticated', user: buildUser() })
    const user = setupUser()
    render(<SimpleAutomationWizard onCancel={vi.fn()} onSuccess={vi.fn()} />)

    await user.type(screen.getByRole('textbox', { name: /automation name/i }), 'Bright')
    await user.click(screen.getByRole('button', { name: /next/i }))
    await selectFromCombobox(user, 1, 'Kitchen Light')
    await selectFromCombobox(user, 2, 'Brightness')
    await selectFromCombobox(user, 4, 'is above (>)')
    await user.type(screen.getByRole('textbox', { name: 'Value' }), '50')
    await user.click(screen.getByRole('button', { name: /next/i }))
    await selectFromCombobox(user, 0, 'Kitchen Light')
    await selectFromCombobox(user, 1, 'On')
    await selectFromCombobox(user, 2, 'On')
    await user.click(screen.getByRole('button', { name: /finish/i }))

    await waitFor(() => expect(createAutomationMock).toHaveBeenCalledTimes(1))
    expect(JSON.parse(createAutomationMock.mock.calls[0]![0].triggers![0]!.configurationJson)).toEqual({
      deviceId: LIGHT_ID,
      canonicalCapabilityKey: 'light.brightness',
      toValue: '50',
      operator: 'gt',
    })
  })

  it('offers only catalogue keys and takes T from the catalogue, not the descriptor', async () => {
    vi.spyOn(apiClient.devices, 'getTypedDevices').mockResolvedValue([MULTI_KIND_LIGHT])
    const createWorkflowMock = vi.spyOn(apiClient.workflows, 'create').mockRejectedValue(new ApiError('stop here', 500))
    useAuthStore.setState({ status: 'authenticated', user: buildUser() })
    const user = setupUser()
    render(<SimpleAutomationWizard onCancel={vi.fn()} onSuccess={vi.fn()} />)

    await user.type(screen.getByRole('textbox', { name: /automation name/i }), 'Catalogue')
    await user.click(screen.getByRole('button', { name: /next/i }))
    await selectFromCombobox(user, 1, 'Kitchen Light')
    await selectFromCombobox(user, 2, 'On')
    await selectFromCombobox(user, 5, 'True')
    await user.click(screen.getByRole('button', { name: /next/i }))
    await selectFromCombobox(user, 0, 'Kitchen Light')
    await user.click(getComboboxAt(1)!)
    const offered = within(await screen.findByRole('listbox')).getAllByRole('option').map((option) => option.textContent)
    expect(offered).toEqual(['On', 'Brightness', 'Effect'])
    await user.click(screen.getByRole('option', { name: 'Effect' }))
    await user.type(screen.getByRole('textbox', { name: /command value/i }), 'rainbow')
    await user.click(screen.getByRole('button', { name: /finish/i }))

    await waitFor(() => expect(createWorkflowMock).toHaveBeenCalledTimes(1))
    const definition = readWizardDefinition(createWorkflowMock.mock.calls[0]![0].definitionJson)
    expect(definition.nodes[1]!.typeArguments).toEqual({ T: 'String' })
    expect(definition.edges[0]!.mappings.Value).toEqual({ type: 'literal', literalValue: 'rainbow' })
  })

  it('sends a graph with no blocking finding in the 6.0.0 editor, on any canvas', async () => {
    vi.spyOn(apiClient.devices, 'getTypedDevices').mockResolvedValue([CANONICAL_LIGHT])
    const createWorkflowMock = vi.spyOn(apiClient.workflows, 'create').mockRejectedValue(new ApiError('stop here', 500))
    useAuthStore.setState({ status: 'authenticated', user: buildUser() })
    const user = setupUser()

    render(<SimpleAutomationWizard onCancel={vi.fn()} onSuccess={vi.fn()} />)
    await driveWizardToFinish(user)
    await user.click(screen.getByRole('button', { name: /finish/i }))
    await waitFor(() => expect(createWorkflowMock).toHaveBeenCalledTimes(1))

    try {
      const store = useWorkflowEditorStore.getState()
      store.setBlockTypes(SEEDED_BLOCK_TYPES)
      store.setWorkflowParams([], [])
      store.loadStoredWorkflow(readStoredDefinitionText(createWorkflowMock.mock.calls[0]![0].definitionJson))
      store.setWorkflowParams([], [])
      const state = useWorkflowEditorStore.getState()
      expect(state.loadedDocumentFault).toBeNull()
      const blocking = [...state.validateStructureFindings(), ...state.validateWorkflowFindings()]
        .map((f) => `${f.ruleId ?? 'host-rule'} ${f.nodeId ?? ''}: ${f.message}`)
      expect(blocking).toEqual([])
    } finally {
      resetWorkflowEditorStore()
    }
  })

  it('deletes orphaned workflow if automation creation fails', async () => {
    vi.spyOn(apiClient.devices, 'getTypedDevices').mockResolvedValue([CANONICAL_LIGHT])

    vi.spyOn(apiClient.workflows, 'create').mockResolvedValue(publishedCreateAnswer({
      id: 'workflow-999',
      name: 'Test Workflow',
      description: null,
      hostMetadata: null,
      definitionJson: '{}',
      inputParametersJson: null,
      outputParametersJson: null,
      hasImportWarnings: false,
      revision: 3,
      importWarningsJson: null,
      createdByUserId: buildUser().id,
      createdAtUtc: new Date().toISOString(),
      updatedAtUtc: new Date().toISOString(),
      mode: 'Single',
      maxConcurrentRuns: 1,
      maxQueuedRuns: 10,
      overflowBehavior: 'Drop',
    }))

    const deleteWorkflowMock = vi.spyOn(apiClient.workflows, 'delete').mockResolvedValue(undefined)
    vi.spyOn(apiClient.automations, 'create').mockRejectedValue(new Error('Backend error'))

    useAuthStore.setState({ status: 'authenticated', user: buildUser() })
    const user = setupUser()

    render(<SimpleAutomationWizard onCancel={() => {}} onSuccess={() => {}} />)

    await driveWizardToFinish(user)
    await user.click(screen.getByRole('button', { name: /finish/i }))

    await waitFor(() => {
      expect(screen.getByText('Backend error')).toBeInTheDocument()
      expect(deleteWorkflowMock).toHaveBeenCalledWith('workflow-999', expect.anything())
    })
  })
})

describe('SimpleAutomationWizard reads the create answer', () => {
  afterEach(() => { vi.useRealTimers() })
  const fakeClock = () => vi.useFakeTimers({ toFake: ['setTimeout', 'clearTimeout', 'Date'], shouldAdvanceTime: true })
  const storedWorkflow = (id: string): WorkflowResponse => ({
    id,
    name: 'Test Workflow',
    description: null,
    hostMetadata: null,
    definitionJson: '{}',
    inputParametersJson: null,
    outputParametersJson: null,
    hasImportWarnings: false,
    revision: 3,
    importWarningsJson: null,
    createdByUserId: buildUser().id,
    createdAtUtc: new Date().toISOString(),
    updatedAtUtc: new Date().toISOString(),
    mode: 'Single',
    maxConcurrentRuns: 1,
    maxQueuedRuns: 10,
    overflowBehavior: 'Drop',
  })
  const diagnostic = {
    ruleId: 'wire-port-unknown',
    message: "Wire 'c-act-out' maps 'Result', which 'out' does not declare.",
    nodeId: 'out',
    portName: 'Result',
    canvasPath: [],
    blockSource: null,
  }

  it('binds no automation to a workflow that does not compile, removes it and shows the diagnostics', async () => {
    vi.spyOn(apiClient.devices, 'getTypedDevices').mockResolvedValue([CANONICAL_LIGHT])
    vi.spyOn(apiClient.workflows, 'create').mockResolvedValue({
      workflow: storedWorkflow('77777777-0000-4000-8000-000000000001'),
      outcome: 'DraftDoesNotCompile',
      versionId: '99999999-0000-4000-8000-000000000001',
      versionNumber: 1,
      diagnostics: [diagnostic],
      versionPublished: false,
      publishDeferred: false,
      droppedSecrets: [],
    })
    const deleteWorkflowMock = vi.spyOn(apiClient.workflows, 'delete').mockResolvedValue(undefined)
    const createAutomationMock = vi.spyOn(apiClient.automations, 'create')
    const onSuccess = vi.fn()
    useAuthStore.setState({ status: 'authenticated', user: buildUser() })
    const user = setupUser()

    render(<SimpleAutomationWizard onCancel={vi.fn()} onSuccess={onSuccess} />)
    await driveWizardToFinish(user)
    await user.click(screen.getByRole('button', { name: /finish/i }))

    const notice = await screen.findByTestId('wizard-workflow-not-published')
    expect(notice).toHaveTextContent(/does not compile, so nothing was created/)
    expect(notice).toHaveTextContent(diagnostic.message)
    expect(notice).toHaveTextContent('wire-port-unknown')
    expect(deleteWorkflowMock).toHaveBeenCalledWith('77777777-0000-4000-8000-000000000001', expect.anything())
    expect(createAutomationMock).not.toHaveBeenCalled()
    expect(onSuccess).not.toHaveBeenCalled()
  })

  it('on a 503 publishes the stored draft after Retry-After instead of creating a second workflow, then binds', async () => {
    vi.spyOn(apiClient.devices, 'getTypedDevices').mockResolvedValue([CANONICAL_LIGHT])
    const workflowId = '77777777-0000-4000-8000-000000000002'
    let sentAt = 0
    const createWorkflowMock = vi.spyOn(apiClient.workflows, 'create').mockImplementation(() => {
      sentAt = Date.now()
      return Promise.reject(new ApiError('The save is stored as the draft …', 503, undefined, {
        title: 'Service Unavailable', status: 503, detail: 'The save is stored as the draft …',
        workflow: storedWorkflow(workflowId), outcome: 'PublishDeferred',
        versionId: '99999999-0000-4000-8000-000000000002', versionNumber: 1,
        diagnostics: [], versionPublished: false, publishDeferred: true, droppedSecrets: [],
      }, 1))
    })
    const publishMock = vi.spyOn(apiClient.workflows, 'publish').mockResolvedValue(storedWorkflow(workflowId))
    const createAutomationMock = vi.spyOn(apiClient.automations, 'create').mockResolvedValue({
      id: 'automation-123', name: 'Test Automation', description: null, folderId: null, workflowId,
      workflowName: 'Test Workflow', isEnabled: true, isDebugMode: false, createdByUserId: buildUser().id,
      createdAtUtc: new Date().toISOString(), updatedAtUtc: new Date().toISOString(), inputParametersJson: null,
      triggers: [], triggerMatchMode: 'Any',
    })
    useAuthStore.setState({ status: 'authenticated', user: buildUser() })
    const user = setupUser()

    render(<SimpleAutomationWizard onCancel={vi.fn()} onSuccess={vi.fn()} />)
    await driveWizardToFinish(user)
    fakeClock()
    await user.click(screen.getByRole('button', { name: /finish/i }))

    await waitFor(() => expect(createWorkflowMock).toHaveBeenCalledTimes(1))
    vi.advanceTimersByTime(Math.max(0, sentAt + 999 - Date.now()))
    for (let hop = 0; hop < 10; hop++) await Promise.resolve()
    expect(publishMock).not.toHaveBeenCalled()
    await vi.advanceTimersByTimeAsync(1000)
    await waitFor(() => expect(createAutomationMock).toHaveBeenCalled(), { timeout: 3000 })
    expect(createWorkflowMock).toHaveBeenCalledTimes(1)
    expect(publishMock).toHaveBeenCalledWith(workflowId)
    expect(createAutomationMock.mock.calls[0]![0]).toMatchObject({ workflowId })
  })

  const owedCreate = (workflowId: string, retryAfter: number) => new ApiError('stored', 503, undefined, {
    title: 'Service Unavailable', status: 503, detail: 'stored', workflow: storedWorkflow(workflowId), outcome: 'PublishDeferred',
    versionId: '99999999-0000-4000-8000-000000000004', versionNumber: 1, diagnostics: [], versionPublished: false, publishDeferred: true, droppedSecrets: [],
  }, retryAfter)

  it('offers no second Finish while the owed publish waits: a second create would make a second workflow', async () => {
    vi.spyOn(apiClient.devices, 'getTypedDevices').mockResolvedValue([CANONICAL_LIGHT])
    const createWorkflowMock = vi.spyOn(apiClient.workflows, 'create').mockRejectedValue(owedCreate('77777777-0000-4000-8000-000000000004', 60))
    const publishMock = vi.spyOn(apiClient.workflows, 'publish')
    vi.spyOn(apiClient.workflows, 'delete').mockResolvedValue(undefined)
    useAuthStore.setState({ status: 'authenticated', user: buildUser() })
    const user = setupUser()

    render(<SimpleAutomationWizard onCancel={vi.fn()} onSuccess={vi.fn()} />)
    await driveWizardToFinish(user)
    fakeClock()
    await user.click(screen.getByRole('button', { name: /finish/i }))

    await waitFor(() => expect(createWorkflowMock).toHaveBeenCalledTimes(1))
    await waitFor(() => expect(screen.getByRole('button', { name: /finish/i })).toBeDisabled())
    expect(screen.getByRole('button', { name: /back/i })).toBeDisabled()
    expect(publishMock).not.toHaveBeenCalled()
  })

  it('Cancel during the wait publishes nothing, binds nothing and removes the stored draft', async () => {
    vi.spyOn(apiClient.devices, 'getTypedDevices').mockResolvedValue([CANONICAL_LIGHT])
    const workflowId = '77777777-0000-4000-8000-000000000005'
    vi.spyOn(apiClient.workflows, 'create').mockRejectedValue(owedCreate(workflowId, 60))
    const publishMock = vi.spyOn(apiClient.workflows, 'publish')
    const deleteWorkflowMock = vi.spyOn(apiClient.workflows, 'delete').mockResolvedValue(undefined)
    const createAutomationMock = vi.spyOn(apiClient.automations, 'create')
    const onCancel = vi.fn()
    useAuthStore.setState({ status: 'authenticated', user: buildUser() })
    const user = setupUser()

    render(<SimpleAutomationWizard onCancel={onCancel} onSuccess={vi.fn()} />)
    await driveWizardToFinish(user)
    await user.click(screen.getByRole('button', { name: /finish/i }))
    await waitFor(() => expect(screen.getByRole('button', { name: /finish/i })).toBeDisabled())
    await waitFor(() => expect(screen.getByRole('button', { name: /cancel/i })).toBeEnabled())
    await user.click(screen.getByRole('button', { name: /cancel/i }))

    expect(onCancel).toHaveBeenCalledTimes(1)
    await waitFor(() => expect(deleteWorkflowMock).toHaveBeenCalledWith(workflowId, expect.anything()))
    expect(publishMock).not.toHaveBeenCalled()
    expect(createAutomationMock).not.toHaveBeenCalled()
  })

  it('closing the wizard during the wait publishes nothing once Retry-After passes and removes the stored draft', async () => {
    vi.spyOn(apiClient.devices, 'getTypedDevices').mockResolvedValue([CANONICAL_LIGHT])
    const workflowId = '77777777-0000-4000-8000-000000000007'
    const createWorkflowMock = vi.spyOn(apiClient.workflows, 'create').mockRejectedValue(owedCreate(workflowId, 60))
    const publishMock = vi.spyOn(apiClient.workflows, 'publish')
    const deleteWorkflowMock = vi.spyOn(apiClient.workflows, 'delete').mockResolvedValue(undefined)
    useAuthStore.setState({ status: 'authenticated', user: buildUser() })
    const user = setupUser()

    const { unmount } = render(<SimpleAutomationWizard onCancel={vi.fn()} onSuccess={vi.fn()} />)
    await driveWizardToFinish(user)
    fakeClock()
    await user.click(screen.getByRole('button', { name: /finish/i }))
    await waitFor(() => expect(createWorkflowMock).toHaveBeenCalledTimes(1))
    await waitFor(() => expect(screen.getByRole('button', { name: /finish/i })).toBeDisabled())
    unmount()

    await vi.advanceTimersByTimeAsync(61_000)
    await waitFor(() => expect(deleteWorkflowMock).toHaveBeenCalledWith(workflowId, expect.anything()))
    expect(publishMock).not.toHaveBeenCalled()
  })

  it('says the draft stays when removing a workflow that did not publish fails', async () => {
    vi.spyOn(apiClient.devices, 'getTypedDevices').mockResolvedValue([CANONICAL_LIGHT])
    vi.spyOn(apiClient.workflows, 'create').mockResolvedValue({
      workflow: storedWorkflow('77777777-0000-4000-8000-000000000006'), outcome: 'DraftDoesNotCompile',
      versionId: '99999999-0000-4000-8000-000000000006', versionNumber: 1, diagnostics: [diagnostic],
      versionPublished: false, publishDeferred: false, droppedSecrets: [],
    })
    vi.spyOn(apiClient.workflows, 'delete').mockRejectedValue(new ApiError('Server error', 500))
    useAuthStore.setState({ status: 'authenticated', user: buildUser() })
    const user = setupUser()

    render(<SimpleAutomationWizard onCancel={vi.fn()} onSuccess={vi.fn()} />)
    await driveWizardToFinish(user)
    await user.click(screen.getByRole('button', { name: /finish/i }))

    const notice = await screen.findByTestId('wizard-workflow-not-published')
    expect(notice).toHaveTextContent(/does not compile, and removing it failed: it stays as an unpublished draft/)
    expect(notice).not.toHaveTextContent(/nothing was created/)
  })

  it('removes the stored draft and binds nothing when the owed publish is refused', async () => {
    vi.spyOn(apiClient.devices, 'getTypedDevices').mockResolvedValue([CANONICAL_LIGHT])
    const workflowId = '77777777-0000-4000-8000-000000000003'
    vi.spyOn(apiClient.workflows, 'create').mockRejectedValue(
      new ApiError('stored', 503, undefined, {
        title: 'Service Unavailable', status: 503, detail: 'stored',
        workflow: storedWorkflow(workflowId), outcome: 'PublishDeferred',
        versionId: '99999999-0000-4000-8000-000000000003', versionNumber: 1,
        diagnostics: [], versionPublished: false, publishDeferred: true, droppedSecrets: [],
      }, 0),
    )
    vi.spyOn(apiClient.workflows, 'publish').mockRejectedValue(
      new ApiError('The workflow does not compile: 1 problem(s) …', 400, undefined, {
        status: 400, detail: 'The workflow does not compile: 1 problem(s) …', diagnostics: [diagnostic],
      }),
    )
    const deleteWorkflowMock = vi.spyOn(apiClient.workflows, 'delete').mockResolvedValue(undefined)
    const createAutomationMock = vi.spyOn(apiClient.automations, 'create')
    useAuthStore.setState({ status: 'authenticated', user: buildUser() })
    const user = setupUser()

    render(<SimpleAutomationWizard onCancel={vi.fn()} onSuccess={vi.fn()} />)
    await driveWizardToFinish(user)
    await user.click(screen.getByRole('button', { name: /finish/i }))

    const notice = await screen.findByTestId('wizard-workflow-not-published')
    expect(notice).toHaveTextContent(/could not be published, so nothing was created/)
    expect(notice).toHaveTextContent(diagnostic.message)
    expect(deleteWorkflowMock).toHaveBeenCalledWith(workflowId, expect.anything())
    expect(createAutomationMock).not.toHaveBeenCalled()
  })
})

const WIZARD_CAMERA: TypedDeviceSummary = {
  ...CANONICAL_LIGHT,
  id: '44444444-4444-4444-8444-444444444444',
  friendlyName: 'Driveway Camera',
  deviceType: 'Camera',
  effectiveAccess: {
    deviceId: '44444444-4444-4444-8444-444444444444',
    canView: true,
    canControl: false,
    resolutionSource: 'RolePermissions',
    overrideMode: null,
  },
} as TypedDeviceSummary

describe('SimpleAutomationWizard camera triggers', () => {
  it('offers exactly the eight trigger types, camera ones included', async () => {
    vi.spyOn(apiClient.devices, 'getTypedDevices').mockResolvedValue([CANONICAL_LIGHT, WIZARD_CAMERA])
    useAuthStore.setState({ status: 'authenticated', user: buildUser() })
    const user = setupUser()

    render(<SimpleAutomationWizard onCancel={vi.fn()} onSuccess={vi.fn()} />)

    await user.type(screen.getByRole('textbox', { name: /automation name/i }), 'Driveway alert')
    await user.click(screen.getByRole('button', { name: /next/i }))

    await user.click(getComboboxAt(0))
    const listbox = await screen.findByRole('listbox')
    expect(within(listbox).getAllByRole('option').map((o) => o.textContent)).toEqual([
      'Device state change',
      'Device event (button press)',
      'Schedule (cron)',
      'Sunrise / Sunset',
      'Camera — object detected',
      'Camera — plate recognised',
      'Camera — sound detected',
      'Camera — motion',
    ])
  })

  it('creates an automation whose trigger is a CameraObjectDetected trigger', async () => {
    vi.spyOn(apiClient.devices, 'getTypedDevices').mockResolvedValue([CANONICAL_LIGHT, WIZARD_CAMERA])

    vi.spyOn(apiClient.workflows, 'create').mockResolvedValue(publishedCreateAnswer({
      id: 'workflow-cam',
      name: 'Driveway alert',
      description: null,
      hostMetadata: null,
      definitionJson: '{}',
      inputParametersJson: null,
      outputParametersJson: null,
      hasImportWarnings: false,
      revision: 3,
      importWarningsJson: null,
      createdByUserId: buildUser().id,
      createdAtUtc: new Date().toISOString(),
      updatedAtUtc: new Date().toISOString(),
      mode: 'Single',
      maxConcurrentRuns: 1,
      maxQueuedRuns: 10,
      overflowBehavior: 'Drop',
    }))
    const createAutomationMock = vi.spyOn(apiClient.automations, 'create').mockResolvedValue({
      id: 'automation-cam',
      name: 'Driveway alert',
      description: null,
      folderId: null,
      workflowId: 'workflow-cam',
      workflowName: 'Driveway alert',
      isEnabled: true,
      isDebugMode: false,
      createdByUserId: buildUser().id,
      createdAtUtc: new Date().toISOString(),
      updatedAtUtc: new Date().toISOString(),
      inputParametersJson: null,
      triggers: [],
    })

    useAuthStore.setState({ status: 'authenticated', user: buildUser() })
    const user = setupUser()

    render(<SimpleAutomationWizard onCancel={vi.fn()} onSuccess={vi.fn()} />)

    await user.type(screen.getByRole('textbox', { name: /automation name/i }), 'Driveway alert')
    await user.click(screen.getByRole('button', { name: /next/i }))

    await selectFromCombobox(user, 0, 'Camera — object detected')
    await selectFromCombobox(user, 1, 'Driveway Camera')
    await user.type(screen.getByLabelText('Object class (optional)'), 'person')
    await user.click(screen.getByRole('button', { name: /next/i }))

    await selectFromCombobox(user, 0, 'Kitchen Light')
    await selectFromCombobox(user, 1, 'On')
    await selectFromCombobox(user, 2, 'On')
    await user.click(screen.getByRole('button', { name: /finish/i }))

    await waitFor(() => expect(createAutomationMock).toHaveBeenCalled())
    const request = createAutomationMock.mock.calls[0][0]
    expect(request.triggers).toHaveLength(1)
    expect(request.triggers[0].triggerTypeId).toBe('CameraObjectDetected')
    expect(JSON.parse(request.triggers[0].configurationJson)).toEqual({
      deviceId: WIZARD_CAMERA.id,
      objectClass: 'person',
    })
  })

  it('will not advance past the trigger step until a sound trigger has a camera', async () => {
    vi.spyOn(apiClient.devices, 'getTypedDevices').mockResolvedValue([CANONICAL_LIGHT, WIZARD_CAMERA])
    useAuthStore.setState({ status: 'authenticated', user: buildUser() })
    const user = setupUser()

    render(<SimpleAutomationWizard onCancel={vi.fn()} onSuccess={vi.fn()} />)

    await user.type(screen.getByRole('textbox', { name: /automation name/i }), 'Nursery')
    await user.click(screen.getByRole('button', { name: /next/i }))

    await selectFromCombobox(user, 0, 'Camera — sound detected')
    expect(screen.getByRole('button', { name: /next/i })).toBeDisabled()

    await selectFromCombobox(user, 1, 'Driveway Camera')
    await user.type(screen.getByLabelText('Sounds (optional)'), 'crying')
    await waitFor(() => expect(screen.getByRole('button', { name: /next/i })).not.toBeDisabled())

    await user.type(screen.getByLabelText('Minimum interval between fires (seconds)'), '1.5')
    await waitFor(() => expect(screen.getByRole('button', { name: /next/i })).toBeDisabled())
  })

  it('creates an automation whose trigger is a CameraMotion trigger on the stopped edge', async () => {
    vi.spyOn(apiClient.devices, 'getTypedDevices').mockResolvedValue([CANONICAL_LIGHT, WIZARD_CAMERA])
    vi.spyOn(apiClient.workflows, 'create').mockResolvedValue(publishedCreateAnswer({
      id: 'workflow-motion',
      name: 'Driveway quiet',
      description: null,
      hostMetadata: null,
      definitionJson: '{}',
      inputParametersJson: null,
      outputParametersJson: null,
      hasImportWarnings: false,
      revision: 3,
      importWarningsJson: null,
      createdByUserId: buildUser().id,
      createdAtUtc: new Date().toISOString(),
      updatedAtUtc: new Date().toISOString(),
      mode: 'Single',
      maxConcurrentRuns: 1,
      maxQueuedRuns: 10,
      overflowBehavior: 'Drop',
    }))
    const createAutomationMock = vi.spyOn(apiClient.automations, 'create').mockResolvedValue({
      id: 'automation-motion',
      name: 'Driveway quiet',
      description: null,
      folderId: null,
      workflowId: 'workflow-motion',
      workflowName: 'Driveway quiet',
      isEnabled: true,
      isDebugMode: false,
      createdByUserId: buildUser().id,
      createdAtUtc: new Date().toISOString(),
      updatedAtUtc: new Date().toISOString(),
      inputParametersJson: null,
      triggers: [],
    })

    useAuthStore.setState({ status: 'authenticated', user: buildUser() })
    const user = setupUser()

    render(<SimpleAutomationWizard onCancel={vi.fn()} onSuccess={vi.fn()} />)

    await user.type(screen.getByRole('textbox', { name: /automation name/i }), 'Driveway quiet')
    await user.click(screen.getByRole('button', { name: /next/i }))

    await selectFromCombobox(user, 0, 'Camera — motion')
    expect(screen.getByRole('button', { name: /next/i })).toBeDisabled()
    await selectFromCombobox(user, 1, 'Driveway Camera')
    await waitFor(() => expect(screen.getByRole('button', { name: /next/i })).not.toBeDisabled())
    await selectFromCombobox(user, 2, 'Motion stopped')
    await user.click(screen.getByRole('button', { name: /next/i }))

    await selectFromCombobox(user, 0, 'Kitchen Light')
    await selectFromCombobox(user, 1, 'On')
    await selectFromCombobox(user, 2, 'On')
    await user.click(screen.getByRole('button', { name: /finish/i }))

    await waitFor(() => expect(createAutomationMock).toHaveBeenCalled())
    const request = createAutomationMock.mock.calls[0][0]
    expect(request.triggers).toHaveLength(1)
    expect(request.triggers[0].triggerTypeId).toBe('CameraMotion')
    expect(JSON.parse(request.triggers[0].configurationJson)).toEqual({
      deviceId: WIZARD_CAMERA.id,
      edge: 'stopped',
    })
  })

  it('will not advance past the trigger step while a motion trigger has an unusable interval', async () => {
    vi.spyOn(apiClient.devices, 'getTypedDevices').mockResolvedValue([CANONICAL_LIGHT, WIZARD_CAMERA])
    useAuthStore.setState({ status: 'authenticated', user: buildUser() })
    const user = setupUser()

    render(<SimpleAutomationWizard onCancel={vi.fn()} onSuccess={vi.fn()} />)

    await user.type(screen.getByRole('textbox', { name: /automation name/i }), 'Driveway')
    await user.click(screen.getByRole('button', { name: /next/i }))

    await selectFromCombobox(user, 0, 'Camera — motion')
    await selectFromCombobox(user, 1, 'Driveway Camera')
    await waitFor(() => expect(screen.getByRole('button', { name: /next/i })).not.toBeDisabled())

    await user.type(screen.getByLabelText('Minimum interval between fires (seconds)'), '1.5')
    await waitFor(() => expect(screen.getByRole('button', { name: /next/i })).toBeDisabled())
  })

  it('will not advance past the trigger step while a plate trigger has no plates', async () => {
    vi.spyOn(apiClient.devices, 'getTypedDevices').mockResolvedValue([CANONICAL_LIGHT, WIZARD_CAMERA])
    useAuthStore.setState({ status: 'authenticated', user: buildUser() })
    const user = setupUser()

    render(<SimpleAutomationWizard onCancel={vi.fn()} onSuccess={vi.fn()} />)

    await user.type(screen.getByRole('textbox', { name: /automation name/i }), 'Gate')
    await user.click(screen.getByRole('button', { name: /next/i }))

    await selectFromCombobox(user, 0, 'Camera — plate recognised')
    await selectFromCombobox(user, 1, 'Driveway Camera')

    expect(screen.getByRole('button', { name: /next/i })).toBeDisabled()

    await user.type(screen.getByLabelText('Watched plates (one per line)'), 'AB12345')
    await waitFor(() => expect(screen.getByRole('button', { name: /next/i })).not.toBeDisabled())
  })

  it('will not advance past the trigger step while the confidence is out of range', async () => {
    vi.spyOn(apiClient.devices, 'getTypedDevices').mockResolvedValue([CANONICAL_LIGHT, WIZARD_CAMERA])
    useAuthStore.setState({ status: 'authenticated', user: buildUser() })
    const user = setupUser()

    render(<SimpleAutomationWizard onCancel={vi.fn()} onSuccess={vi.fn()} />)

    await user.type(screen.getByRole('textbox', { name: /automation name/i }), 'Driveway')
    await user.click(screen.getByRole('button', { name: /next/i }))

    await selectFromCombobox(user, 0, 'Camera — object detected')
    await selectFromCombobox(user, 1, 'Driveway Camera')
    await waitFor(() => expect(screen.getByRole('button', { name: /next/i })).not.toBeDisabled())

    await user.type(screen.getByLabelText('Minimum confidence (optional)'), '73')
    await waitFor(() => expect(screen.getByRole('button', { name: /next/i })).toBeDisabled())
  })

  it('will not advance past the trigger step while a number value is not a number', async () => {
    vi.spyOn(apiClient.devices, 'getTypedDevices').mockResolvedValue([MULTI_KIND_LIGHT])
    useAuthStore.setState({ status: 'authenticated', user: buildUser() })
    const user = setupUser()

    render(<SimpleAutomationWizard onCancel={vi.fn()} onSuccess={vi.fn()} />)

    await user.type(screen.getByRole('textbox', { name: /automation name/i }), 'Dimmed')
    await user.click(screen.getByRole('button', { name: /next/i }))
    await selectFromCombobox(user, 1, 'Kitchen Light')
    await selectFromCombobox(user, 2, 'Brightness')
    const value = screen.getByRole('textbox', { name: 'To state' })

    await user.type(value, '21.5.1')
    await waitFor(() => expect(screen.getByRole('button', { name: /next/i })).toBeDisabled())
    await user.clear(value)
    await user.type(value, '150')
    await waitFor(() => expect(screen.getByRole('button', { name: /next/i })).toBeDisabled())
    await user.clear(value)
    await user.type(value, '21,5')
    await waitFor(() => expect(screen.getByRole('button', { name: /next/i })).toBeEnabled())
  })
})
