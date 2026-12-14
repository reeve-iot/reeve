import { screen, waitFor } from '@testing-library/react'
import { setupUser } from '../../test/userEvent'
import { afterEach, beforeAll, describe, expect, it, vi } from 'vitest'
import { apiClient } from '../../lib/api'
import { queryClient } from '../../lib/queryClient'
import { http, HttpResponse } from 'msw'
import { renderApp, warmUpRoute } from '../../test/render'
import { server } from '../../test/server'
import type { ResourceIndex } from '../../contracts/generated/dashboards'

const indexesFixture: ResourceIndex[] = [
  {
    id: '11111111-1111-4111-8111-111111111111',
    name: 'Acme Library',
    url: 'https://github.com/acme/index/raw/master/index.json',
    branch: 'master',
    priority: 10,
    enabled: true,
    entryCount: 3,
    lastSyncedAtUtc: '2026-05-31T08:00:00Z',
    createdByUserId: '22222222-2222-4222-8222-222222222222',
    createdAtUtc: '2026-05-01T00:00:00Z',
  },
]

beforeAll(async () => {
  vi.spyOn(apiClient.resourceIndexes, 'getIndexes').mockResolvedValue(indexesFixture)
  vi.spyOn(apiClient.repositoryCredentials, 'list').mockResolvedValue([])
  await warmUpRoute({ path: '/app/admin/resource-indexes' }, (wait) => screen.findByText('Acme Library', {}, wait))
  vi.restoreAllMocks()
})

afterEach(() => {
  vi.restoreAllMocks()
  queryClient.clear()
})

describe('ResourceIndexesPage', () => {
  it('renders the index list', async () => {
    vi.spyOn(apiClient.resourceIndexes, 'getIndexes').mockResolvedValue(indexesFixture)
    vi.spyOn(apiClient.repositoryCredentials, 'list').mockResolvedValue([])

    await renderApp({ path: '/app/admin/resource-indexes' })

    expect(await screen.findByText('Acme Library')).toBeInTheDocument()
  })

  it('lists repository credentials and creates one', async () => {
    vi.spyOn(apiClient.resourceIndexes, 'getIndexes').mockResolvedValue([])
    vi.spyOn(apiClient.repositoryCredentials, 'list').mockResolvedValue([
      {
        id: 'cred-1',
        host: 'github.com',
        label: 'Acme private',
        createdByUserId: '22222222-2222-4222-8222-222222222222',
        createdAtUtc: '2026-05-01T00:00:00Z',
      },
    ])
    const createSpy = vi.spyOn(apiClient.repositoryCredentials, 'create').mockResolvedValue({
      id: 'cred-2',
      host: 'gitlab.com',
      label: 'GL token',
      createdByUserId: '22222222-2222-4222-8222-222222222222',
      createdAtUtc: '2026-05-01T00:00:00Z',
    })

    const user = setupUser()
    await renderApp({ path: '/app/admin/resource-indexes' })

    expect(await screen.findByText('Acme private')).toBeInTheDocument()

    await user.click(await screen.findByRole('button', { name: /add credential/i }))
    expect(await screen.findByRole('dialog')).toBeInTheDocument()

    await user.type(screen.getByRole('textbox', { name: /host/i }), 'gitlab.com')
    await user.type(screen.getByRole('textbox', { name: /label/i }), 'GL token')
    await user.type(screen.getByLabelText(/token/i), 'glpat-secret')
    await user.click(screen.getByRole('button', { name: /^add$/i }))

    await waitFor(() => {
      expect(createSpy).toHaveBeenCalledWith(
        expect.objectContaining({ host: 'gitlab.com', label: 'GL token', token: 'glpat-secret' }),
      )
    })
  })

  it.each([
    ['gitlab.example.org', true],
    ['gitlab.example.org:8443', true],
    ['https://gitlab.example.org/', true],
    ['https://gitlab.example.org/acme/repo', false],
    ['gitlab_example.org', false],
    ['gitlab.example.org:70000', false],
  ])('validates the credential host %s like the server (valid: %s)', async (host, valid) => {
    const created: unknown[] = []
    server.use(
      http.get('/api/resource-indexes', () => HttpResponse.json([])),
      http.get('/api/repository-credentials', () => HttpResponse.json([])),
      http.post('/api/repository-credentials', async ({ request }) => {
        created.push(await request.json())
        return HttpResponse.json(
          {
            id: '33333333-3333-4333-8333-333333333333',
            host: 'gitlab.example.org',
            label: 'GL token',
            createdByUserId: '22222222-2222-4222-8222-222222222222',
            createdAtUtc: '2026-05-01T00:00:00Z',
          },
          { status: 201 },
        )
      }),
    )

    const user = setupUser()
    await renderApp({ path: '/app/admin/resource-indexes' })
    await user.click(await screen.findByRole('button', { name: /add credential/i }))
    expect(await screen.findByText(/It can be attached only to a repository or index on this host/i)).toBeInTheDocument()

    await user.type(screen.getByRole('textbox', { name: /host/i }), host)
    await user.type(screen.getByRole('textbox', { name: /label/i }), 'GL token')
    await user.type(screen.getByLabelText(/token/i), 'glpat-secret')

    const add = screen.getByRole('button', { name: /^add$/i })
    if (valid) {
      expect(screen.queryByText(/Enter a host, a host and port/i)).not.toBeInTheDocument()
      expect(add).toBeEnabled()
      await user.click(add)
      await waitFor(() => expect(created).toEqual([expect.objectContaining({ host })]))
    } else {
      expect(screen.getByText(/Enter a host, a host and port/i)).toBeInTheDocument()
      expect(add).toBeDisabled()
      expect(created).toEqual([])
    }
  })

  it('opens the Add dialog and submits', async () => {
    vi.spyOn(apiClient.resourceIndexes, 'getIndexes').mockResolvedValue([])
    vi.spyOn(apiClient.repositoryCredentials, 'list').mockResolvedValue([])
    const addSpy = vi.spyOn(apiClient.resourceIndexes, 'addIndex').mockResolvedValue({
      ...indexesFixture[0],
      id: 'new',
      name: 'New Index',
      url: 'https://github.com/x/i/raw/master/index.json',
      entryCount: 0,
    })

    const user = setupUser()
    await renderApp({ path: '/app/admin/resource-indexes' })

    await user.click(await screen.findByRole('button', { name: /add index/i }))
    expect(await screen.findByRole('dialog')).toBeInTheDocument()

    await user.type(screen.getByRole('textbox', { name: /name/i }), 'New Index')
    await user.type(
      screen.getByRole('textbox', { name: /index url/i }),
      'https://github.com/x/i/raw/master/index.json',
    )
    await user.click(screen.getByRole('button', { name: /^add$/i }))

    await waitFor(() => {
      expect(addSpy).toHaveBeenCalledWith(
        expect.objectContaining({ name: 'New Index', url: 'https://github.com/x/i/raw/master/index.json' }),
      )
    })
  })

  it('syncs an index', async () => {
    vi.spyOn(apiClient.resourceIndexes, 'getIndexes').mockResolvedValue(indexesFixture)
    vi.spyOn(apiClient.repositoryCredentials, 'list').mockResolvedValue([])
    const syncSpy = vi.spyOn(apiClient.resourceIndexes, 'syncIndex').mockResolvedValue(undefined)

    const user = setupUser()
    await renderApp({ path: '/app/admin/resource-indexes' })

    await user.click(await screen.findByRole('button', { name: /sync now/i }))
    await waitFor(() => expect(syncSpy).toHaveBeenCalled())
  })

  it('deletes an index after confirmation', async () => {
    vi.spyOn(apiClient.resourceIndexes, 'getIndexes').mockResolvedValue(indexesFixture)
    vi.spyOn(apiClient.repositoryCredentials, 'list').mockResolvedValue([])
    const deleteSpy = vi.spyOn(apiClient.resourceIndexes, 'deleteIndex').mockResolvedValue(undefined)

    const user = setupUser()
    await renderApp({ path: '/app/admin/resource-indexes' })

    await user.click(await screen.findByRole('button', { name: /delete/i }))
    expect(await screen.findByText(/are you sure you want to delete/i)).toBeInTheDocument()
    await user.click(screen.getByRole('button', { name: /^delete$/i }))

    await waitFor(() => expect(deleteSpy).toHaveBeenCalled())
  })
})
