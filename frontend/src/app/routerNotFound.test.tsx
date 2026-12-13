import { beforeAll, describe, it, expect } from 'vitest'
import { screen } from '@testing-library/react'
import { renderApp, warmUpRoute } from '../test/render'

describe('unknown routes', () => {
    beforeAll(async () => {
      await warmUpRoute({ path: '/app/widgets/repositories-typo' }, async (wait) => {
        await screen.findByText(/page not found/i, {}, wait)
        await screen.findByRole('link', { name: 'Dashboard' }, wait)
      })
    })

  it('renders an unknown /app route inside the app shell so the sidebar is still available', async () => {
    await renderApp({ path: '/app/widgets/repositories-typo' })

    expect(await screen.findByText(/page not found/i)).toBeInTheDocument()
    expect(await screen.findByRole('link', { name: 'Dashboard' })).toBeInTheDocument()
  })
})
