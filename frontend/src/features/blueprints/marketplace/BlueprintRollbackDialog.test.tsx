import { screen, waitFor } from '@testing-library/react'
import { setupUser } from '../../../test/userEvent'
import { http, HttpResponse } from 'msw'
import { afterEach, describe, expect, it, vi } from 'vitest'
import { queryClient } from '../../../lib/queryClient'
import { apiClient } from '../../../lib/api'
import { blueprintsFixture, installedBlueprintsFixture } from '../../../test/fixtures'
import { render } from '../../../test/render'
import { server } from '../../../test/server'
import { BlueprintRollbackDialog } from './BlueprintRollbackDialog'

afterEach(() => {
  vi.restoreAllMocks()
  queryClient.clear()
})

const installedWithHistory = installedBlueprintsFixture[1]!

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
    expect(screen.getByText(/current version/i)).toBeInTheDocument()
    expect(screen.getByText('2.1.0')).toBeInTheDocument()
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

  it('says a rollback whose workflow did not publish is not running yet', async () => {
    vi.spyOn(apiClient.blueprints, 'getMarketplaceVersions').mockResolvedValue([
      { version: '2.0.0', isCurrentCached: false, isInstalled: true, isSoftDeleted: false, yanked: false, installedAtUtc: '2026-04-01T00:00:00Z' },
    ])
    vi.spyOn(apiClient.blueprints, 'rollbackMarketplaceBlueprint').mockResolvedValue({
      workflowId: 'wf-456',
      workflowName: 'Temperature Alert',
      fromVersion: '2.1.0',
      toVersion: '2.0.0',
      outcome: 'DraftDoesNotCompile',
      versionId: 'cccccccc-0000-4000-8000-000000000001',
      versionNumber: 3,
      diagnostics: [{ ruleId: 'cycle', message: 'A cycle.', nodeId: 'n1', portName: null, canvasPath: [], blockSource: null }],
      versionPublished: false,
      publishDeferred: false,
      droppedSecrets: [],
    })
    vi.spyOn(apiClient.blueprints, 'getInstalledBlueprints').mockResolvedValue([])
    vi.spyOn(apiClient.blueprints, 'listMarketplace').mockResolvedValue({ items: [], totalCount: 0, page: 1, pageSize: 30 })
    const onRolledBack = vi.fn()
    const user = setupUser()

    render(<BlueprintRollbackDialog {...defaultProps} onRolledBack={onRolledBack} />)
    await user.click(await screen.findByText('2.0.0'))
    await user.click(screen.getByRole('button', { name: /rollback to 2\.0\.0/i }))

    const answer = await screen.findByTestId('workflow-save-answer')
    expect(answer).toHaveTextContent(/not running yet/)
    expect(answer).toHaveTextContent('A cycle.')
    expect(onRolledBack).not.toHaveBeenCalled()
  })

  const rollbackAnswer = (droppedSecrets: { canvasPath: string; nodeId: string; input: string; key: string; edgeId: string | null; reason: string }[]) => ({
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
    droppedSecrets,
  })

  it('stays open over a published rollback that left a secret out, and leaves on Done', async () => {
    vi.spyOn(apiClient.blueprints, 'getMarketplaceVersions').mockResolvedValue([
      { version: '2.0.0', isCurrentCached: false, isInstalled: true, isSoftDeleted: false, yanked: false, installedAtUtc: '2026-04-01T00:00:00Z' },
    ])
    vi.spyOn(apiClient.blueprints, 'rollbackMarketplaceBlueprint').mockResolvedValue(
      rollbackAnswer([{ canvasPath: 'n3/Then', nodeId: 'http-1', input: 'Headers', key: 'Authorization', edgeId: null, reason: 'foreign-protected' }]),
    )
    vi.spyOn(apiClient.blueprints, 'getInstalledBlueprints').mockResolvedValue([])
    vi.spyOn(apiClient.blueprints, 'listMarketplace').mockResolvedValue({ items: [], totalCount: 0, page: 1, pageSize: 30 })
    const onRolledBack = vi.fn()
    const user = setupUser()

    render(<BlueprintRollbackDialog {...defaultProps} onRolledBack={onRolledBack} />)
    await user.click(await screen.findByText('2.0.0'))
    await user.click(screen.getByRole('button', { name: /rollback to 2\.0\.0/i }))

    const notice = await screen.findByTestId('dropped-secrets')
    expect(notice).toHaveTextContent('in a nested canvas')
    expect(notice).toHaveTextContent('it was protected for another workflow and cannot be carried over')
    expect(screen.queryByText(/not running yet/)).not.toBeInTheDocument()
    expect(onRolledBack).not.toHaveBeenCalled()
    await user.click(screen.getByRole('button', { name: 'Done' }))
    expect(onRolledBack).toHaveBeenCalledWith('2.0.0')
  })

  it('closes at once on a published rollback that left no secret out', async () => {
    vi.spyOn(apiClient.blueprints, 'getMarketplaceVersions').mockResolvedValue([
      { version: '2.0.0', isCurrentCached: false, isInstalled: true, isSoftDeleted: false, yanked: false, installedAtUtc: '2026-04-01T00:00:00Z' },
    ])
    vi.spyOn(apiClient.blueprints, 'rollbackMarketplaceBlueprint').mockResolvedValue(rollbackAnswer([]))
    vi.spyOn(apiClient.blueprints, 'getInstalledBlueprints').mockResolvedValue([])
    vi.spyOn(apiClient.blueprints, 'listMarketplace').mockResolvedValue({ items: [], totalCount: 0, page: 1, pageSize: 30 })
    const onRolledBack = vi.fn()
    const user = setupUser()

    render(<BlueprintRollbackDialog {...defaultProps} onRolledBack={onRolledBack} />)
    await user.click(await screen.findByText('2.0.0'))
    await user.click(screen.getByRole('button', { name: /rollback to 2\.0\.0/i }))

    await waitFor(() => expect(onRolledBack).toHaveBeenCalledWith('2.0.0'))
    expect(screen.queryByTestId('dropped-secrets')).not.toBeInTheDocument()
  })

  it('shows warning alert about downstream re-validation', async () => {
    vi.spyOn(apiClient.blueprints, 'getMarketplaceVersions').mockResolvedValue([])

    render(<BlueprintRollbackDialog {...defaultProps} />)

    expect(await screen.findByText(/downstream workflows/i)).toBeInTheDocument()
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
      expect(rollback).toHaveBeenCalledWith(installedWithHistory.repositoryId, installedWithHistory.blueprintSlug, '2.0.0', true),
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
