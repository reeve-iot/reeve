import { act, screen, within } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
import { setupUser } from '../../../test/userEvent'
import MenuList from '@mui/material/MenuList'
import { http, HttpResponse } from 'msw'
import { useState } from 'react'
import { afterEach, beforeAll, beforeEach, describe, expect, it, vi } from 'vitest'

import { useAuthStore } from '../../auth/authStore'
import { buildUser, physicalDeviceDetailsFixture, testIds } from '../../../test/fixtures'
import { render, renderApp, warmUpRoute } from '../../../test/render'
import { server } from '../../../test/server'
import { RediscoverMenuItem, RediscoveryResult } from './DeviceModelSection'
import { useRediscovery } from './useRediscovery'

const SOURCE = testIds.sourceKitchenGh
const DEVICE = testIds.logicalKitchenLight
const JOB = 'c3c3c3c3-c3c3-4c3c-8c3c-c3c3c3c3c3c3'
const EVENT = 'd4d4d4d4-d4d4-4d4d-8d4d-d4d4d4d4d4d4'

function job(overrides: Record<string, unknown>) {
  return {
    id: JOB,
    sourceId: SOURCE,
    state: 'queued',
    reason: null,
    modelEventId: null,
    revalidation: null,
    createdAtUtc: '2026-10-10T08:00:00Z',
    updatedAtUtc: new Date().toISOString(),
    deadlineUtc: '2026-10-10T08:02:00Z',
    ...overrides,
  }
}

const modelEvent = {
  id: EVENT,
  deviceId: DEVICE,
  sourceId: SOURCE,
  origin: 'redescribe',
  classification: 'Mixed',
  deltas: [
    { kind: 'channel-added', category: 'Additive', key: 'switch', oldNumber: null, newNumber: 3 },
    { kind: 'channel-removed', category: 'Breaking', key: 'switch', oldNumber: 2, newNumber: null },
  ],
  renumberMap: [{ capabilityKey: 'switch', oldNumber: 1, newNumber: 2 }],
  createdAtUtc: '2026-10-10T08:00:05Z',
}

const finding = {
  id: 'e5e5e5e5-e5e5-4e5e-8e5e-e5e5e5e5e5e5',
  deviceId: DEVICE,
  objectType: 'automation',
  objectId: 'f6f6f6f6-f6f6-4f6f-8f6f-f6f6f6f6f6f6',
  reference: 'switch[2].isOn',
  code: 'device.channel.missing',
  message: 'Night lights uses channel 2, which the device no longer has.',
  severity: 'Error',
  modelEventId: EVENT,
  createdAtUtc: '2026-10-10T08:00:06Z',
  clearedAtUtc: null,
}

function serveJobStates(...states: Array<Record<string, unknown>>) {
  let served = 0
  let credits = 0
  const waiting: Array<() => void> = []
  const drain = () => {
    while (credits > 0 && waiting.length > 0) {
      credits -= 1
      waiting.shift()?.()
    }
  }
  const gets = {
    count: 0,
    onServe: undefined as ((answer: number) => void) | undefined,
    advance(answers = 1) {
      credits += answers
      drain()
    },
    open() {
      credits = Infinity
      drain()
    },
  }
  server.use(
    http.post(`/api/devices/sources/${SOURCE}/rediscover`, () => HttpResponse.json(job({}), { status: 202 })),
    http.get(`/api/devices/sources/${SOURCE}/rediscover/${JOB}`, async () => {
      gets.count += 1
      await new Promise<void>((resolve) => {
        waiting.push(resolve)
        drain()
      })
      gets.onServe?.(served + 1)
      const next = states[Math.min(served++, states.length - 1)]
      if (typeof next.http === 'number') return HttpResponse.json({ title: 'Bad gateway' }, { status: next.http })
      return HttpResponse.json(job(next))
    }),
  )
  return gets
}

function Harness({ supportsRedescribe = true, canManage = true }: { supportsRedescribe?: boolean; canManage?: boolean }) {
  const rediscovery = useRediscovery({ deviceSourceId: SOURCE, logicalDeviceId: DEVICE, pollIntervalMs: 10 })
  return (
    <>
      {canManage && supportsRedescribe ? (
        <MenuList>
          <RediscoverMenuItem rediscovery={rediscovery} logicalDeviceDisplayName="Kitchen Light" />
        </MenuList>
      ) : null}
      {canManage ? <RediscoveryResult rediscovery={rediscovery} /> : null}
    </>
  )
}

function renderSection(props: React.ComponentProps<typeof Harness> = {}) {
  return render(<Harness {...props} />)
}

async function advance(ms: number) {
  await act(async () => {
    await vi.advanceTimersByTimeAsync(ms)
  })
}

describe('Rediscover', () => {
  beforeEach(() => {
    useAuthStore.getState().setAuthenticated(buildUser(['devices.view', 'devices.manage']))
  })

  afterEach(() => {
    vi.useRealTimers()
  })

  it('offers no action for a source whose plugin cannot re-describe, or to a caller without devices.manage', () => {
    const { unmount } = renderSection({ supportsRedescribe: false })
    expect(screen.queryByRole('menuitem', { name: /rediscover/i })).not.toBeInTheDocument()
    unmount()

    renderSection({ canManage: false })
    expect(screen.queryByRole('menuitem', { name: /rediscover/i })).not.toBeInTheDocument()
  })

  it('follows the job to applied, shows the diff at once and refreshes the findings when the re-check finishes', async () => {
    const user = setupUser()
    let findings: unknown[] = []
    server.use(
      http.get(`/api/devices/${DEVICE}/model-findings`, () => HttpResponse.json(findings)),
      http.get(`/api/devices/${DEVICE}/model-events`, () => HttpResponse.json([modelEvent])),
    )
    const gets = serveJobStates(
      { state: 'queued' },
      { state: 'running' },
      { state: 'applied', modelEventId: EVENT, revalidation: 'pending' },
      { state: 'applied', modelEventId: EVENT, revalidation: 'done' },
    )
    gets.onServe = (answer) => {
      if (answer === 4) findings = [finding]
    }
    renderSection()

    await user.click(screen.getByRole('menuitem', { name: 'Rediscover' }))
    expect(await screen.findByRole('progressbar', { name: 'Re-discovery progress' })).toBeInTheDocument()
    expect(screen.getByRole('menuitem', { name: 'Rediscover' })).toHaveAttribute('aria-disabled', 'true')
    gets.advance(3)

    const changes = await screen.findByRole('region', { name: 'Model changes' })
    expect(within(changes).getByText('Channel added · switch (3)')).toBeInTheDocument()
    expect(within(changes).getByText('Channel removed · switch (was 2)')).toBeInTheDocument()
    expect(within(changes).getByText('switch: channel 1 is now channel 2')).toBeInTheDocument()
    expect(within(changes).getByText('Breaking and additive')).toBeInTheDocument()

    expect(screen.getByText(/still being checked/)).toBeInTheDocument()
    expect(screen.queryByRole('progressbar')).not.toBeInTheDocument()
    expect(screen.getByRole('menuitem', { name: 'Rediscover again' })).not.toHaveAttribute('aria-disabled', 'true')
    expect(await screen.findByText('No findings')).toBeInTheDocument()
    gets.advance()

    expect(await screen.findByText(finding.message)).toBeInTheDocument()
    expect(screen.getByText(/everything that uses this device has been checked/)).toBeInTheDocument()
  })

  it('stops polling once the re-check is done, and when the section goes away', async () => {
    vi.useFakeTimers({ shouldAdvanceTime: true })
    const user = setupUser()
    server.use(http.get(`/api/devices/${DEVICE}/model-events`, () => HttpResponse.json([modelEvent])))
    const gets = serveJobStates({ state: 'running' }, { state: 'applied', modelEventId: EVENT, revalidation: 'done' })
    gets.open()
    const { unmount } = renderSection()

    await user.click(screen.getByRole('menuitem', { name: 'Rediscover' }))
    await screen.findByText(/everything that uses this device has been checked/)
    const settledCount = gets.count
    await advance(300)
    expect(gets.count).toBe(settledCount)

    unmount()
    server.use(
      http.get(`/api/devices/sources/${SOURCE}/rediscover/${JOB}`, () => { gets.count += 1; return HttpResponse.json(job({})) }),
    )
    await advance(100)
    expect(gets.count).toBe(settledCount)
  })

  it('stops asking about a re-check that has been pending for ten minutes', async () => {
    vi.useFakeTimers({ shouldAdvanceTime: true })
    const user = setupUser()
    server.use(http.get(`/api/devices/${DEVICE}/model-events`, () => HttpResponse.json([modelEvent])))
    const gets = serveJobStates({
      state: 'applied', modelEventId: EVENT, revalidation: 'pending',
      updatedAtUtc: new Date(Date.now() - 11 * 60_000).toISOString(),
    })
    gets.open()
    renderSection()

    await user.click(screen.getByRole('menuitem', { name: 'Rediscover' }))
    await screen.findByRole('region', { name: 'Model changes' })
    const settledCount = gets.count
    await advance(300)
    expect(gets.count).toBe(settledCount)
  })

  it('treats a job state it does not know as final', async () => {
    vi.useFakeTimers({ shouldAdvanceTime: true })
    const user = setupUser()
    const gets = serveJobStates({ state: 'rolling-back' })
    gets.open()
    renderSection()

    await user.click(screen.getByRole('menuitem', { name: 'Rediscover' }))

    expect(await screen.findByText(/state this version does not recognise \(rolling-back\)/)).toBeInTheDocument()
    const settledCount = gets.count
    await advance(300)
    expect(gets.count).toBe(settledCount)
    expect(screen.getByRole('menuitem', { name: 'Rediscover again' })).not.toHaveAttribute('aria-disabled', 'true')
  })

  it('keeps polling through a transient server error and says it is still checking', async () => {
    const user = setupUser()
    const gets = serveJobStates({ http: 502 }, { http: 502 }, { state: 'running' }, { state: 'failed', reason: 'timeout' })
    renderSection()

    await user.click(screen.getByRole('menuitem', { name: 'Rediscover' }))
    gets.advance()

    expect(await screen.findByText(/Lost contact with the server, still checking/)).toBeInTheDocument()
    expect(screen.queryByRole('alert')).not.toBeInTheDocument()
    gets.open()
    expect(await screen.findByText('The plugin gave no answer before the deadline.')).toBeInTheDocument()
  })

  it('stops with an error when the job is gone', async () => {
    const user = setupUser()
    serveJobStates({ http: 404 }).open()
    renderSection()

    await user.click(screen.getByRole('menuitem', { name: 'Rediscover' }))

    expect(await screen.findByRole('alert')).toBeInTheDocument()
    expect(screen.getByRole('menuitem', { name: 'Rediscover again' })).not.toHaveAttribute('aria-disabled', 'true')
  })

  it('keeps the result on screen if the source stops reporting support while a job exists', async () => {
    const user = setupUser()
    server.use(http.get(`/api/devices/${DEVICE}/model-events`, () => HttpResponse.json([modelEvent])))
    serveJobStates({ state: 'applied', modelEventId: EVENT, revalidation: 'done' }).open()
    function Flip() {
      const [supports, setSupports] = useState(true)
      return (
        <>
          <button type="button" onClick={() => setSupports(false)}>flip</button>
          <Harness supportsRedescribe={supports} />
        </>
      )
    }
    render(<Flip />)

    await user.click(screen.getByRole('menuitem', { name: 'Rediscover' }))
    expect(await screen.findByRole('region', { name: 'Model changes' })).toBeInTheDocument()
    await user.click(screen.getByRole('button', { name: 'flip' }))

    expect(screen.getByRole('region', { name: 'Model changes' })).toBeInTheDocument()
    expect(screen.queryByRole('menuitem', { name: /rediscover/i })).not.toBeInTheDocument()
  })

  it('says so when the plugin reported the same model', async () => {
    const user = setupUser()
    serveJobStates({ state: 'running' }, { state: 'unchanged' }).open()
    renderSection()

    await user.click(screen.getByRole('menuitem', { name: 'Rediscover' }))

    expect(await screen.findByText(/same model as before/)).toBeInTheDocument()
    expect(screen.queryByRole('region', { name: 'Model changes' })).not.toBeInTheDocument()
  })

  it('shows why a job failed and lets the operator try again', async () => {
    const user = setupUser()
    serveJobStates({ state: 'running' }, { state: 'failed', reason: 'unreachable' }).open()
    renderSection()

    await user.click(screen.getByRole('menuitem', { name: 'Rediscover' }))

    expect(await screen.findByText('The device could not be reached.')).toBeInTheDocument()
    expect(screen.queryByRole('progressbar')).not.toBeInTheDocument()
    expect(screen.getByRole('menuitem', { name: 'Rediscover again' })).not.toHaveAttribute('aria-disabled', 'true')
  })

  it('shows no result box until a job is asked for, and closes it once the job has ended', async () => {
    const user = setupUser()
    const gets = serveJobStates({ state: 'running' }, { state: 'failed', reason: 'unreachable' })
    renderSection()
    expect(screen.queryByRole('region', { name: 'Rediscover result' })).not.toBeInTheDocument()

    await user.click(screen.getByRole('menuitem', { name: 'Rediscover' }))
    expect(await screen.findByRole('region', { name: 'Rediscover result' })).toBeInTheDocument()
    expect(screen.queryByRole('button', { name: 'Close result' })).not.toBeInTheDocument()
    gets.open()

    await user.click(await screen.findByRole('button', { name: 'Close result' }))
    expect(screen.queryByRole('region', { name: 'Rediscover result' })).not.toBeInTheDocument()
    expect(screen.queryByText('The device could not be reached.')).not.toBeInTheDocument()
    expect(screen.getByRole('menuitem', { name: 'Rediscover' })).not.toHaveAttribute('aria-disabled', 'true')
  })

  it('shows the server’s refusal when the request is not accepted', async () => {
    const user = setupUser()
    server.use(
      http.post(`/api/devices/sources/${SOURCE}/rediscover`, () =>
        HttpResponse.json({ title: 'This source does not support re-discovery', status: 422 }, { status: 422 })),
    )
    renderSection()

    await user.click(screen.getByRole('menuitem', { name: 'Rediscover' }))

    expect(await screen.findByRole('alert')).toHaveTextContent(/does not support re-discovery/)
    expect(screen.getByRole('menuitem', { name: 'Rediscover' })).not.toHaveAttribute('aria-disabled', 'true')
  })
})

describe('PhysicalDeviceDetailPage Rediscover', () => {
  const STANDBY = `/app/devices/sources/${SOURCE}`

    beforeAll(async () => {
      await warmUpRoute({ path: STANDBY }, (wait) => screen.findByRole('heading', { name: 'Kitchen Light Cloud' }, wait))
    })

  it('shows no Rediscover action when the backend does not report support', async () => {
    await renderApp({ path: STANDBY })
    await screen.findByRole('heading', { name: 'Kitchen Light Cloud' })
    expect(screen.queryByRole('menuitem', { name: /rediscover/i })).not.toBeInTheDocument()
  })

  it('offers Rediscover when the backend reports that the source supports it', async () => {
    server.use(
      http.get(`/api/devices/sources/${SOURCE}`, () =>
        HttpResponse.json({ ...physicalDeviceDetailsFixture[SOURCE], supportsRedescribe: true })),
    )
    await renderApp({ path: STANDBY })
    await userEvent.click(await screen.findByRole('button', { name: 'More actions' }))
    expect(await screen.findByRole('menuitem', { name: 'Rediscover' })).not.toHaveAttribute('aria-disabled', 'true')
  })
})
