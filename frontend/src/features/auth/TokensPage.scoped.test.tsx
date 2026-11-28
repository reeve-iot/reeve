import { screen, within } from '@testing-library/react'
import { setupUser } from '../../test/userEvent'
import { http, HttpResponse } from 'msw'
import { describe, expect, it } from 'vitest'
import { render } from '../../test/render'
import { server } from '../../test/server'
import { TokensPage } from './TokensPage'
import type { PersonalAccessToken } from '../../contracts/generated/identity'

const defaultToken: PersonalAccessToken = {
  id: '11111111-1111-4111-8111-111111111111',
  name: 'default-scope-token',
  prefix: 'pat_DEFA',
  createdAtUtc: '2026-05-01T12:00:00Z',
  lastUsedAtUtc: null,
  expiresAtUtc: null,
  revokedAtUtc: null,
  scopes: null,
  ipAllowlist: null,
  notes: null,
}

const scopedToken: PersonalAccessToken = {
  id: '22222222-2222-4222-8222-222222222222',
  name: 'devices-view-only',
  prefix: 'pat_SCOP',
  createdAtUtc: '2026-05-02T12:00:00Z',
  lastUsedAtUtc: '2026-05-19T08:00:00Z',
  expiresAtUtc: null,
  revokedAtUtc: null,
  scopes: {
    permissions: ['devices.view', 'rooms.view'],
    devices: { mode: 'groups', groupIds: ['33333333-3333-4333-8333-333333333333'] },
  },
  ipAllowlist: ['10.0.0.0/8'],
  notes: 'CI pipeline grafana data source',
}

describe('TokensPage — scope chips', () => {
  it('renders the default "All permissions" + "All devices" + "No IP restriction" chips for an unscoped token', async () => {
    server.use(
      http.get('/api/users/me/tokens', () => HttpResponse.json([defaultToken])),
    )

    render(<TokensPage />)

    expect(await screen.findByText('default-scope-token', undefined, { timeout: 5000 })).toBeInTheDocument()
    expect(screen.getByText('All permissions')).toBeInTheDocument()
    expect(screen.getByText('All devices')).toBeInTheDocument()
    expect(screen.getByText('No IP restriction')).toBeInTheDocument()
  }, 10000)

  it('renders count-based chips for a scoped token with permissions, group filter, and IP allowlist', async () => {
    server.use(
      http.get('/api/users/me/tokens', () => HttpResponse.json([scopedToken])),
    )

    render(<TokensPage />)

    expect(await screen.findByText('devices-view-only', undefined, { timeout: 5000 })).toBeInTheDocument()

    expect(screen.getByText('2 permissions')).toBeInTheDocument()
    expect(screen.getByText('1 group')).toBeInTheDocument()
    expect(screen.getByText('IP-pinned')).toBeInTheDocument()
  }, 10000)

  it('renders the chip tooltip wrapper with the full scope JSON', async () => {
    server.use(
      http.get('/api/users/me/tokens', () => HttpResponse.json([scopedToken])),
    )

    render(<TokensPage />)

    expect(await screen.findByText('devices-view-only', undefined, { timeout: 5000 })).toBeInTheDocument()

    const user = setupUser()
    const permissionsChip = screen.getByText('2 permissions')

    await user.hover(permissionsChip)

    const tooltipPopup = await screen.findByText(/"permissions"/i, undefined, { timeout: 5000 })
    expect(tooltipPopup).toBeInTheDocument()
    expect(tooltipPopup.textContent).toContain('devices.view')
    expect(tooltipPopup.textContent).toContain('rooms.view')
    expect(tooltipPopup.textContent).toContain('"mode": "groups"')
    expect(tooltipPopup.textContent).toContain('10.0.0.0/8')
  }, 15000)
})

describe('TokensPage — create dialog scope picker', () => {
  it('exposes the Full access toggle, permission checkboxes, IP allowlist textarea, and notes textarea', async () => {
    const user = setupUser()
    server.use(http.get('/api/users/me/tokens', () => HttpResponse.json([])))

    render(<TokensPage />)

    await screen.findByText(/no tokens yet/i, undefined, { timeout: 5000 })
    await user.click(screen.getByRole('button', { name: /create token/i }))

    const dialog = await screen.findByRole('dialog')

    const fullAccessSwitch = within(dialog).getByRole('switch', {
      name: /full access/i,
    })
    expect(fullAccessSwitch).toBeChecked()
    expect(within(dialog).queryByRole('checkbox', { name: 'devices.view' })).not.toBeInTheDocument()

    await user.click(fullAccessSwitch)
    expect(fullAccessSwitch).not.toBeChecked()

    const devicesViewCheckbox = within(dialog).getByRole('checkbox', { name: 'devices.view' })
    expect(devicesViewCheckbox).toBeInTheDocument()
    expect(within(dialog).getByRole('checkbox', { name: 'rooms.view' })).toBeInTheDocument()
    expect(within(dialog).getByRole('checkbox', { name: 'notifications.send' })).toBeInTheDocument()
    expect(within(dialog).getByRole('checkbox', { name: 'utility.view' })).toBeInTheDocument()

    expect(within(dialog).getByRole('radio', { name: /all devices/i })).toBeInTheDocument()
    expect(within(dialog).getByRole('radio', { name: /groups/i })).toBeInTheDocument()
    expect(within(dialog).getByRole('radio', { name: /explicit device list/i })).toBeInTheDocument()

    expect(within(dialog).getByLabelText(/ip allowlist/i)).toBeInTheDocument()
    expect(within(dialog).getByLabelText(/notes/i)).toBeInTheDocument()
  }, 15000)

  it('renders backend warnings in the reveal dialog after accept-with-warning issuance', async () => {
    const user = setupUser()
    Object.defineProperty(navigator, 'clipboard', {
      configurable: true,
      value: { writeText: () => Promise.resolve() },
    })

    server.use(
      http.get('/api/users/me/tokens', () => HttpResponse.json([])),
      http.post('/api/users/me/tokens', () =>
        HttpResponse.json(
          {
            id: '99999999-9999-4999-8999-999999999999',
            name: 'over-scoped',
            prefix: 'pat_WARN',
            createdAtUtc: '2026-05-20T12:00:00Z',
            expiresAtUtc: null,
            token: `pat_${'B'.repeat(43)}`,
            scopes: {
              permissions: ['devices.view', 'audit.view'],
              devices: { mode: 'all' },
            },
            ipAllowlist: null,
            notes: null,
            warnings: ["permission 'audit.view' not granted to user; will be ignored at request time"],
          },
          { status: 201 },
        ),
      ),
    )

    render(<TokensPage />)

    await screen.findByText(/no tokens yet/i, undefined, { timeout: 5000 })
    await user.click(screen.getByRole('button', { name: /create token/i }))

    const createDialog = await screen.findByRole('dialog')
    await user.type(within(createDialog).getByLabelText(/^name$/i), 'over-scoped')
    await user.click(within(createDialog).getByRole('button', { name: /^create token$/i }))

    expect(await screen.findByText(/issued with warnings:/i, undefined, { timeout: 5000 })).toBeInTheDocument()
    expect(
      screen.getByText(/permission 'audit.view' not granted to user; will be ignored at request time/i),
    ).toBeInTheDocument()
  }, 15000)
})
