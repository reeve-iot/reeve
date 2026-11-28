import { screen, cleanup } from '@testing-library/react'
import { beforeAll, describe, expect, it } from 'vitest'
import { renderApp } from '../../test/render'

beforeAll(async () => {
  await renderApp({ path: '/app/dashboard', status: 'anonymous' })
  cleanup()
})

describe('PublicOnlyRoute', () => {
  it('renders login page when not authenticated', async () => {
    await renderApp({ path: '/login', status: 'anonymous', user: null })

    expect(await screen.findByRole('button', { name: /^sign in$/i })).toBeInTheDocument()
  })
})
