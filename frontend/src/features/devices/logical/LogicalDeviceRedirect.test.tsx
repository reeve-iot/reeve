import { http, HttpResponse } from 'msw'
import { afterEach, beforeAll, describe, expect, it } from 'vitest'
import { screen, waitFor } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
import { testIds } from '../../../test/fixtures'
import { renderApp, warmUpRoute } from '../../../test/render'
import { server } from '../../../test/server'
import { queryClient } from '../../../lib/queryClient'
import { resetViewModeStore, useViewModeStore } from '../../viewMode/viewModeStore'

beforeAll(async () => {
  useViewModeStore.setState({ mode: 'advanced' })
  queryClient.clear()
  server.use(
    http.get('/api/users/me/preferences', () =>
      HttpResponse.json({ favoriteDeviceIds: [], customProperties: { viewMode: 'advanced' } }),
    ),
  )
  await warmUpRoute(
    { path: `/app/devices/${testIds.logicalKitchenLight}` },
    (wait) => screen.findByRole('heading', { name: 'Kitchen Light' }, wait),
  )
})

afterEach(resetViewModeStore)

describe('LogicalDeviceRedirect', () => {
  it('sends /app/devices/:deviceId to the logical detail page, and renders it', async () => {
    useViewModeStore.setState({ mode: 'advanced' })
    queryClient.clear()
    server.use(
      http.get('/api/users/me/preferences', () =>
        HttpResponse.json({ favoriteDeviceIds: [], customProperties: { viewMode: 'advanced' } }),
      ),
    )
    const { router } = await renderApp({ path: `/app/devices/${testIds.logicalKitchenLight}` })

    expect(await screen.findByRole('heading', { name: 'Kitchen Light' })).toBeInTheDocument()
    await userEvent.click(await screen.findByRole('tab', { name: 'Sources · 2' }))
    await waitFor(() => expect(screen.getByText('Sources (2)')).toBeInTheDocument())

    expect(router.state.location.pathname).toBe(`/app/logical-devices/${testIds.logicalKitchenLight}`)

    expect(router.state.historyAction).toBe('REPLACE')

    expect(screen.queryByText('Source ID')).not.toBeInTheDocument()
    expect(screen.queryByTestId('device-assignment-card')).not.toBeInTheDocument()
  })
})
