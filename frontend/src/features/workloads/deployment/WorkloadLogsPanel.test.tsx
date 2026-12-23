import { act, cleanup, render, screen, waitFor } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
import { afterEach, describe, expect, it, vi } from 'vitest'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { HubConnectionBuilder } from '@microsoft/signalr'
import { AppThemeProvider } from '../../../lib/theme-provider'
import { apiClient } from '../../../lib/api'
import { WorkloadLogsPanel } from './WorkloadLogsPanel'
import { LOG_STREAM_BUFFER_LINES, queueBounded } from './logBuffer'
import type { WorkloadLogsResponse } from '../../../contracts/generated/workloads'

afterEach(() => {
  cleanup()
  vi.restoreAllMocks()
})

function wrap(ui: React.ReactElement) {
  const qc = new QueryClient({ defaultOptions: { queries: { retry: false } } })
  return render(
    <AppThemeProvider>
      <QueryClientProvider client={qc}>{ui}</QueryClientProvider>
    </AppThemeProvider>,
  )
}

const ID = '22222222-2222-2222-2222-222222222222'

function logs(overrides: Partial<WorkloadLogsResponse>): WorkloadLogsResponse {
  return { providerAvailable: true, lines: [], truncated: false, message: null, ...overrides }
}

describe('WorkloadLogsPanel — restart-boundary markers', () => {
  it('renders a "container restarted" boundary for a restart-marker line, not its raw text', async () => {
    vi.spyOn(apiClient.workloads, 'logs').mockResolvedValue(
      logs({
        lines: [
          { text: 'first boot', atUtc: null, isRestartMarker: false, isGapMarker: false },
          { text: 'IGNORED RAW MARKER TEXT', atUtc: null, isRestartMarker: true, isGapMarker: false },
          { text: 'second boot', atUtc: null, isRestartMarker: false, isGapMarker: false },
        ],
      }),
    )

    wrap(<WorkloadLogsPanel id={ID} provider="kubernetes" />)

    expect(await screen.findByText('first boot')).toBeInTheDocument()
    expect(screen.getByText('second boot')).toBeInTheDocument()
    expect(screen.getByText(/container restarted/i)).toBeInTheDocument()
    expect(screen.queryByText('IGNORED RAW MARKER TEXT')).toBeNull()
  })

  it('renders a gap marker as a "Some lines were skipped" separator, not its raw text', async () => {
    vi.spyOn(apiClient.workloads, 'logs').mockResolvedValue(
      logs({
        lines: [
          { text: 'before', atUtc: null, isRestartMarker: false, isGapMarker: false },
          { text: 'RAW GAP TEXT', atUtc: null, isRestartMarker: false, isGapMarker: true },
          { text: 'after', atUtc: null, isRestartMarker: false, isGapMarker: false },
        ],
      }),
    )

    wrap(<WorkloadLogsPanel id={ID} provider="kubernetes" />)

    expect(await screen.findByTestId('workload-logs-gap-marker')).toHaveTextContent('Some lines were skipped')
    expect(screen.getByText('before')).toBeInTheDocument()
    expect(screen.getByText('after')).toBeInTheDocument()
    expect(screen.queryByText('RAW GAP TEXT')).toBeNull()
  })

  it('toggles the previous-container view, re-querying logs with previous:true', async () => {
    const spy = vi.spyOn(apiClient.workloads, 'logs').mockResolvedValue(
      logs({ lines: [{ text: 'current line', atUtc: null, isRestartMarker: false, isGapMarker: false }] }),
    )

    wrap(<WorkloadLogsPanel id={ID} provider="kubernetes" />)
    await screen.findByText('current line')

    expect(spy).toHaveBeenCalled()
    expect(spy.mock.calls.every(([, opts]) => opts?.previous !== true)).toBe(true)

    await userEvent.click(screen.getByLabelText('Previous container'))

    await waitFor(() => {
      expect(spy.mock.calls.some(([, opts]) => opts?.previous === true)).toBe(true)
    })
  })
})

describe('WorkloadLogsPanel — the previous log of a container', () => {
  const NOTE = 'This container has not restarted, so there is no previous log. This is its current log.'
  const line = (text: string, isRestartMarker = false) => ({ text, atUtc: null, isRestartMarker, isGapMarker: false })

  function serve(previousLines: ReturnType<typeof line>[]) {
    vi.spyOn(apiClient.workloads, 'logs').mockImplementation((_id, options) =>
      Promise.resolve(logs({ lines: options?.previous ? previousLines : [line('current line')] })))
  }

  it('says that the lines are the current log when the container has no previous one, only while asked for it', async () => {
    serve([line('only run')])
    wrap(<WorkloadLogsPanel id={ID} provider="kubernetes" />)
    await screen.findByText('current line')
    expect(screen.queryByText(NOTE)).toBeNull()

    await userEvent.click(screen.getByLabelText('Previous container'))
    expect(await screen.findByText(NOTE)).toBeInTheDocument()

    await userEvent.click(screen.getByLabelText('Previous container'))
    expect(screen.queryByText(NOTE)).toBeNull()
  })

  it('says nothing when the previous log ends at a restart', async () => {
    serve([line('former run'), line('', true)])
    wrap(<WorkloadLogsPanel id={ID} provider="kubernetes" />)
    await screen.findByText('current line')

    await userEvent.click(screen.getByLabelText('Previous container'))

    expect(await screen.findByText('former run')).toBeInTheDocument()
    expect(screen.queryByText(NOTE)).toBeNull()
  })
})

describe('WorkloadLogsPanel — live SignalR tail', () => {
  type StreamObserver = {
    next: (line: { text: string; atUtc: string | null; isRestartMarker: boolean; isGapMarker: boolean }) => void
    complete?: () => void
    error?: (e: unknown) => void
  }

  function lastStreamObserver(): StreamObserver | undefined {
    return (globalThis as Record<string, unknown>).__lastStreamObserver as StreamObserver | undefined
  }

  function lastStreamArgs(): unknown[] | undefined {
    return (globalThis as Record<string, unknown>).__lastStreamArgs as unknown[] | undefined
  }

  function resetStream() {
    ;(globalThis as Record<string, unknown>).__lastStreamObserver = undefined
    ;(globalThis as Record<string, unknown>).__lastStreamArgs = undefined
  }

  it('opens no stream until the viewer asks to follow, then streams', async () => {
    vi.spyOn(apiClient.workloads, 'logs').mockResolvedValue(
      logs({ providerAvailable: true, lines: [{ text: 'tail line', atUtc: null, isRestartMarker: false, isGapMarker: false }] }),
    )
    resetStream()

    wrap(<WorkloadLogsPanel id={ID} provider="kubernetes" />)
    await screen.findByText('tail line')
    expect(lastStreamArgs()).toBeUndefined()

    await userEvent.click(screen.getByLabelText('Follow live'))
    await waitFor(() => expect(lastStreamArgs()).toEqual(['StreamLogs', ID, 200]))
  })

  it('keeps only the newest lines of a long stream', async () => {
    vi.spyOn(apiClient.workloads, 'logs').mockResolvedValue(logs({ providerAvailable: true, lines: [] }))
    resetStream()

    wrap(<WorkloadLogsPanel id={ID} provider="kubernetes" />)
    await userEvent.click(await screen.findByLabelText('Follow live'))
    await waitFor(() => expect(lastStreamObserver()).toBeDefined())
    const observer = lastStreamObserver()!

    const total = LOG_STREAM_BUFFER_LINES + 5
    act(() => {
      for (let i = 0; i < total; i++) observer.next({ text: `line ${i}`, atUtc: null, isRestartMarker: false, isGapMarker: false })
    })

    expect(await screen.findByText(`line ${total - 1}`)).toBeInTheDocument()
    expect(screen.getByText('line 5')).toBeInTheDocument()
    expect(screen.queryByText('line 4')).toBeNull()
    expect(screen.getByTestId('workload-logs-body').children).toHaveLength(LOG_STREAM_BUFFER_LINES)
  })

  it('renders the streamed recent batch and a subsequently pushed live line', async () => {
    vi.spyOn(apiClient.workloads, 'logs').mockResolvedValue(logs({ providerAvailable: true, lines: [] }))
    resetStream()

    wrap(<WorkloadLogsPanel id={ID} provider="kubernetes" />)

    await userEvent.click(await screen.findByLabelText('Follow live'))
    await waitFor(() => expect(lastStreamObserver()).toBeDefined())

    expect(lastStreamArgs()).toEqual(['StreamLogs', ID, 200])

    const observer = lastStreamObserver()!

    act(() => {
      observer.next({ text: 'boot line 1', atUtc: null, isRestartMarker: false, isGapMarker: false })
      observer.next({ text: 'boot line 2', atUtc: null, isRestartMarker: false, isGapMarker: false })
    })
    expect(await screen.findByText('boot line 1')).toBeInTheDocument()
    expect(screen.getByText('boot line 2')).toBeInTheDocument()

    act(() => {
      observer.next({ text: 'live line 3', atUtc: null, isRestartMarker: false, isGapMarker: false })
    })
    expect(await screen.findByText('live line 3')).toBeInTheDocument()
  })
})

describe('WorkloadLogsPanel — the log of one replica', () => {
  const line = (text: string) => ({ text, atUtc: null, isRestartMarker: false, isGapMarker: false })
  const stream = () => globalThis as unknown as {
    __lastStreamArgs?: unknown[]
    __lastStreamObserver?: { next: (value: ReturnType<typeof line>) => void }
  }

  function serveReplicas() {
    return vi.spyOn(apiClient.workloads, 'logs').mockImplementation((_id, options) =>
      Promise.resolve(logs({ lines: [line(`tail of ${options?.replica}`)] })))
  }

  function panel(client: QueryClient, replica: string) {
    return (
      <AppThemeProvider>
        <QueryClientProvider client={client}>
          <WorkloadLogsPanel id={ID} provider="kubernetes" replica={replica} />
        </QueryClientProvider>
      </AppThemeProvider>
    )
  }

  it('asks for the replica and follows it through the replica stream', async () => {
    const spy = serveReplicas()
    stream().__lastStreamArgs = undefined

    render(panel(new QueryClient(), 'pool-a'))
    expect(await screen.findByText('tail of pool-a')).toBeInTheDocument()
    expect(spy.mock.calls[0][1]?.replica).toBe('pool-a')

    await userEvent.click(screen.getByLabelText('Follow live'))

    await waitFor(() => expect(stream().__lastStreamArgs).toEqual(['StreamReplicaLogs', ID, 'pool-a', 200]))
  })

  it('drops the lines of the former replica on a switch, those not yet shown included', async () => {
    serveReplicas()
    stream().__lastStreamObserver = undefined
    const client = new QueryClient()
    const view = render(panel(client, 'pool-a'))
    await screen.findByText('tail of pool-a')
    await userEvent.click(screen.getByLabelText('Follow live'))
    await waitFor(() => expect(stream().__lastStreamObserver).toBeDefined())
    const former = stream().__lastStreamObserver!
    act(() => former.next(line('shown from a')))
    expect(await screen.findByText('shown from a')).toBeInTheDocument()
    act(() => former.next(line('buffered from a')))

    view.rerender(panel(client, 'pool-b'))

    expect(screen.queryByText('shown from a')).toBeNull()
    expect(await screen.findByText('tail of pool-b')).toBeInTheDocument()
    await waitFor(() => expect(stream().__lastStreamArgs).toEqual(['StreamReplicaLogs', ID, 'pool-b', 200]))
    act(() => {
      former.next(line('late from a'))
      stream().__lastStreamObserver!.next(line('shown from b'))
    })
    expect(await screen.findByText('shown from b')).toBeInTheDocument()
    expect(screen.queryByText(/from a$/)).toBeNull()
  })
})

describe('WorkloadLogsPanel — the live view across a lost connection', () => {
  type Line = { text: string; atUtc: string | null; isRestartMarker: boolean; isGapMarker: boolean }
  type Connection = {
    state: string
    onreconnected: { mock: { calls: [[() => void]] } }
    onclose: { mock: { calls: [[() => void]] } }
  }
  type Observer = { next: (value: Line) => void; error: (e: unknown) => void; complete: () => void }

  const STOPPED = 'The live log stopped. Turn on Follow live to start it again.'
  const line = (text: string): Line => ({ text, atUtc: null, isRestartMarker: false, isGapMarker: false })
  const handles = () => globalThis as unknown as {
    __lastSignalRConn?: Connection
    __lastStreamArgs?: unknown[]
    __lastStreamObserver?: Observer
  }
  const shownLines = () => [...screen.getByTestId('workload-logs-body').children].map((child) => child.textContent)

  function panel(client: QueryClient, replica: string) {
    return (
      <AppThemeProvider>
        <QueryClientProvider client={client}>
          <WorkloadLogsPanel id={ID} provider="kubernetes" replica={replica} />
        </QueryClientProvider>
      </AppThemeProvider>
    )
  }

  async function follow() {
    vi.spyOn(apiClient.workloads, 'logs').mockImplementation((_id, options) =>
      Promise.resolve(logs({ lines: [line(`tail of ${options?.replica}`)] })))
    handles().__lastStreamObserver = undefined
    const client = new QueryClient()
    const view = render(panel(client, 'pool-a'))
    await screen.findByText('tail of pool-a')
    await userEvent.click(screen.getByLabelText('Follow live'))
    await waitFor(() => expect(handles().__lastStreamObserver).toBeDefined())
    const connection = handles().__lastSignalRConn!
    connection.state = 'Connected'
    const observer = handles().__lastStreamObserver!
    act(() => {
      observer.next(line('one'))
      observer.next(line('two'))
    })
    await screen.findByText('two')
    return { client, view, connection, observer }
  }

  async function loseConnection(connection: Connection, observer: Observer) {
    await act(async () => {
      observer.error(new Error('connection lost'))
      connection.state = 'Reconnecting'
    })
  }

  it('keeps the lines while reconnecting, then reopens the stream and replaces them with the resent tail', async () => {
    const { connection, observer } = await follow()

    await loseConnection(connection, observer)

    expect(screen.getByLabelText('Follow live')).toBeChecked()
    expect(shownLines()).toEqual(['one', 'two'])
    expect(screen.queryByText(STOPPED)).toBeNull()

    handles().__lastStreamArgs = undefined
    act(() => {
      connection.state = 'Connected'
      connection.onreconnected.mock.calls[0][0]()
    })

    expect(handles().__lastStreamArgs).toEqual(['StreamReplicaLogs', ID, 'pool-a', 200])
    expect(shownLines()).toEqual(['one', 'two'])
    act(() => {
      const reopened = handles().__lastStreamObserver!
      reopened.next(line('one'))
      reopened.next(line('two'))
      reopened.next(line('three'))
    })
    await screen.findByText('three')
    expect(shownLines()).toEqual(['one', 'two', 'three'])
  })

  it.each<[string, (connection: Connection, observer: Observer) => void]>([
    ['the retries run out', (connection) => {
      connection.state = 'Disconnected'
      connection.onclose.mock.calls[0][0]()
    }],
    ['the server completes the stream', (_connection, observer) => observer.complete()],
    ['the stream fails on a working connection', (_connection, observer) => observer.error(new Error('refused'))],
  ])('switches following off and says so when %s', async (_name, stop) => {
    const { connection, observer } = await follow()

    await act(async () => stop(connection, observer))

    expect(screen.getByLabelText('Follow live')).not.toBeChecked()
    expect(screen.getByText(STOPPED)).toBeInTheDocument()
    expect(shownLines()).toEqual(['one', 'two'])

    await userEvent.click(screen.getByLabelText('Follow live'))

    expect(screen.queryByText(STOPPED)).toBeNull()
    expect(shownLines()).toEqual(['one', 'two'])
  })

  it('switches following off and says so when the live view cannot be started', async () => {
    const build = HubConnectionBuilder.prototype.build
    vi.spyOn(HubConnectionBuilder.prototype, 'build').mockImplementation(function (this: HubConnectionBuilder) {
      const connection = build.call(this)
      connection.start = () => Promise.reject(new Error('no route'))
      return connection
    })
    vi.spyOn(apiClient.workloads, 'logs').mockResolvedValue(logs({ lines: [line('tail line')] }))

    wrap(<WorkloadLogsPanel id={ID} provider="kubernetes" />)
    await screen.findByText('tail line')
    await userEvent.click(screen.getByLabelText('Follow live'))

    expect(await screen.findByText(STOPPED)).toBeInTheDocument()
    expect(screen.getByLabelText('Follow live')).not.toBeChecked()
    expect(screen.getByText('tail line')).toBeInTheDocument()
  })

  it('does not reopen the stream of the former replica after a switch during a reconnect', async () => {
    const { client, view, connection, observer } = await follow()
    await loseConnection(connection, observer)

    view.rerender(panel(client, 'pool-b'))
    await waitFor(() => expect(handles().__lastStreamArgs).toEqual(['StreamReplicaLogs', ID, 'pool-b', 200]))
    handles().__lastStreamArgs = undefined
    act(() => connection.onreconnected.mock.calls[0][0]())

    expect(handles().__lastStreamArgs).toBeUndefined()
  })

  it.each<[string, (client: QueryClient, view: ReturnType<typeof render>) => Promise<void>]>([
    ['the replica', async (client, view) => view.rerender(panel(client, 'pool-b'))],
    ['"Previous container"', async () => userEvent.click(screen.getByLabelText('Previous container'))],
  ])('drops the notice and the former lines when %s changes', async (_name, change) => {
    const { client, view, observer } = await follow()
    act(() => observer.complete())
    expect(screen.getByText(STOPPED)).toBeInTheDocument()

    await change(client, view)

    expect(screen.queryByText(STOPPED)).toBeNull()
    expect(screen.queryByText('two')).toBeNull()
  })
})

describe('WorkloadLogsPanel — manual-mode troubleshooting', () => {
  it('shows a troubleshooting checklist (not a spinner) when the provider is unavailable', async () => {
    vi.spyOn(apiClient.workloads, 'logs').mockResolvedValue(
      logs({ providerAvailable: false, message: 'logs unavailable — manual provider' }),
    )

    wrap(<WorkloadLogsPanel id={ID} provider="manual" />)

    const checklist = await screen.findByTestId('workload-logs-manual-checklist')
    expect(checklist).toBeInTheDocument()
    expect(screen.getByText(/logs unavailable/i)).toBeInTheDocument()
    expect(screen.queryByRole('progressbar')).toBeNull()
    expect(checklist.querySelectorAll('li').length).toBeGreaterThan(1)
    expect(checklist).toHaveTextContent('session diagnostics below')
  })
})

describe('WorkloadLogsPanel — lines waiting to be rendered', () => {
  it('keeps only the newest lines while no render runs, as in a throttled hidden tab', () => {
    const pending: { text: string; atUtc: string | null; isRestartMarker: boolean; isGapMarker: boolean }[] = []
    const total = LOG_STREAM_BUFFER_LINES * 3
    for (let i = 0; i < total; i++) queueBounded(pending, { text: `line ${i}`, atUtc: null, isRestartMarker: false, isGapMarker: false })

    expect(pending).toHaveLength(LOG_STREAM_BUFFER_LINES)
    expect(pending[0].text).toBe(`line ${total - LOG_STREAM_BUFFER_LINES}`)
    expect(pending[pending.length - 1].text).toBe(`line ${total - 1}`)
  })
})
