import { screen, waitFor } from '@testing-library/react'
import { setupUser } from '../../test/userEvent'
import { afterEach, describe, expect, it, vi } from 'vitest'
import { apiClient } from '../../lib/api'
import { queryClient } from '../../lib/queryClient'
import { queryKeys } from '../../lib/queryKeys'
import { render } from '../../test/render'
import type { BlueprintTrustLevel } from '../../contracts/blueprintContracts'
import { ApiError } from '../../lib/apiErrors'
import { InstallBlueprintDialog } from './InstallBlueprintDialog'

afterEach(() => {
  vi.restoreAllMocks()
  queryClient.clear()
})

const defaultProps = {
  repoId: 'b1000000-0000-4000-8000-000000000001',
  blueprintId: 'bp-motion-lights',
  blueprintName: 'Motion-triggered Lights',
  blueprintVersion: '1.0.0',
  hasCSharpScriptNodes: false,
  holdsCSharpScript: false,
  trustLevel: 'Verified' as BlueprintTrustLevel,
  inputsSchemaJson: null,
  folders: [],
  onClose: vi.fn(),
  onInstalled: vi.fn(),
}

const numberInputSchemaJson = JSON.stringify([
  {
    name: 'brightness',
    label: 'Brightness',
    required: false,
    default: 80,
    selector: { type: 'number', min: 1, max: 100, step: 1, unit: '%' },
  },
])

describe('InstallBlueprintDialog – blueprint without inputs', () => {
  it('renders the dialog title', () => {
    render(<InstallBlueprintDialog {...defaultProps} />)
    expect(screen.getByText(/install blueprint/i)).toBeInTheDocument()
  })

  it('renders a name field pre-filled with blueprint name', () => {
    render(<InstallBlueprintDialog {...defaultProps} />)
    const nameInput = screen.getByDisplayValue('Motion-triggered Lights')
    expect(nameInput).toBeInTheDocument()
  })

  it('calls installBlueprintWithInputs on submit when the blueprint declares no inputs', async () => {
    const user = setupUser()
    vi.spyOn(apiClient.blueprints, 'installBlueprintWithInputs').mockResolvedValue({
      workflowId: 'new-wf-id',
      workflowName: 'Motion-triggered Lights',
      requiresScriptApproval: false,
      scriptNodeIds: [],
      outcome: 'Published',
      versionId: 'cccccccc-0000-4000-8000-000000000001',
      versionNumber: 1,
      diagnostics: [],
      versionPublished: true,
      publishDeferred: false,
      droppedSecrets: [],
    })

    render(<InstallBlueprintDialog {...defaultProps} />)

    const installBtn = screen.getByRole('button', { name: /install/i })
    await user.click(installBtn)

    await waitFor(() => {
      expect(apiClient.blueprints.installBlueprintWithInputs).toHaveBeenCalledOnce()
    })
  })

  it('marks the installed blueprints list stale after an install', async () => {
    const user = setupUser()
    vi.spyOn(apiClient.blueprints, 'installBlueprintWithInputs').mockResolvedValue({
      workflowId: 'new-wf-id',
      workflowName: 'Motion-triggered Lights',
      requiresScriptApproval: false,
      scriptNodeIds: [],
      outcome: 'Published',
      versionId: 'cccccccc-0000-4000-8000-000000000001',
      versionNumber: 1,
      diagnostics: [],
      versionPublished: true,
      publishDeferred: false,
      droppedSecrets: [],
    })
    queryClient.setQueryData(queryKeys.installedBlueprints, [])

    render(<InstallBlueprintDialog {...defaultProps} />)
    await user.click(screen.getByRole('button', { name: /install/i }))

    await waitFor(() => {
      expect(queryClient.getQueryState(queryKeys.installedBlueprints)?.isInvalidated).toBe(true)
    })
  })

  it('names the secrets an install left out even though it published, and not "not running yet"', async () => {
    const user = setupUser()
    vi.spyOn(apiClient.blueprints, 'installBlueprintWithInputs').mockResolvedValue({
      workflowId: 'new-wf-id',
      workflowName: 'Motion-triggered Lights',
      requiresScriptApproval: false,
      scriptNodeIds: [],
      outcome: 'Published',
      versionId: 'cccccccc-0000-4000-8000-000000000001',
      versionNumber: 1,
      diagnostics: [],
      versionPublished: true,
      publishDeferred: false,
      droppedSecrets: [{ canvasPath: '', nodeId: 'http-1', input: 'Headers', key: 'Authorization', edgeId: null, reason: 'masked' }],
    })

    render(<InstallBlueprintDialog {...defaultProps} inputsSchemaJson={numberInputSchemaJson} />)
    await user.click(screen.getByRole('button', { name: /install/i }))

    const notice = await screen.findByTestId('dropped-secrets')
    expect(notice).toHaveTextContent("header 'Authorization' of input 'Headers' on block 'http-1'")
    expect(notice).toHaveTextContent('the file held only a masked value (***)')
    expect(screen.queryByText(/not running yet/)).not.toBeInTheDocument()
  })

  it('shows no secrets notice when the install left none out', async () => {
    const user = setupUser()
    vi.spyOn(apiClient.blueprints, 'installBlueprintWithInputs').mockResolvedValue({
      workflowId: 'new-wf-id',
      workflowName: 'Motion-triggered Lights',
      requiresScriptApproval: false,
      scriptNodeIds: [],
      outcome: 'Published',
      versionId: 'cccccccc-0000-4000-8000-000000000001',
      versionNumber: 1,
      diagnostics: [],
      versionPublished: true,
      publishDeferred: false,
      droppedSecrets: [],
    })

    render(<InstallBlueprintDialog {...defaultProps} inputsSchemaJson={numberInputSchemaJson} />)
    await user.click(screen.getByRole('button', { name: /install/i }))

    expect(await screen.findByText(/installed successfully/i)).toBeInTheDocument()
    expect(screen.queryByTestId('dropped-secrets')).not.toBeInTheDocument()
  })

  it('calls onClose when Cancel is clicked', async () => {
    const user = setupUser()
    const onClose = vi.fn()
    render(<InstallBlueprintDialog {...defaultProps} onClose={onClose} />)

    await user.click(screen.getByRole('button', { name: /cancel/i }))
    expect(onClose).toHaveBeenCalledOnce()
  })
})

describe('InstallBlueprintDialog – with inputs schema', () => {
  it('renders BlueprintInputForm when inputsSchemaJson is provided', () => {
    render(
      <InstallBlueprintDialog
        {...defaultProps}
        inputsSchemaJson={numberInputSchemaJson}
      />,
    )
    expect(screen.getByLabelText(/brightness/i)).toBeInTheDocument()
  })

  it('calls installBlueprintWithInputs when schema-driven form is submitted', async () => {
    const user = setupUser()
    vi.spyOn(apiClient.blueprints, 'installBlueprintWithInputs').mockResolvedValue({
      workflowId: 'new-wf-id',
      workflowName: 'Motion-triggered Lights',
      requiresScriptApproval: false,
      scriptNodeIds: [],
      outcome: 'Published',
      versionId: 'cccccccc-0000-4000-8000-000000000001',
      versionNumber: 1,
      diagnostics: [],
      versionPublished: true,
      publishDeferred: false,
      droppedSecrets: [],
    })

    render(
      <InstallBlueprintDialog
        {...defaultProps}
        inputsSchemaJson={numberInputSchemaJson}
      />,
    )

    const installBtn = screen.getByRole('button', { name: /install/i })
    await user.click(installBtn)

    await waitFor(() => {
      expect(apiClient.blueprints.installBlueprintWithInputs).toHaveBeenCalledOnce()
    })
  })

  it.each([['unreadable', '8.0.1'], ['out of range', '150'], ['fractional', '42,5']])(
    'disables Install while an optional number input holds %s text, and enables it once fixed',
    async (_case, typed) => {
      const user = setupUser()
      render(<InstallBlueprintDialog {...defaultProps} inputsSchemaJson={numberInputSchemaJson} />)
      const field = screen.getByLabelText(/brightness/i)

      await user.clear(field)
      await user.type(field, typed)
      expect(screen.getByRole('button', { name: /install/i })).toBeDisabled()

      await user.clear(field)
      await user.type(field, '42')
      await waitFor(() => expect(screen.getByRole('button', { name: /install/i })).toBeEnabled())
    },
  )

  it('disables Install button when required bindings are incomplete', () => {
    const requiredSchema = JSON.stringify([
      {
        name: 'motionSensor',
        label: 'Motion Sensor',
        required: true,
        selector: { type: 'device' },
      },
    ])
    render(
      <InstallBlueprintDialog
        {...defaultProps}
        inputsSchemaJson={requiredSchema}
      />,
    )
    const installBtn = screen.getByRole('button', { name: /install/i })
    expect(installBtn).toBeDisabled()
  })

  it('shows CSharp approval warning for community blueprints with scripts', () => {
    render(
      <InstallBlueprintDialog
        {...defaultProps}
        trustLevel="Community"
        hasCSharpScriptNodes={true}
        inputsSchemaJson={numberInputSchemaJson}
      />,
    )
    expect(
      screen.getByText(/contains custom c# script nodes/i),
    ).toBeInTheDocument()
  })

  it('offers the script approval the server asks for once the inputs resolve to a script, and retries with it', async () => {
    const user = setupUser()
    const install = vi.spyOn(apiClient.blueprints, 'installBlueprintWithInputs')
      .mockRejectedValueOnce(new ApiError('Forbidden', 403, 'script_approval_required', {
        status: 403, errorCode: 'script_approval_required', scriptNodeIds: ['chosen'],
      }))
      .mockResolvedValueOnce({
        workflowId: 'new-wf-id',
        workflowName: 'Motion-triggered Lights',
        requiresScriptApproval: false,
        scriptNodeIds: ['chosen'],
        outcome: 'Published',
        versionId: 'cccccccc-0000-4000-8000-000000000001',
        versionNumber: 1,
        diagnostics: [],
        versionPublished: true,
        publishDeferred: false,
        droppedSecrets: [],
      })

    render(<InstallBlueprintDialog {...defaultProps} trustLevel="Community" inputsSchemaJson={numberInputSchemaJson} />)
    expect(screen.queryByRole('checkbox')).not.toBeInTheDocument()

    await user.click(screen.getByRole('button', { name: /^install$/i }))

    expect(await screen.findByText(/runs custom script nodes \(chosen\)/i)).toBeInTheDocument()
    expect(screen.getByRole('button', { name: /^install$/i })).toBeDisabled()
    await user.click(screen.getByRole('checkbox', { name: /approve their execution/i }))
    await user.click(screen.getByRole('button', { name: /^install$/i }))

    await waitFor(() => expect(install).toHaveBeenCalledTimes(2))
    expect(install.mock.calls[0][2].approveScripts).toBeUndefined()
    expect(install.mock.calls[1][2].approveScripts).toBe(true)
  })

  it('shows success dialog after installation', async () => {
    const user = setupUser()
    vi.spyOn(apiClient.blueprints, 'installBlueprintWithInputs').mockResolvedValue({
      workflowId: 'new-wf-id',
      workflowName: 'Motion-triggered Lights',
      requiresScriptApproval: false,
      scriptNodeIds: [],
      outcome: 'Published',
      versionId: 'cccccccc-0000-4000-8000-000000000001',
      versionNumber: 1,
      diagnostics: [],
      versionPublished: true,
      publishDeferred: false,
      droppedSecrets: [],
    })

    render(
      <InstallBlueprintDialog
        {...defaultProps}
        inputsSchemaJson={numberInputSchemaJson}
      />,
    )

    await user.click(screen.getByRole('button', { name: /install/i }))

    const allInstalled = await screen.findAllByText(/blueprint installed/i)
    expect(allInstalled.length).toBeGreaterThanOrEqual(1)
    expect(await screen.findByText(/installed successfully/i)).toBeInTheDocument()
  })

  it('says an install that did not publish is not running yet, with the reason', async () => {
    const user = setupUser()
    vi.spyOn(apiClient.blueprints, 'installBlueprintWithInputs').mockResolvedValue({
      workflowId: 'new-wf-id',
      workflowName: 'Motion-triggered Lights',
      requiresScriptApproval: false,
      scriptNodeIds: [],
      outcome: 'DraftDoesNotCompile',
      versionId: 'cccccccc-0000-4000-8000-000000000001',
      versionNumber: 1,
      diagnostics: [{ ruleId: 'cycle', message: 'A cycle.', nodeId: 'n1', portName: null, canvasPath: [], blockSource: null }],
      versionPublished: false,
      publishDeferred: false,
      droppedSecrets: [],
    })

    render(<InstallBlueprintDialog {...defaultProps} inputsSchemaJson={numberInputSchemaJson} />)
    await user.click(screen.getByRole('button', { name: /install/i }))

    const answer = await screen.findByTestId('workflow-save-answer')
    expect(answer).toHaveTextContent(/not running yet/)
    expect(answer).toHaveTextContent(/does not compile/)
    expect(answer).toHaveTextContent('A cycle.')
    expect(screen.queryByText(/installed successfully/i)).not.toBeInTheDocument()
  })

  it('says an install whose publish is owed is not running yet: only Published and Unchanged read as done', async () => {
    const user = setupUser()
    vi.spyOn(apiClient.blueprints, 'installBlueprintWithInputs').mockResolvedValue({
      workflowId: 'new-wf-id',
      workflowName: 'Motion-triggered Lights',
      requiresScriptApproval: false,
      scriptNodeIds: [],
      outcome: 'PublishDeferred',
      versionId: 'cccccccc-0000-4000-8000-000000000001',
      versionNumber: 1,
      diagnostics: [],
      versionPublished: false,
      publishDeferred: true,
      droppedSecrets: [],
    })

    render(<InstallBlueprintDialog {...defaultProps} inputsSchemaJson={numberInputSchemaJson} />)
    await user.click(screen.getByRole('button', { name: /install/i }))

    const answer = await screen.findByTestId('workflow-save-answer')
    expect(answer).toHaveAttribute('data-outcome', 'PublishDeferred')
    expect(answer).toHaveTextContent(/not running yet/)
    expect(answer).toHaveTextContent(/publishing it could not be finished yet/)
    expect(screen.queryByText(/installed successfully/i)).not.toBeInTheDocument()
  })
})
