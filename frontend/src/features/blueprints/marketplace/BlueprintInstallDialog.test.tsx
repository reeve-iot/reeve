import { screen, waitFor } from '@testing-library/react'
import { setupUser } from '../../../test/userEvent'
import { afterEach, describe, expect, it, vi } from 'vitest'
import { queryClient } from '../../../lib/queryClient'
import { apiClient } from '../../../lib/api'
import { ApiError } from '../../../lib/apiErrors'
import { blueprintMarketplaceDetailFixture } from '../../../test/fixtures'
import { render } from '../../../test/render'
import { BlueprintInstallDialog } from './BlueprintInstallDialog'

afterEach(() => {
  vi.restoreAllMocks()
  queryClient.clear()
})

describe('BlueprintInstallDialog', () => {
  const defaultProps = {
    open: true,
    detail: blueprintMarketplaceDetailFixture,
    onClose: vi.fn(),
    onInstalled: vi.fn(),
  }

  it('renders dialog with blueprint name and version', () => {
    render(<BlueprintInstallDialog {...defaultProps} />)

    expect(screen.getByRole('dialog')).toBeInTheDocument()
    expect(screen.getByText(/install: motion-triggered lights/i)).toBeInTheDocument()
    expect(screen.getByText(/version 1\.0\.0/i)).toBeInTheDocument()
  })

  it('calls onClose when Cancel is clicked', async () => {
    const onClose = vi.fn()
    const user = setupUser()
    render(<BlueprintInstallDialog {...defaultProps} onClose={onClose} />)

    await user.click(screen.getByRole('button', { name: /cancel/i }))

    expect(onClose).toHaveBeenCalledOnce()
  })

  it('calls install API and onInstalled on successful install', async () => {
    const onInstalled = vi.fn()
    vi.spyOn(apiClient.blueprints, 'installMarketplaceBlueprint').mockResolvedValue({
      workflowId: 'wf-123',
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
    vi.spyOn(apiClient.blueprints, 'getInstalledBlueprints').mockResolvedValue([])
    vi.spyOn(apiClient.blueprints, 'listMarketplace').mockResolvedValue({ items: [], totalCount: 0, page: 1, pageSize: 30 })

    const user = setupUser()
    render(<BlueprintInstallDialog {...defaultProps} onInstalled={onInstalled} />)

    await user.click(screen.getByRole('button', { name: /^install$/i }))

    await waitFor(() => {
      expect(onInstalled).toHaveBeenCalledWith('wf-123', 'Motion-triggered Lights')
    })
  })

  it('sends the declared defaults when the user installs without touching the form', async () => {
    const installMock = vi.spyOn(apiClient.blueprints, 'installMarketplaceBlueprint').mockResolvedValue({
      workflowId: 'wf-123',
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
    vi.spyOn(apiClient.blueprints, 'getInstalledBlueprints').mockResolvedValue([])
    vi.spyOn(apiClient.blueprints, 'listMarketplace').mockResolvedValue({ items: [], totalCount: 0, page: 1, pageSize: 30 })

    const inputsSchemaJson = JSON.stringify([
      { name: 'on', label: 'Turn on', required: true, default: true, selector: { type: 'boolean' } },
      { name: 'delay', label: 'Delay', default: 5, selector: { type: 'number' } },
      { name: 'note', label: 'Note', required: false, selector: { type: 'room' } },
    ])
    const user = setupUser()
    render(<BlueprintInstallDialog {...defaultProps} detail={{ ...blueprintMarketplaceDetailFixture, inputsSchemaJson }} />)

    await user.click(screen.getByRole('button', { name: /^install$/i }))

    await waitFor(() => expect(installMock).toHaveBeenCalled())
    const body = installMock.mock.calls[0][2] as { inputBindings: Record<string, unknown> }
    expect(body.inputBindings).toEqual({ on: true, delay: 5 })
    expect(body.inputBindings.on).toBe(true)
  })

  it('lets the user install at once with a required boolean without a default and sends false', async () => {
    const installMock = vi.spyOn(apiClient.blueprints, 'installMarketplaceBlueprint').mockResolvedValue({
      workflowId: 'wf-123',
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
    vi.spyOn(apiClient.blueprints, 'getInstalledBlueprints').mockResolvedValue([])
    vi.spyOn(apiClient.blueprints, 'listMarketplace').mockResolvedValue({ items: [], totalCount: 0, page: 1, pageSize: 30 })

    const inputsSchemaJson = JSON.stringify([
      { name: 'power', label: 'Power', required: true, selector: { type: 'boolean' } },
    ])
    const user = setupUser()
    render(<BlueprintInstallDialog {...defaultProps} detail={{ ...blueprintMarketplaceDetailFixture, inputsSchemaJson }} />)

    const install = screen.getByRole('button', { name: /^install$/i })
    expect(install).toBeEnabled()
    await user.click(install)

    await waitFor(() => expect(installMock).toHaveBeenCalled())
    const body = installMock.mock.calls[0][2] as { inputBindings: Record<string, unknown> }
    expect(body.inputBindings).toEqual({ power: false })
  })

  it('asks for the script approval after an approval-required refusal of an install and retries with it', async () => {
    const onInstalled = vi.fn()
    const installMock = vi.spyOn(apiClient.blueprints, 'installMarketplaceBlueprint')
      .mockRejectedValueOnce(new ApiError('Forbidden', 403, 'script_approval_required', { status: 403, errorCode: 'script_approval_required', scriptNodeIds: ['chosen'] }))
      .mockResolvedValueOnce({
        workflowId: 'wf-123',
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
    vi.spyOn(apiClient.blueprints, 'getInstalledBlueprints').mockResolvedValue([])
    vi.spyOn(apiClient.blueprints, 'listMarketplace').mockResolvedValue({ items: [], totalCount: 0, page: 1, pageSize: 30 })

    const user = setupUser()
    render(<BlueprintInstallDialog {...defaultProps} onInstalled={onInstalled} />)

    await user.click(screen.getByRole('button', { name: /^install$/i }))

    expect(await screen.findByText(/runs custom script nodes \(chosen\)/i)).toBeInTheDocument()
    const install = screen.getByRole('button', { name: /^install$/i })
    expect(install).toBeDisabled()
    await user.click(screen.getByRole('checkbox', { name: /approve their execution/i }))
    await user.click(install)

    await waitFor(() => expect(onInstalled).toHaveBeenCalledWith('wf-123', 'Motion-triggered Lights'))
    expect(installMock.mock.calls[0][2].approveScripts).toBeUndefined()
    expect(installMock.mock.calls[1][2].approveScripts).toBe(true)
  })

  it('keeps the dialog open over an install that stayed a draft, and leaves it on Done', async () => {
    const onInstalled = vi.fn()
    vi.spyOn(apiClient.blueprints, 'installMarketplaceBlueprint').mockResolvedValue({
      workflowId: 'wf-123',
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
    vi.spyOn(apiClient.blueprints, 'getInstalledBlueprints').mockResolvedValue([])
    vi.spyOn(apiClient.blueprints, 'listMarketplace').mockResolvedValue({ items: [], totalCount: 0, page: 1, pageSize: 30 })

    const user = setupUser()
    render(<BlueprintInstallDialog {...defaultProps} onInstalled={onInstalled} />)
    await user.click(screen.getByRole('button', { name: /^install$/i }))

    expect(await screen.findByTestId('workflow-save-answer')).toHaveTextContent(/not published: publishing it could not be finished/)
    expect(onInstalled).not.toHaveBeenCalled()
    await user.click(screen.getByRole('button', { name: 'Done' }))
    expect(onInstalled).toHaveBeenCalledWith('wf-123', 'Motion-triggered Lights')
  })

  it('stays open over a published install that left a secret out, and leaves on Done', async () => {
    const onInstalled = vi.fn()
    vi.spyOn(apiClient.blueprints, 'installMarketplaceBlueprint').mockResolvedValue({
      workflowId: 'wf-123',
      workflowName: 'Motion-triggered Lights',
      requiresScriptApproval: false,
      scriptNodeIds: [],
      outcome: 'Published',
      versionId: 'cccccccc-0000-4000-8000-000000000001',
      versionNumber: 1,
      diagnostics: [],
      versionPublished: true,
      publishDeferred: false,
      droppedSecrets: [{ canvasPath: '', nodeId: 'http-1', input: 'Headers', key: 'Authorization', edgeId: 'e2', reason: 'protect-refused: key store offline' }],
    })
    vi.spyOn(apiClient.blueprints, 'getInstalledBlueprints').mockResolvedValue([])
    vi.spyOn(apiClient.blueprints, 'listMarketplace').mockResolvedValue({ items: [], totalCount: 0, page: 1, pageSize: 30 })

    const user = setupUser()
    render(<BlueprintInstallDialog {...defaultProps} onInstalled={onInstalled} />)
    await user.click(screen.getByRole('button', { name: /^install$/i }))

    const notice = await screen.findByTestId('dropped-secrets')
    expect(notice).toHaveTextContent("on the edge 'e2'")
    expect(notice).toHaveTextContent('it could not be protected: key store offline')
    expect(screen.queryByText(/not running yet/)).not.toBeInTheDocument()
    expect(onInstalled).not.toHaveBeenCalled()
    await user.click(screen.getByRole('button', { name: 'Done' }))
    expect(onInstalled).toHaveBeenCalledWith('wf-123', 'Motion-triggered Lights')
  })

  it('closes at once on a published install that left no secret out', async () => {
    const onInstalled = vi.fn()
    vi.spyOn(apiClient.blueprints, 'installMarketplaceBlueprint').mockResolvedValue({
      workflowId: 'wf-123',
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
    vi.spyOn(apiClient.blueprints, 'getInstalledBlueprints').mockResolvedValue([])
    vi.spyOn(apiClient.blueprints, 'listMarketplace').mockResolvedValue({ items: [], totalCount: 0, page: 1, pageSize: 30 })

    const user = setupUser()
    render(<BlueprintInstallDialog {...defaultProps} onInstalled={onInstalled} />)
    await user.click(screen.getByRole('button', { name: /^install$/i }))

    await waitFor(() => expect(onInstalled).toHaveBeenCalledWith('wf-123', 'Motion-triggered Lights'))
    expect(screen.queryByTestId('dropped-secrets')).not.toBeInTheDocument()
  })

  it('shows error alert when install fails', async () => {
    vi.spyOn(apiClient.blueprints, 'installMarketplaceBlueprint').mockRejectedValue(new Error('Install failed'))

    const user = setupUser()
    render(<BlueprintInstallDialog {...defaultProps} />)

    await user.click(screen.getByRole('button', { name: /^install$/i }))

    expect(await screen.findByText('Install failed')).toBeInTheDocument()
  })

  it('disables Install button while mutation is pending', async () => {
    vi.spyOn(apiClient.blueprints, 'installMarketplaceBlueprint').mockReturnValue(new Promise(() => {}))

    const user = setupUser()
    render(<BlueprintInstallDialog {...defaultProps} />)

    const installBtn = screen.getByRole('button', { name: /^install$/i })
    await user.click(installBtn)

    await waitFor(() => {
      expect(screen.getByRole('button', { name: /^install$/i })).toBeDisabled()
    })
  })

  it('keeps Install disabled while a number input holds text that is not a number', async () => {
    const detail = {
      ...blueprintMarketplaceDetailFixture,
      inputsSchemaJson: JSON.stringify([
        { name: 'rate', label: 'Rate', required: false, selector: { type: 'number' } },
      ]),
    }
    const user = setupUser()
    render(<BlueprintInstallDialog {...defaultProps} detail={detail} />)

    const rate = screen.getByLabelText(/rate/i)
    await user.type(rate, '8.0.1')
    expect(screen.getByRole('button', { name: /^install$/i })).toBeDisabled()

    await user.clear(rate)
    await user.type(rate, '42')
    expect(screen.getByRole('button', { name: /^install$/i })).toBeEnabled()
  })
})
