import { screen } from '@testing-library/react'
import { setupUser } from '../../../../test/userEvent'
import { http, HttpResponse } from 'msw'
import { expect, it, vi } from 'vitest'
import { render } from '../../../../test/render'
import { server } from '../../../../test/server'
import { buildUser } from '../../../../test/fixtures'
import { useAuthStore } from '../../../auth/authStore'
import { SecretProvidersPage } from '../SecretProvidersPage'

it('confirms a reference refresh and reports acceptance', async () => {
  const user = setupUser()
  const refresh = vi.fn()
  let finishRefresh: (() => void) | undefined
  useAuthStore.setState({ user: buildUser(['secrets.bind']), status: 'authenticated' })
  server.use(
    http.get('/api/secrets/providers/status', () => HttpResponse.json({ providers: [{ id: 'home', type: 'vault', allowedPrefixes: [], supportsListing: true, supportsVersions: true }], requireReferences: false })),
    http.post('/api/secrets/references/refresh', async () => {
      refresh()
      await new Promise<void>((resolve) => { finishRefresh = resolve })
      return new HttpResponse(null, { status: 202 })
    }),
  )

  render(<SecretProvidersPage />)
  await user.click(await screen.findByRole('button', { name: /refresh secret references/i }))
  expect(refresh).not.toHaveBeenCalled()
  await user.click(screen.getByRole('button', { name: /^refresh references$/i }))
  expect(screen.getByRole('button', { name: /^refresh references$/i })).toBeDisabled()
  expect(refresh).toHaveBeenCalledOnce()
  finishRefresh?.()
  expect(await screen.findByText(/accepted across the cluster/i)).toBeInTheDocument()
  expect(refresh).toHaveBeenCalledOnce()
})

it('reports refresh failures and hides the action without its permission', async () => {
  const user = setupUser()
  useAuthStore.setState({ user: buildUser([]), status: 'authenticated' })
  server.use(
    http.get('/api/secrets/providers/status', () => HttpResponse.json({ providers: [], requireReferences: false })),
    http.post('/api/secrets/references/refresh', () => HttpResponse.json({ title: 'Unavailable' }, { status: 503 })),
  )

  const page = render(<SecretProvidersPage />)
  expect(screen.queryByRole('button', { name: /refresh secret references/i })).not.toBeInTheDocument()

  useAuthStore.setState({ user: buildUser(['secrets.bind']), status: 'authenticated' })
  page.unmount()
  render(<SecretProvidersPage />)
  await user.click(await screen.findByRole('button', { name: /refresh secret references/i }))
  await user.click(screen.getByRole('button', { name: /^refresh references$/i }))
  expect(await screen.findByText(/reference refresh failed/i)).toBeInTheDocument()
})

it('shows provider health and safe operational details for healthy and degraded providers', async () => {
  useAuthStore.setState({ user: buildUser(['secrets.bind']), status: 'authenticated' })
  server.use(http.get('/api/secrets/providers/status', () => HttpResponse.json({
    providers: [
      { id: 'home', type: 'vault', allowedPrefixes: ['home/'], supportsListing: true, supportsVersions: true,
        address: 'https://vault.example', kvMount: 'secret', authMethod: 'kubernetes', authRole: 'reeve',
        authMountPath: 'kubernetes', caSource: 'path', healthStatus: 'healthy', lastCheckedAt: '2026-10-07T10:00:00Z' },
      { id: 'backup', type: 'vault', allowedPrefixes: ['backup/'], supportsListing: true, supportsVersions: true,
        healthStatus: 'degraded', healthReason: 'Vault health returned HTTP 503.' },
      { id: 'cold', type: 'vault', allowedPrefixes: [], supportsListing: false, supportsVersions: false,
        healthStatus: 'unknown' },
    ], requireReferences: false, unresolvedReferenceCount: 2,
  })))

  render(<SecretProvidersPage />)
  expect(await screen.findByText('healthy')).toBeInTheDocument()
  expect(screen.getByText('degraded')).toBeInTheDocument()
  expect(screen.getAllByText('unknown')).toHaveLength(1)
  expect(screen.getByText(/2 unresolved references/)).toBeInTheDocument()
  await setupUser().click(screen.getByRole('button', { name: /details for backup/i }))
  expect(await screen.findByText(/Vault health returned HTTP 503/)).toBeInTheDocument()
  await setupUser().click(screen.getByRole('button', { name: /details for home/i }))
  expect(screen.getByText(/https:\/\/vault.example/)).toBeInTheDocument()
})
