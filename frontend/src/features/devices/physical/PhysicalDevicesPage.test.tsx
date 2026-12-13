import { screen, within } from '@testing-library/react'
import { http, HttpResponse } from 'msw'
import { beforeAll, describe, expect, it } from 'vitest'

import { buildUser, physicalDevicesFixture, testIds } from '../../../test/fixtures'
import { renderApp, warmUpRoute } from '../../../test/render'
import { server } from '../../../test/server'

beforeAll(async () => {
  await warmUpRoute({ path: '/app/devices' }, (wait) => screen.findByText('Kitchen Light Zigbee', {}, wait))
})

const CARD = '[data-testid="physical-device-card"]'

function cardFor(displayName: string): HTMLElement {
  const card = screen.getByText(displayName).closest(CARD)
  expect(card).not.toBeNull()
  return card as HTMLElement
}

describe('PhysicalDevicesPage', () => {
  it('renders one card per device source, so a two-source device appears twice', async () => {
    await renderApp({ path: '/app/devices' })

    await screen.findByText('Kitchen Light Zigbee')
    const zigbeeCard = cardFor('Kitchen Light Zigbee')
    const cloudCard = cardFor('Kitchen Light Cloud')
    expect(zigbeeCard).not.toBe(cloudCard)

    expect(within(zigbeeCard).getByText('0x00124b0022aa55bb')).toBeInTheDocument()
    expect(within(cloudCard).getByText('gh-kitchen-light-001')).toBeInTheDocument()
  })

  it('shows the non-active source its OWN health, not the parent’s active-source projection', async () => {
    server.use(
      http.get('/api/devices/sources', () =>
        HttpResponse.json(
          physicalDevicesFixture.map((source) =>
            source.deviceSourceId === testIds.sourceKitchenGh ? { ...source, freshness: 'fresh' } : source,
          ),
        ),
      ),
    )
    await renderApp({ path: '/app/devices' })

    await screen.findByText('Kitchen Light Cloud')
    const cloud = within(cardFor('Kitchen Light Cloud')).getByTestId('device-status')
    const zigbee = within(cardFor('Kitchen Light Zigbee')).getByTestId('device-status')
    expect(cloud).toHaveTextContent(/^Degraded/)
    expect(cloud.querySelector('[data-tone]')).toHaveAttribute('data-tone', 'warning')
    expect(zigbee).toHaveTextContent(/^Online/)
    expect(zigbee.querySelector('[data-tone]')).toHaveAttribute('data-tone', 'success')
  })

  it('shows the external id to a caller without devices.manage', async () => {
    const user = buildUser(['devices.view', 'devices.control'])
    await renderApp({ path: '/app/devices', user })

    await screen.findByText('Kitchen Light Zigbee')
    expect(within(cardFor('Kitchen Light Zigbee')).getByText('0x00124b0022aa55bb')).toBeInTheDocument()
    expect(within(cardFor('Kitchen Light Cloud')).getByText('gh-kitchen-light-001')).toBeInTheDocument()
  })

  it('does not render a source the caller cannot view', async () => {
    server.use(
      http.get('/api/devices/sources', () =>
        HttpResponse.json(
          physicalDevicesFixture.map((source) =>
            source.deviceSourceId === testIds.sourceHallZ2m
              ? { ...source, effectiveAccess: { ...source.effectiveAccess, canView: false } }
              : source,
          ),
        ),
      ),
    )

    await renderApp({ path: '/app/devices' })

    expect(await screen.findByText('Kitchen Light Zigbee')).toBeInTheDocument()
    expect(screen.queryByText('Hall Sensor Zigbee')).not.toBeInTheDocument()
  })

  it('renders no favourite star — favourites are per logical device', async () => {
    await renderApp({ path: '/app/devices' })

    await screen.findByText('Kitchen Light Zigbee')
    expect(screen.queryByRole('button', { name: /favou?rites/i })).not.toBeInTheDocument()
    expect(screen.queryByText('Prefer primary')).not.toBeInTheDocument()
  })

  it('carries the heading, placeholder and card testid the e2e suite is pinned to', async () => {
    await renderApp({ path: '/app/devices' })

    expect(
      await screen.findByRole('heading', { level: 1, name: 'Physical devices' }),
    ).toBeInTheDocument()
    expect(screen.getByPlaceholderText('Search by device, room, or external id')).toBeInTheDocument()
    expect(await screen.findAllByTestId('physical-device-card')).toHaveLength(
      physicalDevicesFixture.length,
    )
  })
})
