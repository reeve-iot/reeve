import { screen, waitFor } from '@testing-library/react'
import { setupUser } from '../../test/userEvent'
import { http, HttpResponse } from 'msw'
import { describe, expect, it } from 'vitest'
import { render } from '../../test/render'
import { server } from '../../test/server'
import { auditFacetsFixture, auditFixture, buildUser, testIds } from '../../test/fixtures'
import { useAuthStore } from '../auth/authStore'
import { AuditLogPage } from './AuditLogPage'

function signIn() {
  useAuthStore.setState({ user: buildUser(['audit.view']), status: 'authenticated' })
}

describe('AuditLogPage', () => {
  it('offers the event types, scopes and actors the log contains', async () => {
    const user = setupUser()
    signIn()
    render(<AuditLogPage />)

    await user.click(await screen.findByRole('combobox', { name: 'Event type' }))
    expect(await screen.findByRole('option', { name: 'admin.roles.updated' })).toBeInTheDocument()

    await user.click(screen.getByRole('combobox', { name: 'Scope' }))
    expect(await screen.findByRole('option', { name: 'users' })).toBeInTheDocument()

    await user.click(screen.getByRole('combobox', { name: 'Actor' }))
    expect(await screen.findByRole('option', { name: 'Alex Admin' })).toBeInTheDocument()
  })

  it('asks for the facets of the last 90 days until a date range is applied, then of that range', async () => {
    const user = setupUser()
    signIn()
    const requests: URLSearchParams[] = []
    server.use(
      http.get('/api/admin/audit/facets', ({ request }) => {
        requests.push(new URL(request.url).searchParams)
        return HttpResponse.json(auditFacetsFixture)
      }),
    )
    render(<AuditLogPage />)

    await waitFor(() => expect(requests).toHaveLength(1))
    const ageDays = (Date.now() - new Date(requests[0].get('fromUtc')!).getTime()) / 86_400_000
    expect(ageDays).toBeGreaterThan(89)
    expect(ageDays).toBeLessThan(91)

    await user.type(screen.getByLabelText('From date'), '2026-01-05')
    await user.click(screen.getByRole('button', { name: /apply/i }))

    await waitFor(() => expect(requests).toHaveLength(2))
    expect(new Date(requests[1].get('fromUtc')!).getFullYear()).toBe(2026)
    expect(new Date(requests[1].get('fromUtc')!).getMonth()).toBe(0)
  })

  it('filters by the picked actor id', async () => {
    const user = setupUser()
    signIn()
    const requests: string[] = []
    server.use(
      http.get('/api/admin/audit', ({ request }) => {
        requests.push(new URL(request.url).search)
        return HttpResponse.json({ entries: auditFixture, page: 1, pageSize: 50, totalCount: auditFixture.length })
      }),
    )
    render(<AuditLogPage />)

    await user.click(await screen.findByRole('combobox', { name: 'Actor' }))
    await user.click(await screen.findByRole('option', { name: 'Alex Admin' }))
    await user.click(screen.getByRole('button', { name: /apply/i }))

    await screen.findByText(/Showing 2 of 2 records/)
    expect(requests.some((search) => search.includes(`actorUserId=${testIds.adminUser}`))).toBe(true)
  })

  it('shows the user name, then the id when the user has no name, then System', async () => {
    signIn()
    server.use(
      http.get('/api/admin/audit', () =>
        HttpResponse.json({
          entries: [
            { ...auditFixture[0], id: 'a0000000-0000-4000-8000-000000000001', userDisplayName: 'Alex Admin' },
            {
              ...auditFixture[1],
              id: 'a0000000-0000-4000-8000-000000000002',
              userId: 'b0000000-0000-4000-8000-00000000000b',
              userDisplayName: null,
            },
            { ...auditFixture[1], id: 'a0000000-0000-4000-8000-000000000003', userId: null, userDisplayName: null },
          ],
          page: 1,
          pageSize: 50,
          totalCount: 3,
        }),
      ),
    )
    render(<AuditLogPage />)

    expect(await screen.findByText('Alex Admin')).toBeInTheDocument()
    expect(screen.getByText('b0000000-0000-4000-8000-00000000000b')).toBeInTheDocument()
    expect(screen.getByText('System')).toBeInTheDocument()
  })
})

describe('AuditLogPage with the audit log switched off', () => {
  it('reads nothing, offers no export and shows the notice in place of the table', async () => {
    useAuthStore.setState({
      user: buildUser(['audit.view'], ['Administrator'], { matterBridge: true, managedFeatures: [], auditLog: false }),
      status: 'authenticated',
    })
    const requests: string[] = []
    server.use(
      http.get('/api/admin/audit', ({ request }) => {
        requests.push(request.url)
        return HttpResponse.json({ entries: [], page: 1, pageSize: 50, totalCount: 0 })
      }),
      http.get('/api/admin/audit/facets', ({ request }) => {
        requests.push(request.url)
        return HttpResponse.json(auditFacetsFixture)
      }),
    )
    render(<AuditLogPage />)

    expect(await screen.findByText('Switched off by the deployment', { selector: 'p' })).toBeInTheDocument()
    expect(screen.queryByRole('table')).not.toBeInTheDocument()
    expect(screen.queryByRole('button', { name: /export/i })).not.toBeInTheDocument()
    expect(requests).toEqual([])
  })
})
