import { screen, within } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
import { http, HttpResponse } from 'msw'
import { afterEach, beforeAll, beforeEach, describe, expect, it } from 'vitest'
import { queryClient } from '../../lib/queryClient'
import { buildUser } from '../../test/fixtures'
import { renderApp, warmUpRoute } from '../../test/render'
import { server } from '../../test/server'
import { alertPage, statusResponse, wireAlert, wireBox } from '../../test/systemFixtures'
import { wireCertificate } from '../../test/systemTabFixtures'
import { resetViewModeStore, useViewModeStore } from '../viewMode/viewModeStore'

const ADMIN = ['secrets.bind', 'integrations.manage', 'egress.view']

beforeAll(async () => {
  seedAdvancedHost()
  serveStatus([secrets(), keyRing(1), wireBox('egress', 'Ok', 'No items need attention')])
  await warmUpRoute(
    { path: '/app/system/security', user: buildUser(ADMIN, ['Operator']) },
    async (wait) => within(await screen.findByTestId('box-secrets', {}, wait)).findByText('1 of 1 providers healthy', {}, wait),
  )
})

function seedAdvancedHost() {
  useViewModeStore.setState({ mode: 'advanced' })
  queryClient.clear()
  server.use(http.get('/api/users/me/preferences', () => HttpResponse.json({ favoriteDeviceIds: [], customProperties: { viewMode: 'advanced' } })))
}

beforeEach(seedAdvancedHost)

afterEach(() => {
  resetViewModeStore()
})

function serveStatus(boxes: unknown[]) {
  server.use(http.get('/api/system/status', () => HttpResponse.json(statusResponse({ boxes }))))
}

function open(permissions = ADMIN) {
  return renderApp({ path: '/app/system/security', user: buildUser(permissions, ['Operator']) })
}

const secrets = (providerStatus = 'Healthy', unresolved = 0) => wireBox('secrets', providerStatus === 'Healthy' ? 'Ok' : 'Attention', '1 of 1 providers healthy', {
  providers: [{ replicaId: 'reeve-1', providerId: 'vault', status: providerStatus, reason: providerStatus === 'Healthy' ? null : 'token expired', checkedAtUtc: '2026-05-22T10:00:00Z' }],
  unresolvedSecretReferences: unresolved, unresolvedSecretReferencesScannedAtUtc: '2026-05-22T10:00:00Z',
})

const keyRing = (older = 0) => wireBox('security', older > 0 ? 'Information' : 'Ok', 'Wrapped by provider key, version 3', {
  posture: 'Wrapped', activeKekVersion: '3', oldestKekVersion: older > 0 ? '2' : '3', keyCount: 5, wrappedKeyCount: 5, keysUsingOlderKek: older,
})

describe('Security tab', () => {
  it('shows each box as one line, and the provider health, key ring and certificates once expanded', async () => {
    serveStatus([
      secrets(),
      keyRing(1),
      wireBox('certificates', 'Attention', '2 certificates · next expiry 2026-06-01', {
        certificates: [
          wireCertificate({ subject: 'CN=Later CA', notAfterUtc: '2030-01-01T00:00:00Z' }),
          wireCertificate({ subject: 'CN=Soon CA', notAfterUtc: '2026-06-01T00:00:00Z', expiresWithin30Days: true, source: 'SecretProviders__vault__Parameters__CaBundle' }),
        ],
      }),
      wireBox('egress', 'Ok', 'No items need attention'),
    ])

    await open()

    expect(await within(await screen.findByTestId('box-secrets')).findByText('1 of 1 providers healthy')).toBeInTheDocument()
    expect(within(screen.getByTestId('box-security')).getByText('Wrapped by provider key, version 3')).toBeInTheDocument()
    expect(within(screen.getByTestId('box-egress')).getByText('No items need attention')).toBeInTheDocument()

    const certificates = await screen.findByRole('list', { name: 'Certificates' })
    const items = within(certificates).getAllByRole('listitem')
    expect(items[0]).toHaveTextContent('CN=Soon CA')
    expect(items[0]).toHaveTextContent('Expires within 30 days')
    expect(items[0]).toHaveTextContent('CA bundle of provider vault')
    expect(items[1]).not.toHaveTextContent('Expires within 30 days')

    await userEvent.click(within(screen.getByTestId('box-security')).getByRole('button'))
    expect(await screen.findByText('1 key is still wrapped by an older key-encryption key.')).toBeInTheDocument()
    await userEvent.click(within(screen.getByTestId('box-secrets')).getByRole('button'))
    expect(await screen.findByText(/Every secret reference resolves/)).toBeInTheDocument()
  })

  it('opens an unhealthy provider naming its replica and the unresolved reference count', async () => {
    serveStatus([secrets('Unhealthy', 3)])

    await open()

    const providers = await screen.findByRole('list', { name: 'Secret providers' })
    expect(within(providers).getByText('Unhealthy')).toBeInTheDocument()
    expect(within(providers).getByText('on reeve-1')).toBeInTheDocument()
    expect(within(providers).getByText('token expired')).toBeInTheDocument()
    expect(screen.getByTestId('unresolved-references')).toHaveTextContent('3 secret references do not resolve')
  })

  it('lists the open egress denials and links to the egress page', async () => {
    const denial = wireAlert({ kind: 'egress.denied', box: 'Security', lifecycle: 'Event', message: 'Matter hub was refused a connection to evil.example:443: not allowed.' })
    serveStatus([wireBox('egress', 'Attention', '1 item needs attention')])
    server.use(http.get('/api/alerts', ({ request }) => HttpResponse.json(
      alertPage(new URL(request.url).searchParams.get('boxId') === 'egress' ? [denial] : []),
    )))

    await open()

    expect(await screen.findByText(/was refused a connection to evil.example:443/)).toBeInTheDocument()
    expect(screen.getByRole('link', { name: 'Open the egress page' })).toHaveAttribute('href', '/app/admin/egress')
  })

  it('renders only the boxes the server sends, so a certificates-only viewer sees certificates and nothing else', async () => {
    serveStatus([wireBox('certificates', 'Ok', '1 certificates · next expiry 2030-01-01', { certificates: [wireCertificate()] })])

    await open(['integrations.manage'])

    await screen.findByTestId('box-certificates')
    expect(screen.queryByTestId('box-secrets')).not.toBeInTheDocument()
    expect(screen.queryByTestId('box-security')).not.toBeInTheDocument()
    expect(screen.queryByTestId('box-egress')).not.toBeInTheDocument()
  })

  it('shows an unavailable box as an error line, never as healthy', async () => {
    serveStatus([wireBox('certificates', 'Unavailable', 'Configured certificates are unavailable')])

    await open()

    const box = await screen.findByTestId('box-certificates')
    expect(box).toHaveAttribute('data-state', 'Unavailable')
    expect(box).toHaveTextContent('Configured certificates are unavailable')
  })

  it('shows an error, not an empty tab, when the status cannot be read', async () => {
    server.use(http.get('/api/system/status', () => HttpResponse.json({ title: 'Down' }, { status: 500 })))

    await open()

    expect(await screen.findByText(/System status could not be loaded/)).toBeInTheDocument()
    expect(screen.queryByText(/No status areas are available/)).not.toBeInTheDocument()
    expect(screen.getAllByText(/could not be loaded/)).toHaveLength(1)
  })

  describe('certificates box hosting the TLS alert', () => {
    const rejection = () => wireAlert({
      kind: 'tls.certificate_rejected', box: 'Security', lifecycle: 'Event', severity: 'Error',
      message: "secret-provider:home-bao refused the certificate of bao.example issued by 'CN=Unknown CA'.",
    })
    const serveRejection = (items: Record<string, unknown>[] | 'fail' = [rejection()]) => server.use(http.get('/api/alerts', ({ request }) => {
      if (new URL(request.url).searchParams.get('boxId') !== 'certificates') return HttpResponse.json(alertPage([]))
      return items === 'fail' ? HttpResponse.json({ title: 'Alert store down' }, { status: 500 }) : HttpResponse.json(alertPage(items))
    }))

    it('shows the alert with no certificates configured, beside the zero count', async () => {
      serveRejection()
      serveStatus([wireBox('certificates', 'Attention', '0 certificates · 1 item needs attention', { certificates: [] })])

      await open()

      const box = await screen.findByTestId('box-certificates')
      expect(await within(box).findByText(/refused the certificate of bao.example/)).toBeInTheDocument()
      expect(box).toHaveTextContent('0 certificates')
      expect(within(box).getByRole('link', { name: 'Alerts' })).toHaveAttribute('href', '/app/system/alerts?box=Security')
    })

    it('keeps the certificate list when the alert is shown', async () => {
      serveRejection()
      serveStatus([wireBox('certificates', 'Attention', '1 certificates · 1 item needs attention', { certificates: [wireCertificate({ subject: 'CN=Home CA' })] })])

      await open()

      const box = await screen.findByTestId('box-certificates')
      expect(await within(box).findByText(/refused the certificate of bao.example/)).toBeInTheDocument()
      expect(await screen.findByRole('list', { name: 'Certificates' })).toHaveTextContent('Workload trusted CAs')
    })

    it('says the alerts could not be read, and still lists the certificates', async () => {
      serveRejection('fail')
      serveStatus([wireBox('certificates', 'Attention', '1 certificates · 1 item needs attention', { certificates: [wireCertificate({ subject: 'CN=Home CA' })] })])

      await open()

      expect(await screen.findByText(/The alerts could not be loaded/)).toBeInTheDocument()
      expect(await screen.findByRole('list', { name: 'Certificates' })).toHaveTextContent('Workload trusted CAs')
    })

    it('opens the Security tab for a viewer who holds home.manage and sees only that alert', async () => {
      serveRejection()
      serveStatus([wireBox('certificates', 'Attention', '0 certificates · 1 item needs attention', { certificates: [] })])

      await open(['home.manage'])

      expect(await screen.findByText(/refused the certificate of bao.example/)).toBeInTheDocument()
      expect(screen.getByRole('tab', { name: /^Security/ })).toBeInTheDocument()
    })
  })

  it('sends a viewer who holds no permission of the tab back to the overview', async () => {
    serveStatus([])

    await open(['automations.manage'])

    expect(await screen.findByText(/No status areas are available/)).toBeInTheDocument()
    expect(screen.queryByRole('tab', { name: /^Security/ })).not.toBeInTheDocument()
  })
})
