import { screen } from '@testing-library/react'
import { describe, expect, it } from 'vitest'
import { LAZY_ROUTE_LOADING_TESTID } from '../app/lazyRouteLoading'
import { renderApp } from './render'

describe('renderApp', () => {
  it('resolves only after the lazy route chunk has mounted', async () => {
    const { container } = await renderApp({ path: '/app/workflows' })

    expect(container.querySelector(`[data-testid="${LAZY_ROUTE_LOADING_TESTID}"]`)).toBeNull()

    expect(await screen.findByTestId('create-workflow-button')).toBeInTheDocument()
  })
})
