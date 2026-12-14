import { screen, within } from '@testing-library/react'
import { beforeAll, describe, expect, it, vi } from 'vitest'
import { renderApp, warmUpRoute } from '../test/render'

vi.mock('../features/ui/PrivacyPolicyPage', () => ({
  PrivacyPolicyPage: () => {
    throw new Error('privacy page render failure')
  },
}))

vi.mock('../features/auth/SecuritySettingsPage', () => ({
  SecuritySettingsPage: () => {
    throw new Error('security settings render failure')
  },
}))

describe('route error page', () => {
  beforeAll(async () => {
    await import('./router')
    vi.spyOn(console, 'error').mockImplementation(() => undefined)
    await warmUpRoute(
      { path: '/privacy-policy', user: null, status: 'anonymous' },
      (wait) => screen.findByText('Something went wrong', {}, wait),
    )
    vi.restoreAllMocks()
  }, 300_000)

  beforeAll(async () => {
    vi.spyOn(console, 'error').mockImplementation(() => undefined)
    await warmUpRoute(
      { path: '/app/settings/security' },
      (wait) => screen.findByText('This page stopped working. Reload to try again; the rest of the app is not affected.', {}, wait),
    )
    vi.restoreAllMocks()
  }, 300_000)

  it('replaces a screen outside the app with the reload page instead of the router default', async () => {
    vi.spyOn(console, 'error').mockImplementation(() => undefined)

    await renderApp({ path: '/privacy-policy', user: null, status: 'anonymous' })

    expect(await screen.findByText('Something went wrong')).toBeInTheDocument()
    expect(screen.getByText('This screen stopped working. Reload to try again.')).toBeInTheDocument()
    expect(screen.getByRole('button', { name: 'Reload' })).toBeInTheDocument()
    expect(screen.queryByText(/Unexpected Application Error/)).not.toBeInTheDocument()
  })

  it('keeps the app navigation around a page that threw', async () => {
    vi.spyOn(console, 'error').mockImplementation(() => undefined)

    await renderApp({ path: '/app/settings/security' })

    const description = await screen.findByText(
      'This page stopped working. Reload to try again; the rest of the app is not affected.',
    )
    const errorPage = description.closest('.MuiPaper-root') as HTMLElement
    expect(within(errorPage).getByRole('button', { name: 'Reload' })).toBeInTheDocument()
    expect(screen.getByRole('navigation', { name: 'Primary navigation' })).toBeInTheDocument()
  })
})
