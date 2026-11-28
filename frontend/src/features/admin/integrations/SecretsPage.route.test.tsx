import { screen } from '@testing-library/react'
import { setupUser } from '../../../test/userEvent'
import { http, HttpResponse } from 'msw'
import { expect, it } from 'vitest'
import { renderApp } from '../../../test/render'
import { server } from '../../../test/server'
import { buildUser } from '../../../test/fixtures'

it('opens the stored tab from its deep link and switches tabs', async () => {
  server.use(
    http.get('/api/secrets/providers/status', () => HttpResponse.json({ providers: [], requireReferences: false })),
    http.get('/api/secrets/stored-values', () => HttpResponse.json([])),
  )
  const { router } = await renderApp({ path: '/app/admin/integrations/secrets?tab=stored', user: buildUser(['secrets.bind']) })
  expect(router.state.location.pathname).toBe('/app/admin/integrations/secrets')
  expect(router.state.location.search).toBe('?tab=stored')
  expect(await screen.findByText(/No stored secret values need moving/)).toBeInTheDocument()
  await setupUser().click(screen.getByRole('tab', { name: /secret providers/i }))
  expect(router.state.location.search).toBe('?tab=providers')
  expect(await screen.findByText(/No providers are configured/)).toBeInTheDocument()
})

it('does not render either tab without its existing permission', async () => {
  const { container } = await renderApp({ path: '/app/admin/integrations/secrets?tab=stored', user: buildUser([]) })
  expect(container.querySelector('[role="tablist"]')).not.toBeInTheDocument()
  expect(screen.getByRole('alert')).toHaveTextContent(/secrets are restricted/i)
})
