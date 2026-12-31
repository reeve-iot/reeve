import { screen, waitFor } from '@testing-library/react'
import { setupUser } from '../../test/userEvent'
import { afterEach, describe, expect, it, vi } from 'vitest'
import { apiClient } from '../../lib/api'
import { queryClient } from '../../lib/queryClient'
import { ApiError } from '../../lib/apiErrors'
import { blueprintInstallationsFixture } from '../../test/fixtures'
import { render } from '../../test/render'
import { RepairBlueprintDialog } from './RepairBlueprintDialog'

afterEach(() => {
  vi.restoreAllMocks()
  queryClient.clear()
})

const installation = blueprintInstallationsFixture[1]

const mockDetails = {
  blueprintId: 'bp-temp-alert',
  repositoryId: installation.repositoryId,
  repositoryName: 'Official Blueprints',
  trustLevel: 'Verified' as const,
  name: 'Temperature Alert',
  version: '2.1.0',
  tags: [],
  author: 'Reeve Team',
  description: 'Temperature alert',
  minPlatformVersion: null,
  installedVersion: null,
  updateAvailable: false,
  yanked: false,
  installedYanked: false,
  contentJson: null,
  isTampered: false,
  hasCSharpScriptNodes: false,
  scriptNodeIds: [],
  inputsSchemaJson: JSON.stringify([
    {
      name: 'brightness',
      label: 'Brightness',
      required: false,
      default: 80,
      selector: { type: 'number', min: 1, max: 100, step: 1, unit: '%' },
    },
  ]),
}

function stubApis({
  bindingErrors = [],
  installedVersion = installation.installedVersion,
}: { bindingErrors?: unknown[]; installedVersion?: string } = {}) {
  vi.spyOn(apiClient.blueprints, 'getInstallation').mockResolvedValue({ ...installation, installedVersion })
  vi.spyOn(apiClient.blueprints, 'getBlueprintDetails').mockResolvedValue(mockDetails)
  vi.spyOn(apiClient.blueprints, 'getBindingErrors').mockResolvedValue(
    bindingErrors as ReturnType<typeof apiClient.blueprints.getBindingErrors> extends Promise<infer T> ? T : never,
  )
}

describe('RepairBlueprintDialog', () => {
  it('renders the dialog title', async () => {
    stubApis()
    render(
      <RepairBlueprintDialog
        installationId={installation.id}
        repoId={installation.repositoryId}
        blueprintId={installation.blueprintId}
        onClose={vi.fn()}
        onRepaired={vi.fn()}
      />,
    )
    expect(await screen.findByText(/repair blueprint bindings/i)).toBeInTheDocument()
  })

  it('shows the BlueprintInputForm once data loads', async () => {
    stubApis()
    render(
      <RepairBlueprintDialog
        installationId={installation.id}
        repoId={installation.repositoryId}
        blueprintId={installation.blueprintId}
        onClose={vi.fn()}
        onRepaired={vi.fn()}
      />,
    )
    expect(await screen.findByLabelText(/brightness/i)).toBeInTheDocument()
  })

  it('shows a warning alert describing broken bindings', async () => {
    stubApis({
      bindingErrors: [{ inputName: 'brightness', errorCode: 'number.above_max', detail: null }],
    })
    render(
      <RepairBlueprintDialog
        installationId={installation.id}
        repoId={installation.repositoryId}
        blueprintId={installation.blueprintId}
        onClose={vi.fn()}
        onRepaired={vi.fn()}
      />,
    )
    expect(
      await screen.findByText(/1 binding\(s\) no longer resolve/i),
    ).toBeInTheDocument()
  })

  it('tells the operator a repair moves the installation to the latest version', async () => {
    stubApis({ installedVersion: '1.3.0' })
    render(
      <RepairBlueprintDialog
        installationId={installation.id}
        repoId={installation.repositoryId}
        blueprintId={installation.blueprintId}
        onClose={vi.fn()}
        onRepaired={vi.fn()}
      />,
    )
    expect(await screen.findByText(/moves this installation from v1\.3\.0 to\s+v2\.1\.0/i)).toBeInTheDocument()
  })

  it('shows no move notice when the installation already runs the latest version', async () => {
    stubApis({ installedVersion: mockDetails.version })
    render(
      <RepairBlueprintDialog
        installationId={installation.id}
        repoId={installation.repositoryId}
        blueprintId={installation.blueprintId}
        onClose={vi.fn()}
        onRepaired={vi.fn()}
      />,
    )
    await screen.findByLabelText(/brightness/i)
    expect(screen.queryByText(/moves this installation/i)).not.toBeInTheDocument()
  })

  it('sends the approval flag when a community blueprint with scripts is repaired with the box ticked', async () => {
    const user = setupUser()
    stubApis()
    vi.spyOn(apiClient.blueprints, 'getBlueprintDetails').mockResolvedValue({
      ...mockDetails,
      trustLevel: 'Community',
      hasCSharpScriptNodes: true,
      scriptNodeIds: ['script'],
    })
    const repairMock = vi.spyOn(apiClient.blueprints, 'repairInstallation').mockResolvedValue(installation)

    render(
      <RepairBlueprintDialog
        installationId={installation.id}
        repoId={installation.repositoryId}
        blueprintId={installation.blueprintId}
        onClose={vi.fn()}
        onRepaired={vi.fn()}
      />,
    )

    await screen.findByLabelText(/brightness/i)
    const repairBtn = screen.getByRole('button', { name: /^repair$/i })
    expect(repairBtn).toBeDisabled()
    await user.click(screen.getByRole('checkbox', { name: /approve their execution/i }))
    await user.click(repairBtn)

    await waitFor(() => expect(repairMock).toHaveBeenCalledWith(installation.id, expect.anything(), true, undefined))
  })

  it('asks for the script approval after an approval-required refusal of a repair and retries with it', async () => {
    const user = setupUser()
    stubApis()
    const repairMock = vi.spyOn(apiClient.blueprints, 'repairInstallation')
      .mockRejectedValueOnce(new ApiError('Forbidden', 403, 'script_approval_required', { status: 403, errorCode: 'script_approval_required', scriptNodeIds: ['chosen'] }))
      .mockResolvedValueOnce(installation)

    render(
      <RepairBlueprintDialog
        installationId={installation.id}
        repoId={installation.repositoryId}
        blueprintId={installation.blueprintId}
        onClose={vi.fn()}
        onRepaired={vi.fn()}
      />,
    )

    await screen.findByLabelText(/brightness/i)
    expect(screen.queryByRole('checkbox', { name: /approve their execution/i })).not.toBeInTheDocument()
    await user.click(screen.getByRole('button', { name: /^repair$/i }))

    expect(await screen.findByText(/runs custom script nodes \(chosen\)/i)).toBeInTheDocument()
    const repairBtn = screen.getByRole('button', { name: /^repair$/i })
    expect(repairBtn).toBeDisabled()
    await user.click(screen.getByRole('checkbox', { name: /approve their execution/i }))
    await user.click(repairBtn)

    await waitFor(() => expect(repairMock).toHaveBeenCalledTimes(2))
    expect(repairMock.mock.calls[0][2]).toBeUndefined()
    expect(repairMock.mock.calls[1][2]).toBe(true)
  })

  it('asks to discard the unpublished draft after a draft refusal of a repair and retries with the confirmation', async () => {
    const user = setupUser()
    stubApis()
    const repairMock = vi.spyOn(apiClient.blueprints, 'repairInstallation')
      .mockRejectedValueOnce(new ApiError('Conflict', 409, 'draft_discard_required', { status: 409, errorCode: 'draft_discard_required' }))
      .mockResolvedValueOnce(installation)

    render(
      <RepairBlueprintDialog
        installationId={installation.id}
        repoId={installation.repositoryId}
        blueprintId={installation.blueprintId}
        onClose={vi.fn()}
        onRepaired={vi.fn()}
      />,
    )

    await screen.findByLabelText(/brightness/i)
    await user.click(screen.getByRole('button', { name: /^repair$/i }))

    expect(await screen.findByText(/unpublished draft changes/i)).toBeInTheDocument()
    const repairBtn = screen.getByRole('button', { name: /^repair$/i })
    expect(repairBtn).toBeDisabled()
    await user.click(screen.getByRole('checkbox', { name: /discard my draft/i }))
    await user.click(repairBtn)

    await waitFor(() => expect(repairMock).toHaveBeenCalledTimes(2))
    expect(repairMock.mock.calls[0][3]).toBeUndefined()
    expect(repairMock.mock.calls[1][3]).toBe(true)
  })

  it('calls onClose when Cancel is clicked', async () => {
    const user = setupUser()
    const onClose = vi.fn()
    stubApis()
    render(
      <RepairBlueprintDialog
        installationId={installation.id}
        repoId={installation.repositoryId}
        blueprintId={installation.blueprintId}
        onClose={onClose}
        onRepaired={vi.fn()}
      />,
    )
    const cancelBtn = await screen.findByRole('button', { name: /cancel/i })
    await user.click(cancelBtn)
    expect(onClose).toHaveBeenCalledOnce()
  })

  it('calls repairInstallation on submit and fires onRepaired on success', async () => {
    const user = setupUser()
    const onRepaired = vi.fn()
    stubApis()
    const repairMock = vi
      .spyOn(apiClient.blueprints, 'repairInstallation')
      .mockResolvedValue(installation)

    render(
      <RepairBlueprintDialog
        installationId={installation.id}
        repoId={installation.repositoryId}
        blueprintId={installation.blueprintId}
        onClose={vi.fn()}
        onRepaired={onRepaired}
      />,
    )

    await screen.findByLabelText(/brightness/i)

    const repairBtn = screen.getByRole('button', { name: /^repair$/i })
    await user.click(repairBtn)

    await waitFor(() => {
      expect(repairMock).toHaveBeenCalledOnce()
      expect(onRepaired).toHaveBeenCalledOnce()
    })
  })

  it('shows an error alert when repair mutation fails', async () => {
    const user = setupUser()
    stubApis()
    vi.spyOn(apiClient.blueprints, 'repairInstallation').mockRejectedValue(
      new Error('Validation failed'),
    )

    render(
      <RepairBlueprintDialog
        installationId={installation.id}
        repoId={installation.repositoryId}
        blueprintId={installation.blueprintId}
        onClose={vi.fn()}
        onRepaired={vi.fn()}
      />,
    )

    await screen.findByLabelText(/brightness/i)
    const repairBtn = screen.getByRole('button', { name: /^repair$/i })
    await user.click(repairBtn)

    expect(await screen.findByText(/validation failed|repair failed/i)).toBeInTheDocument()
  })

  const renderDialog = () => render(
    <RepairBlueprintDialog
      installationId={installation.id}
      repoId={installation.repositoryId}
      blueprintId={installation.blueprintId}
      onClose={vi.fn()}
      onRepaired={vi.fn()}
    />,
  )

  it('sends the declared default for a stored binding that is null', async () => {
    vi.spyOn(apiClient.blueprints, 'getInstallation').mockResolvedValue({ ...installation, inputBindingsJson: '{"brightness":null}' })
    vi.spyOn(apiClient.blueprints, 'getBlueprintDetails').mockResolvedValue(mockDetails)
    vi.spyOn(apiClient.blueprints, 'getBindingErrors').mockResolvedValue([])
    const repairMock = vi.spyOn(apiClient.blueprints, 'repairInstallation').mockResolvedValue(installation)
    const user = setupUser()
    renderDialog()

    const repairButton = await screen.findByRole('button', { name: /^repair$/i })
    await waitFor(() => expect(repairButton).toBeEnabled())
    await user.click(repairButton)

    await waitFor(() => expect(repairMock).toHaveBeenCalled())
    expect(repairMock.mock.calls[0][1]).toEqual({ inputBindings: { brightness: 80 } })
  })

  it('keeps the stored bindings when the input schema cannot be loaded', async () => {
    vi.spyOn(apiClient.blueprints, 'getInstallation').mockResolvedValue({ ...installation, inputBindingsJson: '{"brightness":42}' })
    vi.spyOn(apiClient.blueprints, 'getBlueprintDetails').mockRejectedValue(new Error('boom'))
    vi.spyOn(apiClient.blueprints, 'getBindingErrors').mockResolvedValue([])
    const repairMock = vi.spyOn(apiClient.blueprints, 'repairInstallation').mockResolvedValue(installation)
    const user = setupUser()
    renderDialog()

    const repairButton = await screen.findByRole('button', { name: /^repair$/i })
    await waitFor(() => expect(repairButton).toBeEnabled())
    await user.click(repairButton)

    await waitFor(() => expect(repairMock).toHaveBeenCalled())
    expect(repairMock.mock.calls[0][1]).toEqual({ inputBindings: { brightness: 42 } })
  })
})
