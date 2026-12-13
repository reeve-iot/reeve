import { screen } from '@testing-library/react'
import { beforeAll, describe, expect, it } from 'vitest'
import { renderApp, warmUpRoute } from '../../test/render'

beforeAll(async () => {
  await warmUpRoute(
    { path: '/login', status: 'anonymous', user: null },
    (wait) => screen.findByRole('button', { name: /^sign in$/i }, wait),
  )
})

describe('PublicOnlyRoute', () => {
  it('renders login page when not authenticated', async () => {
    await renderApp({ path: '/login', status: 'anonymous', user: null })

    expect(await screen.findByRole('button', { name: /^sign in$/i })).toBeInTheDocument()
  })
})
