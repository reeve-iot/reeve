import { describe, it, expect, vi, beforeEach } from 'vitest'
import { screen, waitFor, within } from '@testing-library/react'
import type { AutomationFolderResponse } from '../../../../contracts/generated/automations'
import { setupUser } from '../../../../test/userEvent'
import { render } from '../../../../test/render'
import { apiClient } from '../../../../lib/api'
import { parsePortTerm, parsePortTypeName } from '@reeve-iot/workflow-core'
import { currentWorkflowEditorSession } from '../store/workflowEditorStore'
import { ParameterDeclarationDialog } from './ParameterDeclarationDialog'

const noop = vi.fn()

const defaultProps = {
  isOpen: true,
  onClose: noop,
  inputParameters: [{ name: 'param0', displayName: 'Parameter 0', type: 'string', isRequired: false }],
  setInputParameters: noop,
  outputParameters: [],
  setOutputParameters: noop,
  name: 'My Workflow',
  setName: noop,
  description: null,
  setDescription: noop,
  folderId: null,
  setFolderId: noop,
  concurrency: { mode: 'Default' } as const,
  setConcurrency: noop,
}

beforeEach(() => {
  vi.spyOn(apiClient.automationFolders, 'list').mockResolvedValue([])
})

describe('ParameterDeclarationDialog — PARAM_TYPES', () => {
  it('offers "Scene" as an option in the parameter type select', async () => {
    const user = setupUser()
    render(<ParameterDeclarationDialog {...defaultProps} />)

    await user.click(screen.getByRole('tab', { name: /Inputs/i }))

    const combobox = screen.getByRole('combobox')
    await user.click(combobox)

    const listbox = screen.getByRole('listbox')
    expect(within(listbox).getByText('Scene')).toBeInTheDocument()
  })

  it('offers only names the port type grammar and the registry accept', async () => {
    const user = setupUser()
    render(<ParameterDeclarationDialog {...defaultProps} />)
    await user.click(screen.getByRole('tab', { name: /Inputs/i }))
    await user.click(screen.getByRole('combobox'))

    const offered = within(screen.getByRole('listbox')).getAllByRole('option').map((o) => o.getAttribute('data-value') ?? '')
    expect(offered.length).toBeGreaterThan(0)
    for (const name of offered) {
      expect(parsePortTypeName(name), name).toMatchObject({ ok: true })
      const parsed = parsePortTerm(name)
      if (!parsed.ok) throw new Error(`'${name}' does not parse as a term`)
      expect(currentWorkflowEditorSession().portTypes.refusalOf(parsed.term), name).toBeUndefined()
    }
  })

  it('offers a Property term for each argument the server admits and writes the picked one', async () => {
    const user = setupUser()
    const setInputParameters = vi.fn()
    render(<ParameterDeclarationDialog {...defaultProps} setInputParameters={setInputParameters} />)
    await user.click(screen.getByRole('tab', { name: /Inputs/i }))
    await user.click(screen.getByRole('combobox'))

    const listbox = within(screen.getByRole('listbox'))
    for (const term of ['Property<Boolean>', 'Property<Number>', 'Property<String>', 'Property<Collection<String>>']) {
      expect(listbox.getByRole('option', { name: term })).toBeInTheDocument()
    }
    expect(listbox.queryByRole('option', { name: 'DeviceCapability' })).not.toBeInTheDocument()
    await user.click(listbox.getByRole('option', { name: 'Property<Collection<String>>' }))

    expect(setInputParameters).toHaveBeenLastCalledWith([expect.objectContaining({ name: 'param0', type: 'Property<Collection<String>>' })])
  })

  it('offers the channel atoms, which the served registry reads, and writes the picked one', async () => {
    const user = setupUser()
    const setInputParameters = vi.fn()
    render(<ParameterDeclarationDialog {...defaultProps} setInputParameters={setInputParameters} />)
    await user.click(screen.getByRole('tab', { name: /Inputs/i }))
    await user.click(screen.getByRole('combobox'))

    const listbox = within(screen.getByRole('listbox'))
    for (const term of ['OutletChannel', 'SwitchChannel']) {
      expect(listbox.getByRole('option', { name: term })).toBeInTheDocument()
      const parsed = parsePortTerm(term)
      if (!parsed.ok) throw new Error(`'${term}' does not parse as a term`)
      expect(currentWorkflowEditorSession().portTypes.refusalOf(parsed.term), term).toBeUndefined()
    }
    await user.click(listbox.getByRole('option', { name: 'OutletChannel' }))

    expect(setInputParameters).toHaveBeenLastCalledWith([expect.objectContaining({ name: 'param0', type: 'OutletChannel' })])
  })

  it('offers a device subtype for each concrete device type, none for Unknown, and writes the picked one', async () => {
    const user = setupUser()
    const setInputParameters = vi.fn()
    render(<ParameterDeclarationDialog {...defaultProps} setInputParameters={setInputParameters} />)
    await user.click(screen.getByRole('tab', { name: /Inputs/i }))
    await user.click(screen.getByRole('combobox'))

    const listbox = within(screen.getByRole('listbox'))
    for (const term of ['SwitchDevice', 'LightDevice', 'SmokeCoDetectorDevice', 'AlarmControlPanelDevice', 'CameraDevice']) {
      expect(listbox.getByRole('option', { name: term })).toBeInTheDocument()
    }
    expect(listbox.queryByRole('option', { name: 'UnknownDevice' })).not.toBeInTheDocument()
    await user.click(listbox.getByRole('option', { name: 'LightDevice' }))

    expect(setInputParameters).toHaveBeenLastCalledWith([expect.objectContaining({ name: 'param0', type: 'LightDevice' })])
  })

  it('offers Collection<XDevice> for each concrete device type beside Collection<Device>, and writes the picked one', async () => {
    const user = setupUser()
    const setInputParameters = vi.fn()
    render(<ParameterDeclarationDialog {...defaultProps} setInputParameters={setInputParameters} />)
    await user.click(screen.getByRole('tab', { name: /Inputs/i }))
    await user.click(screen.getByRole('combobox'))

    const listbox = within(screen.getByRole('listbox'))
    for (const term of ['Collection<Device>', 'Collection<SwitchDevice>', 'Collection<SmokeCoDetectorDevice>', 'Collection<CameraDevice>']) {
      expect(listbox.getByRole('option', { name: term })).toBeInTheDocument()
    }
    expect(listbox.queryByRole('option', { name: 'Collection<UnknownDevice>' })).not.toBeInTheDocument()
    await user.click(listbox.getByRole('option', { name: 'Collection<LightDevice>' }))

    expect(setInputParameters).toHaveBeenLastCalledWith([expect.objectContaining({ name: 'param0', type: 'Collection<LightDevice>' })])
  })

  it('writes a collection parameter in the bracket notation', async () => {
    const user = setupUser()
    const setInputParameters = vi.fn()
    render(<ParameterDeclarationDialog {...defaultProps} setInputParameters={setInputParameters} />)
    await user.click(screen.getByRole('tab', { name: /Inputs/i }))
    await user.click(screen.getByRole('combobox'))
    await user.click(within(screen.getByRole('listbox')).getByRole('option', { name: 'Collection<Device>' }))

    expect(setInputParameters).toHaveBeenLastCalledWith([expect.objectContaining({ name: 'param0', type: 'Collection<Device>' })])
  })
})

const mockFolder: AutomationFolderResponse = {
  id: '22222222-2222-2222-2222-222222222222',
  name: 'Mornings',
  icon: null,
  color: null,
  createdByUserId: '33333333-3333-3333-3333-333333333333',
  createdAtUtc: new Date().toISOString(),
  updatedAtUtc: new Date().toISOString(),
}

describe('ParameterDeclarationDialog — folder picker', () => {
  it('renders the execution timeout, retry, and checkpoint controls when Reeve supplies their workflow fields', async () => {
    const user = setupUser()
    const setCheckpointPolicyJson = vi.fn()
    render(
      <ParameterDeclarationDialog
        {...defaultProps}
        executionTimeoutSeconds={30}
        setExecutionTimeoutSeconds={vi.fn()}
        retryPolicyJson={null}
        setRetryPolicyJson={vi.fn()}
        checkpointPolicyJson={null}
        setCheckpointPolicyJson={setCheckpointPolicyJson}
      />,
    )

    await user.click(screen.getByRole('tab', { name: 'Concurrency' }))
    expect(await screen.findByTestId('execution-timeout-seconds')).toHaveValue('30')
    expect(screen.getByTestId('retry-policy-max-attempts')).toBeInTheDocument()
    expect(screen.getByTestId('retry-policy-initial-delay-ms')).toBeInTheDocument()
    expect(screen.getByTestId('checkpoint-policy-mode')).toBeInTheDocument()
    await user.click(screen.getByRole('combobox', { name: 'Checkpoint policy mode' }))
    await user.click(screen.getByRole('option', { name: 'Every block', exact: true }))
    expect(setCheckpointPolicyJson).toHaveBeenLastCalledWith('{"Mode":"EveryBlock"}')
  })

  it('shows the folder the workflow is in and leaves the id alone', async () => {
    const setFolderId = vi.fn()
    vi.spyOn(apiClient.automationFolders, 'list').mockResolvedValue([mockFolder])
    render(<ParameterDeclarationDialog {...defaultProps} folderId={mockFolder.id} setFolderId={setFolderId} />)

    const picker = await screen.findByRole('combobox', { name: /folder/i })
    await waitFor(() => { expect(picker).toHaveTextContent('Mornings') })
    expect(setFolderId).not.toHaveBeenCalled()
  })

  it('sets the folder the user picks', async () => {
    const user = setupUser()
    const setFolderId = vi.fn()
    vi.spyOn(apiClient.automationFolders, 'list').mockResolvedValue([mockFolder])
    render(<ParameterDeclarationDialog {...defaultProps} folderId={null} setFolderId={setFolderId} />)

    await user.click(await screen.findByRole('combobox', { name: /folder/i }))
    await user.click(await screen.findByRole('option', { name: 'Mornings' }))

    expect(setFolderId).toHaveBeenLastCalledWith(mockFolder.id)
  })

  it('clears the folder when None is picked', async () => {
    const user = setupUser()
    const setFolderId = vi.fn()
    vi.spyOn(apiClient.automationFolders, 'list').mockResolvedValue([mockFolder])
    render(<ParameterDeclarationDialog {...defaultProps} folderId={mockFolder.id} setFolderId={setFolderId} />)

    await user.click(await screen.findByRole('combobox', { name: /folder/i }))
    await user.click(await screen.findByRole('option', { name: 'None' }))

    expect(setFolderId).toHaveBeenLastCalledWith(null)
  })

  it('selects None when the folder the workflow points at no longer exists', async () => {
    const user = setupUser()
    const setFolderId = vi.fn()
    vi.spyOn(apiClient.automationFolders, 'list').mockResolvedValue([mockFolder])
    render(
      <ParameterDeclarationDialog
        {...defaultProps} folderId="44444444-4444-4444-4444-444444444444" setFolderId={setFolderId}
      />,
    )

    await user.click(await screen.findByRole('combobox', { name: /folder/i }))

    const listbox = await screen.findByRole('listbox')
    expect(await within(listbox).findByRole('option', { name: 'Mornings' })).toHaveAttribute('aria-selected', 'false')
    expect(within(listbox).getByRole('option', { name: 'None' })).toHaveAttribute('aria-selected', 'true')
    expect(setFolderId).toHaveBeenCalledWith(null)
  })
})
