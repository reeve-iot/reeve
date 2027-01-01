import type { ReactNode } from 'react'
import { render, screen, waitFor } from '@testing-library/react'
import { QueryClient, QueryClientProvider, useQuery } from '@tanstack/react-query'
import { http, HttpResponse } from 'msw'
import { afterEach, describe, expect, it, vi } from 'vitest'
import { server } from '../../test/server'
import { isRemovedTarget } from '../../lib/missingReferences'
import { typedDeviceQueryOptions } from './joinedDeviceRead'

function deviceId(index: number): string {
  return `00000000-0000-4000-8000-${String(index).padStart(12, '0')}`
}

function detail(id: string) {
  return {
    id,
    sourceId: 'source',
    deviceType: 'Light',
    friendlyName: `Lamp ${id.slice(-3)}`,
    availability: 'Online',
    freshness: 'fresh',
    effectiveAccess: { deviceId: id, canView: true, canControl: true, resolutionSource: 'RolePermissions', overrideMode: null },
    availabilityDescriptor: null,
    canonicalState: null,
    isControllable: true,
    state: null,
    capabilities: [],
    recentCommands: [],
    unmappedProperties: [],
  }
}

function serveBulk(answer: (ids: string[]) => Response = (ids) => HttpResponse.json(ids.map(detail))): string[][] {
  const requests: string[][] = []
  server.use(
    http.get('/api/devices/bulk', ({ request }) => {
      const ids = new URL(request.url).searchParams.getAll('ids')
      requests.push(ids)
      return answer(ids)
    }),
  )
  return requests
}

function Reader({ id }: { id: string }) {
  const { data, error } = useQuery(typedDeviceQueryOptions(id))
  if (error) return <p>{`${isRemovedTarget(error) ? 'removed' : 'failed'} ${id.slice(-3)}`}</p>
  return data ? <p>{data.friendlyName}</p> : null
}

function renderReaders(ids: string[], retry: number | false = false) {
  const client = new QueryClient({ defaultOptions: { queries: { retry } } })
  const wrapper = ({ children }: { children: ReactNode }) => <QueryClientProvider client={client}>{children}</QueryClientProvider>
  render(<>{ids.map((id, index) => <Reader key={`${id}-${index}`} id={id} />)}</>, { wrapper })
  return client
}

describe('joined device read', () => {
  const ids = [deviceId(1), deviceId(2), deviceId(3)]

  afterEach(() => {
    vi.useRealTimers()
  })

  it('matches a device asked for in upper case with the lower-case answer', async () => {
    const asked = 'ABCDEF00-0000-4000-8000-0000000000AB'
    serveBulk((requested) => HttpResponse.json(requested.map((id) => detail(id.toLowerCase()))))

    renderReaders([asked])

    expect(await screen.findByText(`Lamp ${asked.slice(-3).toLowerCase()}`)).toBeInTheDocument()
  })

  it('reads the devices of a failed request again in one request', async () => {
    vi.useFakeTimers({ shouldAdvanceTime: true })
    let failures = 1
    const requests = serveBulk((asked) =>
      failures-- > 0 ? new HttpResponse(null, { status: 500 }) : HttpResponse.json(asked.map(detail)))

    renderReaders(ids, 1)
    await vi.waitFor(() => expect(requests).toHaveLength(1))
    await vi.advanceTimersByTimeAsync(1_000)

    for (const id of ids) expect(await screen.findByText(`Lamp ${id.slice(-3)}`)).toBeInTheDocument()
    expect(requests).toEqual([ids, ids])
  })

  it('reads the devices mounted together in one request and gives each its own', async () => {
    const requests = serveBulk((asked) => HttpResponse.json([...asked].reverse().map(detail)))

    const client = renderReaders(ids)

    for (const id of ids) expect(await screen.findByText(`Lamp ${id.slice(-3)}`)).toBeInTheDocument()
    expect(requests).toEqual([ids])
    for (const id of ids) expect(client.getQueryData(typedDeviceQueryOptions(id).queryKey)?.id).toBe(id)
  })

  it('splits more than a hundred devices into parts of a hundred', async () => {
    const many = Array.from({ length: 205 }, (_, index) => deviceId(index + 1))
    const requests = serveBulk()

    renderReaders(many)

    expect(await screen.findByText('Lamp 205')).toBeInTheDocument()
    await waitFor(() => expect(screen.getAllByText(/^Lamp /)).toHaveLength(205))
    expect(requests.map((part) => part.length).sort((a, b) => b - a)).toEqual([100, 100, 5])
    expect(requests.flat().sort()).toEqual([...many].sort())
  })

  it('calls only the device the answer leaves out removed', async () => {
    serveBulk((asked) => HttpResponse.json(asked.filter((id) => id !== ids[1]).map(detail)))

    renderReaders(ids)

    expect(await screen.findByText('removed 002')).toBeInTheDocument()
    expect(screen.getByText('Lamp 001')).toBeInTheDocument()
    expect(screen.getByText('Lamp 003')).toBeInTheDocument()
  })

  it('fails every waiter of a failed request and none of another part', async () => {
    const many = Array.from({ length: 102 }, (_, index) => deviceId(index + 1))
    serveBulk((asked) =>
      asked.length === 100
        ? HttpResponse.json(asked.map(detail))
        : new HttpResponse(null, { status: 500 }))

    renderReaders(many)

    expect(await screen.findByText('failed 101')).toBeInTheDocument()
    expect(await screen.findByText('failed 102')).toBeInTheDocument()
    await waitFor(() => expect(screen.getAllByText(/^Lamp /)).toHaveLength(100))
  })

  it('reads several invalidated devices again in one request', async () => {
    const requests = serveBulk()
    const client = renderReaders(ids)
    await screen.findByText('Lamp 003')

    await Promise.all(ids.map((id) => client.invalidateQueries({ queryKey: typedDeviceQueryOptions(id).queryKey })))

    expect(requests).toEqual([ids, ids])
  })

  it('sends a device asked for twice once and answers both', async () => {
    const requests = serveBulk()
    const client = new QueryClient()
    const other = new QueryClient()

    const answers = await Promise.all([
      client.query(typedDeviceQueryOptions(ids[0])),
      other.query(typedDeviceQueryOptions(ids[0])),
    ])

    expect(answers.map((device) => device.id)).toEqual([ids[0], ids[0]])
    expect(requests).toEqual([[ids[0]]])
  })
})
