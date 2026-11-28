import { screen, waitFor, within } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
import { http, HttpResponse } from 'msw'
import { beforeEach, describe, expect, it } from 'vitest'
import { render } from '../../../test/render'
import { server } from '../../../test/server'
import { buildUser } from '../../../test/fixtures'
import { useAuthStore } from '../../auth/authStore'
import { MergeSuggestionsPage } from './MergeSuggestionsPage'

const LEFT_ID = '11111111-1111-4111-8111-111111111111'
const RIGHT_ID = '22222222-2222-4222-8222-222222222222'
const THIRD_ID = '44444444-4444-4444-8444-444444444444'
const FOURTH_ID = '55555555-5555-4555-8555-555555555555'
const SUGGESTION_A = '33333333-3333-4333-8333-333333333333'
const SUGGESTION_B = '66666666-6666-4666-8666-666666666666'
const ROOM_ID = '77777777-7777-4777-8777-777777777777'

function buildDevice(
  id: string,
  friendlyName: string,
  {
    health = 'Online' as 'Online' | 'Degraded' | 'Offline',
    pluginDisplayName = 'Zigbee2MQTT' as string | null,
    externalId = '0x0017880104f21',
    roomId = null as string | null,
  } = {},
) {
  return {
    id,
    deviceType: 'Switch',
    friendlyName,
    roomId,
    failoverPolicy: 'PreferPrimary',
    activeSourceId: null,
    sources: [
      {
        id: `${id.slice(0, 8)}-0000-4000-8000-000000000001`,
        pluginInstanceId: '00000000-0000-4000-8000-0000000000a1',
        pluginTypeId: 'zigbee2mqtt',
        pluginDisplayName,
        externalId,
        displayName: externalId,
        deviceType: 'Switch',
        firmwareVersion: null,
        health,
        lastSeenAtUtc: '2026-07-24T10:00:00Z',
        lastHeardAtUtc: '2026-08-14T11:59:00Z',
        priority: 0,
        capabilities: [],
      },
    ],
    updatedAtUtc: '2026-08-14T11:59:00Z',
  }
}

function suggestionRow(id: string, leftId: string, rightId: string, dismissed = false) {
  return {
    id,
    leftLogicalDeviceId: leftId,
    rightLogicalDeviceId: rightId,
    matchKind: 'Name',
    matchValue: 'przyciskbalkon',
    dismissed,
  }
}

describe('MergeSuggestionsPage', () => {
  beforeEach(() => {
    useAuthStore.setState({ user: buildUser(['devices.manage']), status: 'authenticated' })
  })

  it('resolves devices that sit past page one of the paged list, without reading that list', async () => {
    const filler = Array.from({ length: 25 }, (_, i) =>
      buildDevice(`aaaaaaaa-0000-4000-8000-${String(i).padStart(12, '0')}`, `Filler ${i}`),
    )
    const all = [
      ...filler,
      buildDevice(LEFT_ID, 'Przycisk Balkon'),
      buildDevice(RIGHT_ID, 'Przycisk Balkon', {
        health: 'Offline',
        pluginDisplayName: 'Matter',
        externalId: 'node-12',
      }),
    ]
    let listCalls = 0

    server.use(
      http.get('/api/merge-suggestions', () =>
        HttpResponse.json([suggestionRow(SUGGESTION_A, LEFT_ID, RIGHT_ID)]),
      ),
      http.get('/api/logical-devices', ({ request }) => {
        listCalls += 1
        const url = new URL(request.url)
        const pageIndex = Number(url.searchParams.get('pageIndex') ?? '0')
        const pageSize = Math.min(Number(url.searchParams.get('pageSize') ?? '20'), 20)
        return HttpResponse.json({
          items: all.slice(pageIndex * pageSize, (pageIndex + 1) * pageSize),
          totalCount: all.length,
          pageIndex,
          pageSize,
          totalPages: Math.ceil(all.length / pageSize),
        })
      }),
      http.get('/api/logical-devices/:id', ({ params }) => {
        const device = all.find((d) => d.id === String(params.id))
        return device
          ? HttpResponse.json(device)
          : HttpResponse.json({ title: 'Not found', status: 404 }, { status: 404 })
      }),
    )

    render(<MergeSuggestionsPage />)

    await waitFor(() => {
      expect(screen.getByTestId(`merge-panel-${SUGGESTION_A}-${LEFT_ID}`)).toHaveTextContent('Przycisk Balkon')
    })
    expect(screen.getByTestId(`merge-panel-${SUGGESTION_A}-${RIGHT_ID}`)).toHaveTextContent('Przycisk Balkon')
    expect(screen.getByTestId(`merge-panel-${SUGGESTION_A}-${RIGHT_ID}`)).toHaveTextContent('node-12')
    expect(listCalls).toBe(0)
  })

  it('recommends the live device and puts the room name on the panel', async () => {
    server.use(
      http.get('/api/rooms', () =>
        HttpResponse.json([
          { id: ROOM_ID, name: 'Salon', sortOrder: 0, icon: null, deviceCount: 1, utilityMeterCount: 0 },
        ]),
      ),
      http.get('/api/merge-suggestions', () =>
        HttpResponse.json([suggestionRow(SUGGESTION_A, LEFT_ID, RIGHT_ID)]),
      ),
      http.get('/api/logical-devices/:id', ({ params }) =>
        String(params.id) === LEFT_ID
          ? HttpResponse.json(buildDevice(LEFT_ID, 'Przycisk Balkon', { health: 'Offline' }))
          : HttpResponse.json(buildDevice(RIGHT_ID, 'Przycisk Balkon', { roomId: ROOM_ID })),
      ),
    )

    render(<MergeSuggestionsPage />)

    await waitFor(() => {
      expect(screen.getByTestId(`merge-panel-${SUGGESTION_A}-${RIGHT_ID}`)).toHaveTextContent('Salon')
    })
    const rightPanel = screen.getByTestId(`merge-panel-${SUGGESTION_A}-${RIGHT_ID}`)
    expect(rightPanel).toHaveTextContent('Recommended target')
    expect(screen.getAllByText('Recommended target')).toHaveLength(1)
  })

  it('fetches no devices for a suggestion that is already dismissed', async () => {
    const fetchedIds: string[] = []
    server.use(
      http.get('/api/merge-suggestions', () =>
        HttpResponse.json([
          suggestionRow(SUGGESTION_A, LEFT_ID, RIGHT_ID, true),
          suggestionRow(SUGGESTION_B, THIRD_ID, FOURTH_ID),
        ]),
      ),
      http.get('/api/logical-devices/:id', ({ params }) => {
        fetchedIds.push(String(params.id))
        return HttpResponse.json(buildDevice(String(params.id), 'Przycisk Balkon'))
      }),
    )

    render(<MergeSuggestionsPage />)

    await waitFor(() => {
      expect(screen.getByTestId(`merge-panel-${SUGGESTION_B}-${THIRD_ID}`)).toHaveTextContent('Przycisk Balkon')
    })
    await waitFor(() => {
      expect(screen.getByTestId(`merge-panel-${SUGGESTION_B}-${FOURTH_ID}`)).toHaveTextContent('Przycisk Balkon')
    })

    expect([...fetchedIds].sort()).toEqual([THIRD_ID, FOURTH_ID].sort())
    expect(screen.queryByTestId(`merge-card-${SUGGESTION_A}`)).not.toBeInTheDocument()
  })

  it('says there is nothing to review when every suggestion is dismissed', async () => {
    server.use(
      http.get('/api/merge-suggestions', () =>
        HttpResponse.json([suggestionRow(SUGGESTION_A, LEFT_ID, RIGHT_ID, true)]),
      ),
    )

    render(<MergeSuggestionsPage />)

    expect(await screen.findByText('No pending merge suggestions.')).toBeInTheDocument()
    expect(screen.queryByTestId(`merge-card-${SUGGESTION_A}`)).not.toBeInTheDocument()
  })

  it('merges with the clicked panel as target', async () => {
    let merged: { targetId: string; sourceId: string } | null = null
    server.use(
      http.get('/api/merge-suggestions', () =>
        HttpResponse.json([suggestionRow(SUGGESTION_A, LEFT_ID, RIGHT_ID)]),
      ),
      http.get('/api/logical-devices/:id', ({ params }) =>
        HttpResponse.json(buildDevice(String(params.id), 'Przycisk Balkon')),
      ),
      http.post('/api/logical-devices/:targetId/merge/:sourceId', ({ params }) => {
        merged = { targetId: String(params.targetId), sourceId: String(params.sourceId) }
        return HttpResponse.json(String(params.targetId))
      }),
    )

    render(<MergeSuggestionsPage />)
    await userEvent.click(await screen.findByTestId(`merge-into-${SUGGESTION_A}-${RIGHT_ID}`))

    await waitFor(() => {
      expect(merged).toEqual({ targetId: RIGHT_ID, sourceId: LEFT_ID })
    })
    await waitFor(() => {
      expect(screen.getByTestId(`merge-panel-${SUGGESTION_A}-${RIGHT_ID}`)).toBeInTheDocument()
    })
  })

  it('surfaces the backend rejection text, scoped to the card that failed', async () => {
    server.use(
      http.get('/api/merge-suggestions', () =>
        HttpResponse.json([
          suggestionRow(SUGGESTION_A, LEFT_ID, RIGHT_ID),
          suggestionRow(SUGGESTION_B, THIRD_ID, FOURTH_ID),
        ]),
      ),
      http.get('/api/logical-devices/:id', ({ params }) =>
        HttpResponse.json(buildDevice(String(params.id), 'Przycisk Balkon')),
      ),
      http.post('/api/logical-devices/:targetId/merge/:sourceId', ({ params }) =>
        String(params.targetId) === LEFT_ID
          ? HttpResponse.json(
              {
                title: 'Merge rejected',
                detail: 'Cannot merge sources of different device types.',
                status: 409,
              },
              { status: 409 },
            )
          : HttpResponse.json(String(params.targetId)),
      ),
    )

    render(<MergeSuggestionsPage />)
    await userEvent.click(await screen.findByTestId(`merge-into-${SUGGESTION_A}-${LEFT_ID}`))

    await waitFor(() => {
      expect(screen.getAllByRole('alert')).toHaveLength(1)
    })
    const failedCard = screen.getByTestId(`merge-card-${SUGGESTION_A}`)
    expect(within(failedCard).getByRole('alert')).toHaveTextContent(
      'Cannot merge sources of different device types.',
    )
  })

  it('keeps every panel addressable when one device appears in two suggestions', async () => {
    let merged: { targetId: string; sourceId: string } | null = null
    server.use(
      http.get('/api/merge-suggestions', () =>
        HttpResponse.json([
          suggestionRow(SUGGESTION_A, LEFT_ID, RIGHT_ID),
          suggestionRow(SUGGESTION_B, LEFT_ID, THIRD_ID),
        ]),
      ),
      http.get('/api/logical-devices/:id', ({ params }) =>
        HttpResponse.json(buildDevice(String(params.id), 'Przycisk Balkon')),
      ),
      http.post('/api/logical-devices/:targetId/merge/:sourceId', ({ params }) => {
        merged = { targetId: String(params.targetId), sourceId: String(params.sourceId) }
        return HttpResponse.json(String(params.targetId))
      }),
    )

    render(<MergeSuggestionsPage />)

    await waitFor(() => {
      expect(screen.getByTestId(`merge-panel-${SUGGESTION_A}-${LEFT_ID}`)).toBeInTheDocument()
    })
    expect(screen.getByTestId(`merge-panel-${SUGGESTION_B}-${LEFT_ID}`)).toBeInTheDocument()
    expect(screen.getAllByTestId(/^merge-panel-/)).toHaveLength(4)
    expect(screen.getAllByTestId(/^merge-into-/)).toHaveLength(4)

    await userEvent.click(screen.getByTestId(`merge-into-${SUGGESTION_B}-${LEFT_ID}`))

    await waitFor(() => {
      expect(merged).toEqual({ targetId: LEFT_ID, sourceId: THIRD_ID })
    })
  })

  it('clears only the retried card on a retry, leaving the other failure standing', async () => {
    let leftAttempts = 0
    server.use(
      http.get('/api/merge-suggestions', () =>
        HttpResponse.json([
          suggestionRow(SUGGESTION_A, LEFT_ID, RIGHT_ID),
          suggestionRow(SUGGESTION_B, THIRD_ID, FOURTH_ID),
        ]),
      ),
      http.get('/api/logical-devices/:id', ({ params }) =>
        HttpResponse.json(buildDevice(String(params.id), 'Przycisk Balkon')),
      ),
      http.post('/api/logical-devices/:targetId/merge/:sourceId', ({ params }) => {
        const targetId = String(params.targetId)
        if (targetId === THIRD_ID) {
          return HttpResponse.json(
            { title: 'Merge rejected', detail: 'Card B is unhappy.', status: 409 },
            { status: 409 },
          )
        }
        if (targetId === LEFT_ID) {
          leftAttempts += 1
          if (leftAttempts === 1) {
            return HttpResponse.json(
              { title: 'Merge rejected', detail: 'Card A is unhappy.', status: 409 },
              { status: 409 },
            )
          }
        }
        return HttpResponse.json(targetId)
      }),
    )

    render(<MergeSuggestionsPage />)

    await userEvent.click(await screen.findByTestId(`merge-into-${SUGGESTION_A}-${LEFT_ID}`))
    await screen.findByText('Card A is unhappy.')
    await userEvent.click(screen.getByTestId(`merge-into-${SUGGESTION_B}-${THIRD_ID}`))
    await screen.findByText('Card B is unhappy.')

    await userEvent.click(screen.getByTestId(`merge-into-${SUGGESTION_A}-${LEFT_ID}`))

    await waitFor(() => {
      expect(screen.queryByText('Card A is unhappy.')).not.toBeInTheDocument()
    })
    expect(screen.getByTestId(`merge-card-${SUGGESTION_B}`)).toHaveTextContent('Card B is unhappy.')
  })

  it('dismisses a suggestion through the API', async () => {
    let dismissed: string | null = null
    server.use(
      http.get('/api/merge-suggestions', () =>
        HttpResponse.json([suggestionRow(SUGGESTION_A, LEFT_ID, RIGHT_ID)]),
      ),
      http.get('/api/logical-devices/:id', ({ params }) =>
        HttpResponse.json(buildDevice(String(params.id), 'Przycisk Balkon')),
      ),
      http.delete('/api/merge-suggestions/:id', ({ params }) => {
        dismissed = String(params.id)
        return new HttpResponse(null, { status: 204 })
      }),
    )

    render(<MergeSuggestionsPage />)
    await userEvent.click(await screen.findByRole('button', { name: 'Dismiss' }))

    await waitFor(() => {
      expect(dismissed).toBe(SUGGESTION_A)
    })
  })

  it('degrades a side the API answers 404 for', async () => {
    server.use(
      http.get('/api/merge-suggestions', () =>
        HttpResponse.json([suggestionRow(SUGGESTION_A, LEFT_ID, RIGHT_ID)]),
      ),
      http.get('/api/logical-devices/:id', ({ params }) =>
        String(params.id) === LEFT_ID
          ? HttpResponse.json(buildDevice(LEFT_ID, 'Przycisk Balkon'))
          : HttpResponse.json({ title: 'Not found', status: 404 }, { status: 404 }),
      ),
    )

    render(<MergeSuggestionsPage />)

    await waitFor(() => {
      expect(screen.getByText(/no longer exists/i)).toBeInTheDocument()
    })
    expect(screen.queryByTestId(`merge-into-${SUGGESTION_A}-${LEFT_ID}`)).not.toBeInTheDocument()
  })

  it('does not claim a device is gone when the request merely failed', async () => {
    server.use(
      http.get('/api/merge-suggestions', () =>
        HttpResponse.json([suggestionRow(SUGGESTION_A, LEFT_ID, RIGHT_ID)]),
      ),
      http.get('/api/logical-devices/:id', ({ params }) =>
        String(params.id) === LEFT_ID
          ? HttpResponse.json(buildDevice(LEFT_ID, 'Przycisk Balkon'))
          : HttpResponse.json({ title: 'Server error', status: 500 }, { status: 500 }),
      ),
    )

    render(<MergeSuggestionsPage />)

    await waitFor(() => {
      expect(screen.getByTestId(`merge-panel-${SUGGESTION_A}-${LEFT_ID}`)).toHaveTextContent('Przycisk Balkon')
    })
    expect(screen.queryByText(/no longer exists/i)).not.toBeInTheDocument()
    expect(screen.getByTestId(`merge-panel-${SUGGESTION_A}-${RIGHT_ID}`)).toHaveTextContent(/could not load/i)
  })
})
