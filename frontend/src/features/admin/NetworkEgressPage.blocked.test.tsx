import { fireEvent, screen, waitFor, within } from '@testing-library/react'
import { setupUser } from '../../test/userEvent'
import { http, HttpResponse } from 'msw'
import { describe, expect, it } from 'vitest'
import { render } from '../../test/render'
import { server } from '../../test/server'
import { buildUser } from '../../test/fixtures'
import { formatTimestamp } from '../../lib/formatDate'
import { useAuthStore } from '../auth/authStore'
import { NetworkEgressPage } from './NetworkEgressPage'

function signIn() {
  useAuthStore.setState({ user: buildUser(['egress.view', 'egress.manage']), status: 'authenticated' })
}

async function openBlockedTab(user: ReturnType<typeof setupUser>) {
  render(<NetworkEgressPage />)
  await user.click(await screen.findByRole('tab', { name: /blocked/i }))
}

function blockedRow(overrides: Record<string, unknown>) {
  return {
    id: crypto.randomUUID(),
    host: 'x.test',
    port: 443,
    scheme: 'https',
    resolvedIp: null,
    reason: 'HostNotAllowlisted',
    subsystem: 'core:webhook',
    pluginTypeId: null,
    pluginInstanceId: null,
    workflowExecutionId: null,
    actorUserId: null,
    firstSeenUtc: '2026-07-01T00:00:00.000Z',
    lastSeenUtc: '2026-07-01T00:00:00.000Z',
    occurrenceCount: 1,
    ...overrides,
  }
}

describe('NetworkEgressPage — blocked tab', () => {
  it('paginates via server pagination', async () => {
    const user = setupUser()
    signIn()
    let lastSearch = ''
    server.use(
      http.get('/api/admin/egress/blocked', ({ request }) => {
        const url = new URL(request.url)
        lastSearch = url.search
        const page = Number(url.searchParams.get('page') ?? '1')
        const pageSize = Number(url.searchParams.get('pageSize') ?? '25')
        const entries = Array.from({ length: pageSize }, (_value, index) => ({
          id: crypto.randomUUID(),
          host: `h${page}-${index}.test`,
          port: 443,
          scheme: 'https',
          resolvedIp: null,
          reason: 'HostNotAllowlisted',
          subsystem: 'core:webhook',
          pluginTypeId: null,
          pluginInstanceId: null,
          workflowExecutionId: null,
          actorUserId: null,
          firstSeenUtc: '2026-07-01T00:00:00.000Z',
          lastSeenUtc: '2026-07-01T00:00:00.000Z',
          occurrenceCount: 1,
        }))
        return HttpResponse.json({ entries, page, pageSize, totalCount: 100 })
      }),
    )

    await openBlockedTab(user)
    expect(await screen.findByText('h1-0.test')).toBeInTheDocument()
    await user.click(screen.getByRole('button', { name: /go to next page/i }))
    expect(await screen.findByText('h2-0.test')).toBeInTheDocument()
    expect(lastSearch).toContain('page=2')
  }, 20000)

  it('filters blocked events by host', async () => {
    const user = setupUser()
    signIn()
    await openBlockedTab(user)

    expect(await screen.findByText('evil.test')).toBeInTheDocument()
    expect(await screen.findByText('internal.local')).toBeInTheDocument()

    await user.type(screen.getByLabelText('Host'), 'internal')
    await user.click(screen.getByRole('button', { name: /apply/i }))

    expect(await screen.findByText('internal.local')).toBeInTheDocument()
    await waitFor(() => expect(screen.queryByText('evil.test')).not.toBeInTheDocument())
  }, 20000)

  it('unblocks a public host in one click (no guardrail)', async () => {
    const user = setupUser()
    signIn()
    await openBlockedTab(user)

    await user.click(await screen.findByRole('button', { name: /unblock evil\.test/i }))
    expect(screen.queryByText(/unblock a private address/i)).not.toBeInTheDocument()
    await waitFor(() => expect(screen.queryByText('evil.test')).not.toBeInTheDocument())
  }, 20000)

  it('requires a guardrail confirmation to unblock a private IP', async () => {
    const user = setupUser()
    signIn()
    await openBlockedTab(user)

    await user.click(await screen.findByRole('button', { name: /unblock internal\.local/i }))
    const dialog = await screen.findByRole('dialog')
    expect(within(dialog).getByText(/unblock a private address/i)).toBeInTheDocument()
    await user.click(within(dialog).getByRole('button', { name: /unblock anyway/i }))

    await waitFor(() => expect(screen.queryByText('internal.local')).not.toBeInTheDocument())
  }, 20000)

  it('disables unblock for a not-fixable reason', async () => {
    const user = setupUser()
    signIn()
    server.use(
      http.get('/api/admin/egress/blocked', () =>
        HttpResponse.json({
          entries: [blockedRow({ host: 'ftp.bad.test', scheme: 'ftp', reason: 'NonHttpScheme' })],
          page: 1,
          pageSize: 25,
          totalCount: 1,
        }),
      ),
    )
    await openBlockedTab(user)

    const button = await screen.findByRole('button', { name: /unblock ftp\.bad\.test/i })
    expect(button).toBeDisabled()
    expect(screen.getByText(/not allowlist-fixable/i)).toBeInTheDocument()
  }, 20000)

  it('points a plugin-host block to the plugin access panel instead of unblocking', async () => {
    const user = setupUser()
    signIn()
    server.use(
      http.get('/api/admin/egress/blocked', () =>
        HttpResponse.json({
          entries: [
            blockedRow({
              host: 'plugin.host.test',
              reason: 'PluginHostNotAllowlisted',
              subsystem: 'plugin:com.acme.weather',
              pluginTypeId: 'com.acme.weather',
            }),
          ],
          page: 1,
          pageSize: 25,
          totalCount: 1,
        }),
      ),
    )
    await openBlockedTab(user)

    const button = await screen.findByRole('button', { name: /unblock plugin\.host\.test/i })
    expect(button).toBeDisabled()
    expect(screen.getByText(/plugin's access panel/i)).toBeInTheDocument()
  }, 20000)

  it('surfaces the offending plugin type and instance for a plugin-attributed block', async () => {
    const user = setupUser()
    signIn()
    const instanceId = crypto.randomUUID()
    server.use(
      http.get('/api/admin/egress/blocked', () =>
        HttpResponse.json({
          entries: [
            blockedRow({
              host: 'metadata.google.internal',
              reason: 'PluginHostNotAllowlisted',
              subsystem: 'plugin',
              pluginTypeId: 'com.acme.weather',
              pluginInstanceId: instanceId,
            }),
          ],
          page: 1,
          pageSize: 25,
          totalCount: 1,
        }),
      ),
    )
    await openBlockedTab(user)

    expect(await screen.findByText(/plugin: com\.acme\.weather/i)).toBeInTheDocument()
    expect(screen.getByText(new RegExp(`instance ${instanceId}`, 'i'))).toBeInTheDocument()
  }, 20000)

  it('surfaces an inline error when the unblock endpoint fails', async () => {
    const user = setupUser()
    signIn()
    server.use(
      http.post('/api/admin/egress/allowlist/unblock', () =>
        HttpResponse.json(
          { title: 'Cannot unblock', detail: 'Blocked egress event not found.', status: 400 },
          { status: 400 },
        ),
      ),
    )
    await openBlockedTab(user)

    await user.click(await screen.findByRole('button', { name: /unblock evil\.test/i }))
    expect(await screen.findByText(/blocked egress event not found/i)).toBeInTheDocument()
  }, 20000)

  it('renders a Time column with each row last-seen timestamp', async () => {
    const user = setupUser()
    signIn()
    await openBlockedTab(user)

    expect(await screen.findByText('evil.test')).toBeInTheDocument()
    expect(screen.getByText(formatTimestamp('2026-07-10T00:00:00.000Z'))).toBeInTheDocument()
  }, 20000)

  it('filters blocked events by a From date (fromUtc query param)', async () => {
    const user = setupUser()
    signIn()
    let lastSearch = ''
    server.use(
      http.get('/api/admin/egress/blocked', ({ request }) => {
        lastSearch = new URL(request.url).search
        return HttpResponse.json({ entries: [], page: 1, pageSize: 25, totalCount: 0 })
      }),
    )

    await openBlockedTab(user)
    await screen.findByText(/no blocked egress events/i)

    fireEvent.change(screen.getByLabelText('From date'), { target: { value: '2026-07-05' } })
    await user.click(screen.getByRole('button', { name: /apply/i }))

    await waitFor(() => expect(lastSearch).toContain('fromUtc'))
  }, 20000)
})
