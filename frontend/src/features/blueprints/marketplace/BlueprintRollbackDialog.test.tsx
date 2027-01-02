import { answerDevice } from '../../../test/devices'
import { screen, waitFor } from '@testing-library/react'
import { setupUser } from '../../../test/userEvent'
import { http, HttpResponse } from 'msw'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { queryClient } from '../../../lib/queryClient'
import { apiClient } from '../../../lib/api'
import { ApiError } from '../../../lib/apiErrors'
import { CapabilityKind } from '../../../contracts/capabilityAvailability'
import { blueprintInstallationsFixture, blueprintsFixture, installedBlueprintsFixture } from '../../../test/fixtures'
import { render } from '../../../test/render'
import { server } from '../../../test/server'
import { BlueprintRollbackDialog } from './BlueprintRollbackDialog'
import type { TypedDeviceDetail } from '../../../contracts/typedDeviceContracts'

afterEach(() => {
  vi.restoreAllMocks()
  queryClient.clear()
})

const installedWithHistory = installedBlueprintsFixture[1]!

const installationOf = (id: string, workflowId: string, installedVersion: string) => ({
  ...blueprintInstallationsFixture[0]!,
  id,
  workflowId,
  repositoryId: installedWithHistory.repositoryId,
  blueprintId: installedWithHistory.blueprintSlug,
  installedVersion,
})

const kitchen = installationOf('11111111-1111-4111-8111-111111111111', '33333333-3333-4333-8333-333333333333', '2.1.0')
const hall = installationOf('22222222-2222-4222-8222-222222222222', '44444444-4444-4444-8444-444444444444', '2.0.0')

const priorVersion = (version: string) => ({
  version,
  isCurrentCached: false,
  isInstalled: true,
  isSoftDeleted: false,
  yanked: false,
  installedAtUtc: '2026-04-01T00:00:00Z',
})

beforeEach(() => {
  vi.spyOn(apiClient.blueprints, 'listInstallations').mockResolvedValue([kitchen])
})

describe('BlueprintRollbackDialog', () => {
  const defaultProps = {
    open: true,
    installed: installedWithHistory,
    onClose: vi.fn(),
    onRolledBack: vi.fn(),
  }

  it('renders current version in dialog', async () => {
    vi.spyOn(apiClient.blueprints, 'getMarketplaceVersions').mockResolvedValue([])

    render(<BlueprintRollbackDialog {...defaultProps} />)

    expect(await screen.findByText(/rollback: temperature alert/i)).toBeInTheDocument()
    expect(await screen.findByText(/current version/i)).toBeInTheDocument()
    expect(await screen.findByText('2.1.0')).toBeInTheDocument()
  })

  it('renders prior version list items', async () => {
    vi.spyOn(apiClient.blueprints, 'getMarketplaceVersions').mockResolvedValue([
      { version: '2.0.0', isCurrentCached: false, isInstalled: true, isSoftDeleted: false, yanked: false, installedAtUtc: '2026-04-01T00:00:00Z' },
      { version: '1.9.0', isCurrentCached: false, isInstalled: true, isSoftDeleted: false, yanked: false, installedAtUtc: '2026-03-01T00:00:00Z' },
    ])

    render(<BlueprintRollbackDialog {...defaultProps} />)

    expect(await screen.findByText('2.0.0')).toBeInTheDocument()
    expect(screen.getByText('1.9.0')).toBeInTheDocument()
  })

  it('calls onClose when Cancel is clicked', async () => {
    vi.spyOn(apiClient.blueprints, 'getMarketplaceVersions').mockResolvedValue([])
    const onClose = vi.fn()
    const user = setupUser()

    render(<BlueprintRollbackDialog {...defaultProps} onClose={onClose} />)

    await user.click(screen.getByRole('button', { name: /cancel/i }))

    expect(onClose).toHaveBeenCalledOnce()
  })

  it('calls rollback API and onRolledBack when version selected and confirmed', async () => {
    vi.spyOn(apiClient.blueprints, 'getMarketplaceVersions').mockResolvedValue([
      { version: '2.0.0', isCurrentCached: false, isInstalled: true, isSoftDeleted: false, yanked: false, installedAtUtc: '2026-04-01T00:00:00Z' },
    ])
    vi.spyOn(apiClient.blueprints, 'rollbackMarketplaceBlueprint').mockResolvedValue({
      workflowId: 'wf-456',
      workflowName: 'Temperature Alert',
      fromVersion: '2.1.0',
      toVersion: '2.0.0',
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

    const onRolledBack = vi.fn()
    const user = setupUser()

    render(<BlueprintRollbackDialog {...defaultProps} onRolledBack={onRolledBack} />)

    await screen.findByText('2.0.0')
    await user.click(screen.getByText('2.0.0'))
    await user.click(screen.getByRole('button', { name: /rollback to 2\.0\.0/i }))

    await waitFor(() => {
      expect(onRolledBack).toHaveBeenCalledWith('2.0.0')
    })
  })

  const rollbackAnswer = () => ({
    workflowId: 'wf-456',
    workflowName: 'Temperature Alert',
    fromVersion: '2.1.0',
    toVersion: '2.0.0',
    outcome: 'Published' as const,
    versionId: 'cccccccc-0000-4000-8000-000000000001',
    versionNumber: 1,
    diagnostics: [],
    versionPublished: true,
    publishDeferred: false,
    droppedSecrets: [],
  })

  it('warns that changes made by hand are overwritten', async () => {
    vi.spyOn(apiClient.blueprints, 'getMarketplaceVersions').mockResolvedValue([])

    render(<BlueprintRollbackDialog {...defaultProps} />)

    expect(await screen.findByText(/overwrites any changes made to it by hand/i)).toBeInTheDocument()
  })

  it('names the installation that was picked and shows its version', async () => {
    vi.spyOn(apiClient.blueprints, 'listInstallations').mockResolvedValue([kitchen, hall])
    vi.spyOn(apiClient.workflows, 'list').mockResolvedValue([])
    vi.spyOn(apiClient.blueprints, 'getMarketplaceVersions').mockResolvedValue([priorVersion('1.9.0')])
    const rollback = vi.spyOn(apiClient.blueprints, 'rollbackMarketplaceBlueprint').mockResolvedValue(rollbackAnswer())
    const user = setupUser()

    render(<BlueprintRollbackDialog {...defaultProps} />)

    expect(screen.queryByText(/current version/i)).not.toBeInTheDocument()
    await user.click(await screen.findByText('Version 2.0.0'))
    expect(screen.getByText(/current version/i)).toHaveTextContent('2.0.0')
    await user.click(await screen.findByText('1.9.0'))
    await user.click(screen.getByRole('button', { name: /rollback to 1\.9\.0/i }))

    await waitFor(() => {
      expect(rollback).toHaveBeenCalledWith(
        installedWithHistory.repositoryId,
        installedWithHistory.blueprintSlug,
        { version: '1.9.0', installationId: hall.id },
        undefined,
        undefined,
      )
    })
  })

  it('asks for the values the version needs and resends them', async () => {
    vi.spyOn(apiClient.blueprints, 'getMarketplaceVersions').mockResolvedValue([priorVersion('2.0.0')])
    const delay = { name: 'delay', label: 'Delay', required: true, selector: { type: 'number' } }
    const rollback = vi.spyOn(apiClient.blueprints, 'rollbackMarketplaceBlueprint')
      .mockRejectedValueOnce(new ApiError('needs values', 409, 'rollback_inputs_required', {
        inputsSchemaJson: JSON.stringify([delay]),
      }))
      .mockResolvedValue(rollbackAnswer())
    const user = setupUser()

    render(<BlueprintRollbackDialog {...defaultProps} />)

    await user.click(await screen.findByText('2.0.0'))
    await user.click(screen.getByRole('button', { name: /rollback to 2\.0\.0/i }))
    const field = await screen.findByLabelText(/delay/i)
    expect(screen.getByRole('button', { name: /rollback to 2\.0\.0/i })).toBeDisabled()
    await user.type(field, '5')
    await user.click(screen.getByRole('button', { name: /rollback to 2\.0\.0/i }))

    await waitFor(() => {
      expect(rollback).toHaveBeenLastCalledWith(
        installedWithHistory.repositoryId,
        installedWithHistory.blueprintSlug,
        { version: '2.0.0', installationId: kitchen.id, inputBindings: { delay: 5 } },
        undefined,
        undefined,
      )
    })
  })

  it('asks for a capability on its own against the device the installation already has', async () => {
    const deviceId = '55555555-5555-4555-8555-555555555555'
    vi.spyOn(apiClient.blueprints, 'listInstallations').mockResolvedValue([
      { ...kitchen, inputBindingsJson: JSON.stringify({ socket: deviceId }) },
    ])
    answerDevice({
      id: deviceId,
      availabilityDescriptor: {
        capabilities: [{ key: 'outlet.isOn', kind: CapabilityKind.Toggle, controllable: true, label: 'Power' }],
      },
    } as unknown as TypedDeviceDetail)
    vi.spyOn(apiClient.blueprints, 'getMarketplaceVersions').mockResolvedValue([priorVersion('2.0.0')])
    const capability = {
      name: 'cap',
      label: 'Socket capability',
      required: true,
      selector: { type: 'capability', deviceInputName: 'socket' },
    }
    const rollback = vi.spyOn(apiClient.blueprints, 'rollbackMarketplaceBlueprint')
      .mockRejectedValueOnce(new ApiError('needs values', 409, 'rollback_inputs_required', {
        inputsSchemaJson: JSON.stringify([capability]),
      }))
      .mockResolvedValue(rollbackAnswer())
    const user = setupUser()

    render(<BlueprintRollbackDialog {...defaultProps} />)

    await user.click(await screen.findByText('2.0.0'))
    await user.click(screen.getByRole('button', { name: /rollback to 2\.0\.0/i }))
    await user.click(await screen.findByRole('combobox', { name: /socket capability/i }))
    await user.click(await screen.findByRole('option', { name: 'Power' }))
    await user.click(screen.getByRole('button', { name: /rollback to 2\.0\.0/i }))

    await waitFor(() => {
      expect(rollback).toHaveBeenLastCalledWith(
        installedWithHistory.repositoryId,
        installedWithHistory.blueprintSlug,
        { version: '2.0.0', installationId: kitchen.id, inputBindings: { cap: 'outlet.isOn' } },
        undefined,
        undefined,
      )
    })
  })

  it('lists a version installed more than once only once', async () => {
    vi.spyOn(apiClient.blueprints, 'getMarketplaceVersions').mockResolvedValue([
      priorVersion('2.0.0'),
      { ...priorVersion('2.0.0'), installedAtUtc: '2026-03-01T00:00:00Z' },
    ])

    render(<BlueprintRollbackDialog {...defaultProps} />)

    expect(await screen.findAllByText('2.0.0')).toHaveLength(1)
  })

  it('asks before discarding a draft and resends with the discard', async () => {
    vi.spyOn(apiClient.blueprints, 'getMarketplaceVersions').mockResolvedValue([priorVersion('2.0.0')])
    const rollback = vi.spyOn(apiClient.blueprints, 'rollbackMarketplaceBlueprint')
      .mockRejectedValueOnce(new ApiError('draft', 409, 'draft_discard_required'))
      .mockResolvedValue(rollbackAnswer())
    const user = setupUser()

    render(<BlueprintRollbackDialog {...defaultProps} />)

    await user.click(await screen.findByText('2.0.0'))
    await user.click(screen.getByRole('button', { name: /rollback to 2\.0\.0/i }))
    await user.click(await screen.findByRole('checkbox', { name: /discard my draft changes/i }))
    await user.click(screen.getByRole('button', { name: /rollback to 2\.0\.0/i }))

    await waitFor(() => {
      expect(rollback).toHaveBeenLastCalledWith(
        installedWithHistory.repositoryId,
        installedWithHistory.blueprintSlug,
        { version: '2.0.0', installationId: kitchen.id },
        undefined,
        true,
      )
    })
  })

  it('sends the approval flag when a community blueprint is rolled back with the box ticked', async () => {
    vi.spyOn(apiClient.blueprints, 'getMarketplaceVersions').mockResolvedValue([
      { version: '2.0.0', isCurrentCached: false, isInstalled: true, isSoftDeleted: false, yanked: false, installedAtUtc: '2026-04-01T00:00:00Z' },
    ])
    vi.spyOn(apiClient.blueprints, 'getBlueprintDetails').mockResolvedValue({
      ...blueprintsFixture[0]!,
      trustLevel: 'Community',
      hasCSharpScriptNodes: true,
      scriptNodeIds: ['script'],
      minPlatformVersion: null,
      contentJson: null,
      inputsSchemaJson: null,
    })
    const rollback = vi.spyOn(apiClient.blueprints, 'rollbackMarketplaceBlueprint').mockResolvedValue({
      workflowId: 'wf-456',
      workflowName: 'Temperature Alert',
      fromVersion: '2.1.0',
      toVersion: '2.0.0',
      outcome: 'Published',
      versionId: 'cccccccc-0000-4000-8000-000000000001',
      versionNumber: 1,
      diagnostics: [],
      versionPublished: true,
      publishDeferred: false,
      droppedSecrets: [],
    })
    vi.spyOn(apiClient.blueprints, 'getInstalledBlueprints').mockResolvedValue([])
    const user = setupUser()

    render(<BlueprintRollbackDialog {...defaultProps} />)

    await user.click(await screen.findByText('2.0.0'))
    await user.click(await screen.findByRole('checkbox', { name: /approve their execution/i }))
    await user.click(screen.getByRole('button', { name: /rollback to 2\.0\.0/i }))

    await waitFor(() =>
      expect(rollback).toHaveBeenCalledWith(
        installedWithHistory.repositoryId,
        installedWithHistory.blueprintSlug,
        { version: '2.0.0', installationId: kitchen.id },
        true,
        undefined,
      ),
    )
  })

  const approvalAsked = () =>
    new ApiError('approval needed', 403, 'script_approval_required', { scriptNodeIds: ['script-1'] })

  it('offers the approval the server asks for when the details cannot be loaded', async () => {
    vi.spyOn(apiClient.blueprints, 'getBlueprintDetails').mockRejectedValue(new ApiError('gone', 404))
    vi.spyOn(apiClient.blueprints, 'getMarketplaceVersions').mockResolvedValue([priorVersion('2.0.0')])
    const rollback = vi.spyOn(apiClient.blueprints, 'rollbackMarketplaceBlueprint')
      .mockRejectedValueOnce(approvalAsked())
      .mockResolvedValue(rollbackAnswer())
    const user = setupUser()

    render(<BlueprintRollbackDialog {...defaultProps} />)

    await user.click(await screen.findByText('2.0.0'))
    const button = screen.getByRole('button', { name: /rollback to 2\.0\.0/i })
    await user.click(button)
    const checkbox = await screen.findByRole('checkbox', { name: /approve their execution/i })
    expect(screen.getByText(/script-1/)).toBeInTheDocument()
    expect(screen.queryByText('approval needed')).not.toBeInTheDocument()
    expect(button).toBeDisabled()
    await user.click(checkbox)
    await user.click(button)

    await waitFor(() =>
      expect(rollback).toHaveBeenLastCalledWith(
        installedWithHistory.repositoryId,
        installedWithHistory.blueprintSlug,
        { version: '2.0.0', installationId: kitchen.id },
        true,
        undefined,
      ),
    )
  })

  it('keeps the approval while the server goes on to ask for values and a draft discard', async () => {
    vi.spyOn(apiClient.blueprints, 'getMarketplaceVersions').mockResolvedValue([priorVersion('2.0.0')])
    const delay = { name: 'delay', label: 'Delay', required: true, selector: { type: 'number' } }
    const rollback = vi.spyOn(apiClient.blueprints, 'rollbackMarketplaceBlueprint')
      .mockRejectedValueOnce(approvalAsked())
      .mockRejectedValueOnce(new ApiError('needs values', 409, 'rollback_inputs_required', {
        inputsSchemaJson: JSON.stringify([delay]),
      }))
      .mockRejectedValueOnce(new ApiError('draft', 409, 'draft_discard_required'))
      .mockResolvedValue(rollbackAnswer())
    const user = setupUser()

    render(<BlueprintRollbackDialog {...defaultProps} />)

    await user.click(await screen.findByText('2.0.0'))
    const button = screen.getByRole('button', { name: /rollback to 2\.0\.0/i })
    await user.click(button)
    await user.click(await screen.findByRole('checkbox', { name: /approve their execution/i }))
    await user.click(button)
    await user.type(await screen.findByLabelText(/delay/i), '5')
    await user.click(button)
    await user.click(await screen.findByRole('checkbox', { name: /discard my draft changes/i }))
    await user.click(button)

    await waitFor(() => expect(rollback).toHaveBeenCalledTimes(4))
    expect(rollback).toHaveBeenLastCalledWith(
      installedWithHistory.repositoryId,
      installedWithHistory.blueprintSlug,
      { version: '2.0.0', installationId: kitchen.id, inputBindings: { delay: 5 } },
      true,
      true,
    )
  })

  it('asks for the approval again after another version is picked', async () => {
    vi.spyOn(apiClient.blueprints, 'getMarketplaceVersions').mockResolvedValue([
      priorVersion('2.0.0'),
      priorVersion('1.9.0'),
    ])
    const rollback = vi.spyOn(apiClient.blueprints, 'rollbackMarketplaceBlueprint')
      .mockRejectedValueOnce(approvalAsked())
      .mockResolvedValue(rollbackAnswer())
    const user = setupUser()

    render(<BlueprintRollbackDialog {...defaultProps} />)

    await user.click(await screen.findByText('2.0.0'))
    await user.click(screen.getByRole('button', { name: /rollback to 2\.0\.0/i }))
    await user.click(await screen.findByRole('checkbox', { name: /approve their execution/i }))
    await user.click(screen.getByText('1.9.0'))
    expect(screen.queryByRole('checkbox', { name: /approve their execution/i })).not.toBeInTheDocument()
    await user.click(screen.getByRole('button', { name: /rollback to 1\.9\.0/i }))

    await waitFor(() =>
      expect(rollback).toHaveBeenLastCalledWith(
        installedWithHistory.repositoryId,
        installedWithHistory.blueprintSlug,
        { version: '1.9.0', installationId: kitchen.id },
        undefined,
        undefined,
      ),
    )
  })

  describe('script approval over the wire', () => {
    const base = `/api/blueprints/marketplace/${installedWithHistory.repositoryId}/${installedWithHistory.blueprintSlug}`

    function stubServer(trustLevel: 'Community' | 'Verified') {
      const requests: URL[] = []
      server.use(
        http.get(base + '/versions', () =>
          HttpResponse.json([
            { version: '2.0.0', isCurrentCached: false, isInstalled: true, isSoftDeleted: false, yanked: false, installedAtUtc: '2026-04-01T00:00:00Z' },
          ]),
        ),
        http.get(`/api/blueprints/${installedWithHistory.repositoryId}/${installedWithHistory.blueprintSlug}`, () =>
          HttpResponse.json({
            ...blueprintsFixture[0]!,
            trustLevel,
            hasCSharpScriptNodes: true,
            scriptNodeIds: ['script'],
            minPlatformVersion: null,
            contentJson: null,
            inputsSchemaJson: null,
          }),
        ),
        http.post(base + '/rollback', ({ request }) => {
          requests.push(new URL(request.url))
          return HttpResponse.json({
            workflowId: 'bbbbbbbb-0000-4000-8000-000000000002',
            workflowName: 'Temperature Alert',
            fromVersion: '2.1.0',
            toVersion: '2.0.0',
            outcome: 'Published',
            versionId: 'cccccccc-0000-4000-8000-000000000001',
            versionNumber: 1,
            diagnostics: [],
            versionPublished: true,
            publishDeferred: false,
            droppedSecrets: [],
          })
        }),
      )
      return requests
    }

    it('blocks a community rollback until the box is ticked, then sends the approval', async () => {
      const requests = stubServer('Community')
      const onRolledBack = vi.fn()
      const user = setupUser()

      render(<BlueprintRollbackDialog {...defaultProps} onRolledBack={onRolledBack} />)

      await user.click(await screen.findByText('2.0.0'))
      const checkbox = await screen.findByRole('checkbox', { name: /approve their execution/i })
      const button = screen.getByRole('button', { name: /rollback to 2\.0\.0/i })
      expect(button).toBeDisabled()

      await user.click(checkbox)
      expect(button).toBeEnabled()
      await user.click(button)

      await waitFor(() => expect(onRolledBack).toHaveBeenCalledWith('2.0.0'))
      expect(requests).toHaveLength(1)
      expect(requests[0]!.searchParams.get('approveScripts')).toBe('true')
    })

    it('asks for no approval on a verified repository', async () => {
      const requests = stubServer('Verified')
      const onRolledBack = vi.fn()
      const user = setupUser()

      render(<BlueprintRollbackDialog {...defaultProps} onRolledBack={onRolledBack} />)

      await user.click(await screen.findByText('2.0.0'))
      const button = screen.getByRole('button', { name: /rollback to 2\.0\.0/i })
      await waitFor(() => expect(button).toBeEnabled())
      expect(screen.queryByRole('checkbox')).not.toBeInTheDocument()
      await user.click(button)

      await waitFor(() => expect(onRolledBack).toHaveBeenCalledWith('2.0.0'))
      expect(requests[0]!.searchParams.has('approveScripts')).toBe(false)
    })
  })
})
