import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { screen, waitFor, within } from '@testing-library/react'
import { setupUser } from '../../../test/userEvent'
import { http, HttpResponse } from 'msw'

import { BabyMonitorPage } from '../BabyMonitorPage'
import { useAuthStore } from '../../auth/authStore'
import { queryClient } from '../../../lib/queryClient'
import { queryKeys } from '../../../lib/queryKeys'
import { buildUser, testIds } from '../../../test/fixtures'
import { render, renderWithDataRouter } from '../../../test/render'
import { server } from '../../../test/server'
import { findingEditorRoute } from '../../alerts/findingLinks'
import type { AutomationNotification } from '../../devices/useDeviceRealtimeSync'

const CAMERA = '22222222-2222-4222-8222-222222222222'
const ANNA = '33333333-3333-4333-8333-333333333333'
const GUEST = '55555555-5555-4555-8555-555555555555'
const ME = testIds.adminUser

function signIn(babyMonitor: boolean, extraPermissions: string[] = []) {
  const user = buildUser(['babymonitor.manage', ...extraPermissions], ['Power User'], { matterBridge: false, babyMonitor })
  useAuthStore.setState({ status: 'authenticated', user })
  return user
}

function profileFixture(overrides: Record<string, unknown> = {}) {
  return {
    id: '11111111-1111-4111-8111-111111111111',
    name: "Zosia's room",
    cameraDeviceId: CAMERA,
    cameraName: 'Nursery',
    soundClasses: ['crying'],
    soundSensitivity: 'medium',
    soundOverride: null,
    motionEnabled: true,
    motionMinSeconds: 20,
    quietMinutes: 3,
    reminderMinutes: null,
    members: [],
    version: 1,
    updatedAtUtc: '2026-09-23T20:00:00Z',
    ...overrides,
  }
}

function serveLogicalDevices() {
  const state = { deviceType: null as string | null }
  server.use(
    http.get('/api/logical-devices', ({ request }) => {
      state.deviceType = new URL(request.url).searchParams.get('deviceType')
      return HttpResponse.json({
        items: [
          {
            id: CAMERA,
            deviceType: 'Camera',
            friendlyName: 'Nursery',
            roomId: null,
            failoverPolicy: 'PreferPrimary',
            activeSourceId: null,
            sources: [],
            updatedAtUtc: '2026-09-23T20:00:00Z',
          },
        ],
        totalCount: 1,
        pageIndex: 0,
        pageSize: 500,
        totalPages: 1,
      })
    }),
  )
  return state
}

function serveCameraData() {
  const logicalDevices = serveLogicalDevices()
  server.use(
    http.get('/api/baby-monitor/candidates', ({ request }) => {
      const url = new URL(request.url)
      if (url.searchParams.get('cameraDeviceId') !== CAMERA) {
        return HttpResponse.json({ title: 'Bad Request', status: 400, detail: 'Unknown camera.' }, { status: 400 })
      }
      return HttpResponse.json([
        { userId: ME, displayName: 'Bootstrap Admin', cameraAccess: 'full' },
        { userId: ANNA, displayName: 'Anna', cameraAccess: 'full' },
        { userId: GUEST, displayName: 'Babysitter', cameraAccess: 'none' },
      ])
    }),
    http.get('/api/baby-monitor/sound-classes', () => HttpResponse.json(['crying', 'cough'])),
  )
  return logicalDevices
}

const OLD_CAMERA = '66666666-6666-4666-8666-666666666666'

function cameraFixture(id: string, friendlyName: string, retiredAtUtc: string | null) {
  return {
    id,
    deviceType: 'Camera',
    friendlyName,
    roomId: null,
    failoverPolicy: 'PreferPrimary',
    activeSourceId: null,
    sources: [],
    updatedAtUtc: '2026-09-23T20:00:00Z',
    retiredAtUtc,
  }
}

function serveReplacedCamera() {
  server.use(
    http.get('/api/logical-devices', () => HttpResponse.json({
      items: [cameraFixture(CAMERA, 'Nursery', null), cameraFixture(OLD_CAMERA, 'Old nursery', '2026-10-06T10:00:00Z')],
      totalCount: 2,
      pageIndex: 0,
      pageSize: 500,
      totalPages: 1,
    })),
  )
}

const notificationListeners: Array<() => void> = []

function captureNotifications(): AutomationNotification[] {
  const events: AutomationNotification[] = []
  const listener = (event: Event) => events.push((event as CustomEvent<AutomationNotification>).detail)
  window.addEventListener('reeve:notification', listener)
  notificationListeners.push(() => window.removeEventListener('reeve:notification', listener))
  return events
}

describe('BabyMonitorPage', () => {
  beforeEach(() => {
    server.use(http.get('/api/baby-monitor/profiles/:id/live-sessions', () => HttpResponse.json([])))
  })

  afterEach(() => {
    useAuthStore.setState({ status: 'unknown', user: null })
    queryClient.clear()
    vi.restoreAllMocks()
    while (notificationListeners.length > 0) notificationListeners.pop()?.()
  })

  it('says where to turn the monitor on when the household has it off', async () => {
    signIn(false)

    render(<BabyMonitorPage />)

    expect(await screen.findByText(/turned off/i)).toBeInTheDocument()
  })

  it('opens the editor of the profile a finding links to once the list has loaded', async () => {
    signIn(true)
    const profile = profileFixture()
    server.use(http.get('/api/baby-monitor/profiles', () => HttpResponse.json([profile])))
    serveCameraData()

    renderWithDataRouter(<BabyMonitorPage />, { path: findingEditorRoute({ objectType: 'babymonitor', objectId: profile.id }) })

    expect(await screen.findByRole('dialog', { name: `Edit ${profile.name}` })).toBeInTheDocument()
  })

  it('lists the findings on a profile in its editor, naming the profile as text and linking nothing to itself', async () => {
    signIn(true, ['devices.view'])
    const profile = profileFixture()
    server.use(
      http.get('/api/baby-monitor/profiles', () => HttpResponse.json([profile])),
      http.get('/api/model-findings', ({ request }) => {
        expect(new URL(request.url).searchParams.get('objectType')).toBe('babymonitor')
        return HttpResponse.json([{
          id: '66666666-6666-4666-8666-666666666666', deviceId: '77777777-7777-4777-8777-777777777777', objectType: 'babymonitor',
          objectId: profile.id, reference: 'camera', code: 'device.capability.missing', message: "Capability 'camera.stream' of device 'Nursery cam' is no longer declared.",
          severity: 'Error', modelEventId: null, createdAtUtc: '2026-05-22T10:00:00Z', clearedAtUtc: null, objectName: profile.name,
        }])
      }),
    )
    serveCameraData()

    renderWithDataRouter(<BabyMonitorPage />, { path: findingEditorRoute({ objectType: 'babymonitor', objectId: profile.id }) })

    const dialog = await screen.findByRole('dialog', { name: `Edit ${profile.name}` })
    expect(await within(dialog).findByText(/Nursery cam' is no longer declared/)).toBeInTheDocument()
    expect(within(dialog).getByRole('heading', { name: 'Error · Baby monitor profile' })).toBeInTheDocument()
    expect(within(dialog).queryByRole('link')).not.toBeInTheDocument()
  })

  it('creates a profile with the chosen camera, sounds and members, the creator ticked from the start', async () => {
    const user = setupUser()
    const me = signIn(true)
    let sent: unknown
    server.use(
      http.get('/api/baby-monitor/profiles', () => HttpResponse.json([])),
      http.post('/api/baby-monitor/profiles', async ({ request }) => {
        sent = await request.json()
        return HttpResponse.json(
          profileFixture({ members: [{ userId: me.id, displayName: 'Bootstrap Admin' }, { userId: ANNA, displayName: 'Anna' }] }),
          { status: 201 },
        )
      }),
    )
    const logicalDevices = serveCameraData()

    render(<BabyMonitorPage />)
    await user.click(await screen.findByRole('button', { name: /new profile/i }))
    const dialog = await screen.findByRole('dialog')
    await user.type(within(dialog).getByLabelText(/name/i), "Zosia's room")
    await user.click(within(dialog).getByRole('combobox', { name: /camera/i }))
    await user.click(await screen.findByRole('option', { name: /nursery/i }))

    await vi.waitFor(() => expect(logicalDevices.deviceType).toBe('Camera'))

    expect(await within(dialog).findByRole('checkbox', { name: /bootstrap admin/i })).toBeChecked()

    await user.click(within(dialog).getByRole('checkbox', { name: /anna/i }))
    await user.click(within(dialog).getByRole('button', { name: /save/i }))

    await vi.waitFor(() => expect(sent).toMatchObject({
      name: "Zosia's room",
      cameraDeviceId: CAMERA,
      soundClasses: ['crying'],
      soundSensitivity: 'medium',
      motionEnabled: true,
      memberUserIds: [me.id, ANNA],
    }))
  })

  it('commits a typed sound class through autoSelect when Save is clicked without pressing Enter', async () => {
    const user = setupUser()
    signIn(true)
    let sent: unknown
    server.use(
      http.get('/api/baby-monitor/profiles', () => HttpResponse.json([])),
      http.post('/api/baby-monitor/profiles', async ({ request }) => {
        sent = await request.json()
        return HttpResponse.json(profileFixture(), { status: 201 })
      }),
    )
    serveCameraData()

    render(<BabyMonitorPage />)
    await user.click(await screen.findByRole('button', { name: /new profile/i }))
    const dialog = await screen.findByRole('dialog')
    await user.type(within(dialog).getByLabelText(/name/i), 'Room')
    await user.click(within(dialog).getByRole('combobox', { name: /camera/i }))
    await user.click(await screen.findByRole('option', { name: /nursery/i }))

    const sounds = within(dialog).getByRole('combobox', { name: /react to sounds/i })
    await user.type(sounds, 'cough')
    await user.click(within(dialog).getByRole('button', { name: /save/i }))

    await vi.waitFor(() => expect(sent).toMatchObject({
      soundClasses: expect.arrayContaining(['cough']),
    }))
  })

  it('shows a candidate’s camera access as row text and warns only once they are selected', async () => {
    const user = setupUser()
    signIn(true)
    server.use(http.get('/api/baby-monitor/profiles', () => HttpResponse.json([])))
    serveCameraData()

    render(<BabyMonitorPage />)
    await user.click(await screen.findByRole('button', { name: /new profile/i }))
    const dialog = await screen.findByRole('dialog')
    await user.click(within(dialog).getByRole('combobox', { name: /camera/i }))
    await user.click(await screen.findByRole('option', { name: /nursery/i }))

    expect(await within(dialog).findByText(/cannot see this camera/i)).toBeInTheDocument()
    expect(within(dialog).queryByRole('alert')).not.toBeInTheDocument()

    const babysitter = within(dialog).getByRole('checkbox', { name: /babysitter/i })
    await user.click(babysitter)
    expect(await within(dialog).findByText(/babysitter cannot see this camera, so the monitor will not appear/i))
      .toBeInTheDocument()

    await user.click(babysitter)
    expect(within(dialog).queryByText(/will not appear on their phone/i)).not.toBeInTheDocument()
  })

  it('flags a profile whose camera was removed until a new one is chosen', async () => {
    const user = setupUser()
    signIn(true)
    server.use(
      http.get('/api/baby-monitor/profiles', () =>
        HttpResponse.json([profileFixture({ cameraDeviceId: null, cameraName: null })]),
      ),
    )
    serveCameraData()

    render(<BabyMonitorPage />)
    await user.click(await screen.findByRole('button', { name: /^edit$/i }))
    const dialog = await screen.findByRole('dialog')

    expect(await within(dialog).findByText(/camera was removed/i)).toBeInTheDocument()
    expect(within(dialog).getByRole('button', { name: /save/i })).toBeDisabled()

    await user.click(within(dialog).getByRole('combobox', { name: /camera/i }))
    await user.click(await screen.findByRole('option', { name: /nursery/i }))

    expect(within(dialog).queryByText(/camera was removed/i)).not.toBeInTheDocument()
    expect(within(dialog).getByRole('button', { name: /save/i })).not.toBeDisabled()
  })

  it('warns on a profile whose camera was replaced, and only on that one', async () => {
    signIn(true)
    server.use(
      http.get('/api/baby-monitor/profiles', () => HttpResponse.json([
        profileFixture({ name: 'Replaced', modelFindingCount: 1 }),
        profileFixture({ id: '11111111-1111-4111-8111-111111111112', name: 'Healthy', modelFindingCount: 0 }),
        profileFixture({ id: '11111111-1111-4111-8111-111111111113', name: 'Older server' }),
      ])),
    )

    render(<BabyMonitorPage />)

    expect(await screen.findAllByText(/the camera was replaced/i)).toHaveLength(1)
    const card = screen.getByRole('heading', { name: 'Replaced' }).closest('.MuiCard-root') as HTMLElement
    expect(within(card).getByText(/the camera was replaced/i)).toBeInTheDocument()
  })

  it('does not offer a replaced camera and explains one already chosen, refusing the save until another is picked', async () => {
    const user = setupUser()
    signIn(true)
    server.use(
      http.get('/api/baby-monitor/profiles', () =>
        HttpResponse.json([profileFixture({ cameraDeviceId: OLD_CAMERA, cameraName: 'Old nursery', modelFindingCount: 1 })]),
      ),
    )
    serveCameraData()
    serveReplacedCamera()

    render(<BabyMonitorPage />)
    await user.click(await screen.findByRole('button', { name: /^edit$/i }))
    const dialog = await screen.findByRole('dialog')

    expect(await within(dialog).findByText(/choose another camera to save/i)).toBeInTheDocument()
    expect(within(dialog).getByRole('button', { name: /save/i })).toBeDisabled()

    await user.click(within(dialog).getByRole('combobox', { name: /camera/i }))
    expect(await screen.findByRole('option', { name: /nursery/i })).toBeInTheDocument()
    expect(screen.queryByRole('option', { name: /old nursery/i })).not.toBeInTheDocument()
    await user.click(screen.getByRole('option', { name: /^nursery$/i }))

    expect(within(dialog).queryByText(/choose another camera to save/i)).not.toBeInTheDocument()
    expect(within(dialog).getByRole('button', { name: /save/i })).not.toBeDisabled()
  })

  it('keeps the saved members visible and asks no candidates for a replaced camera', async () => {
    const user = setupUser()
    signIn(true)
    const asked: string[] = []
    server.use(
      http.get('/api/baby-monitor/profiles', () => HttpResponse.json([
        profileFixture({
          cameraDeviceId: OLD_CAMERA,
          cameraName: 'Old nursery',
          modelFindingCount: 1,
          members: [{ userId: ANNA, displayName: 'Anna' }],
        }),
      ])),
    )
    serveCameraData()
    serveReplacedCamera()
    server.use(
      http.get('/api/baby-monitor/candidates', ({ request }) => {
        asked.push(request.url)
        return HttpResponse.json({ title: 'Bad Request', status: 400, detail: 'Camera retired.' }, { status: 400 })
      }),
      http.get('/api/baby-monitor/sound-classes', ({ request }) => {
        asked.push(request.url)
        return HttpResponse.json({ title: 'Bad Request', status: 400, detail: 'Camera retired.' }, { status: 400 })
      }),
    )

    render(<BabyMonitorPage />)
    await user.click(await screen.findByRole('button', { name: /^edit$/i }))
    const dialog = await screen.findByRole('dialog')

    expect(await within(dialog).findByText(/choose another camera to save/i)).toBeInTheDocument()
    expect(await within(dialog).findByRole('checkbox', { name: /anna/i })).toBeChecked()
    expect(asked).toEqual([])
  })

  it('sends the open profile’s version as expectedVersion when editing', async () => {
    const user = setupUser()
    signIn(true)
    let sent: unknown
    server.use(
      http.get('/api/baby-monitor/profiles', () => HttpResponse.json([profileFixture({ version: 4 })])),
      http.put('/api/baby-monitor/profiles/:id', async ({ request }) => {
        sent = await request.json()
        return HttpResponse.json(profileFixture({ version: 5 }))
      }),
    )
    serveCameraData()

    render(<BabyMonitorPage />)
    await user.click(await screen.findByRole('button', { name: /^edit$/i }))
    const dialog = await screen.findByRole('dialog')
    await user.click(within(dialog).getByRole('button', { name: /save/i }))

    await vi.waitFor(() => expect(sent).toMatchObject({ expectedVersion: 4 }))
  })

  it('does not repeat a stale-version conflict: the detail shows once, then a reopened save succeeds', async () => {
    const user = setupUser()
    signIn(true)
    let version = 1
    let putCalls = 0
    const sentVersions: Array<number | undefined> = []
    server.use(
      http.get('/api/baby-monitor/profiles', () => HttpResponse.json([profileFixture({ version })])),
      http.put('/api/baby-monitor/profiles/:id', async ({ request }) => {
        putCalls += 1
        const body = (await request.json()) as { expectedVersion?: number }
        sentVersions.push(body.expectedVersion)
        if (putCalls === 1) {
          version = 2
          return HttpResponse.json(
            { title: 'Conflict', status: 409, detail: 'This profile changed since you opened it.' },
            { status: 409 },
          )
        }
        version += 1
        return HttpResponse.json(profileFixture({ version }))
      }),
    )
    serveCameraData()
    const events = captureNotifications()

    render(<BabyMonitorPage />)
    await user.click(await screen.findByRole('button', { name: /^edit$/i }))
    let dialog = await screen.findByRole('dialog')
    await user.click(within(dialog).getByRole('button', { name: /save/i }))

    expect(await within(dialog).findByText(/this profile changed since you opened it/i)).toBeInTheDocument()
    expect(events).toHaveLength(0)
    await vi.waitFor(() => {
      const cached = queryClient.getQueryData<Array<{ version: number }>>(queryKeys.babyMonitorProfiles)
      expect(cached?.[0]?.version).toBe(2)
    })

    await user.click(within(dialog).getByRole('button', { name: /cancel/i }))
    await waitFor(() => expect(screen.queryByRole('dialog')).not.toBeInTheDocument())

    await user.click(await screen.findByRole('button', { name: /^edit$/i }))
    dialog = await screen.findByRole('dialog')
    await user.click(within(dialog).getByRole('button', { name: /save/i }))

    await vi.waitFor(() => expect(sentVersions).toEqual([1, 2]))
    await waitFor(() => expect(screen.queryByRole('dialog')).not.toBeInTheDocument())
    expect(events).toHaveLength(0)
  })

  it('deletes only after the confirmation dialog is accepted', async () => {
    const user = setupUser()
    signIn(true)
    let deleteCalls = 0
    server.use(
      http.get('/api/baby-monitor/profiles', () => HttpResponse.json([profileFixture()])),
      http.delete('/api/baby-monitor/profiles/:id', () => {
        deleteCalls += 1
        return new HttpResponse(null, { status: 204 })
      }),
    )

    render(<BabyMonitorPage />)

    await user.click(await screen.findByRole('button', { name: /delete/i }))
    const declined = await screen.findByRole('dialog')
    await user.click(within(declined).getByRole('button', { name: /cancel/i }))
    await waitFor(() => expect(screen.queryByRole('dialog')).not.toBeInTheDocument())
    expect(deleteCalls).toBe(0)

    await user.click(await screen.findByRole('button', { name: /delete/i }))
    const confirmed = await screen.findByRole('dialog')
    await user.click(within(confirmed).getByRole('button', { name: /delete/i }))

    await vi.waitFor(() => expect(deleteCalls).toBe(1))
  })

  it('refreshes the list after a successful delete', async () => {
    const user = setupUser()
    signIn(true)
    let deleted = false
    server.use(
      http.get('/api/baby-monitor/profiles', () => HttpResponse.json(deleted ? [] : [profileFixture()])),
      http.delete('/api/baby-monitor/profiles/:id', () => {
        deleted = true
        return new HttpResponse(null, { status: 204 })
      }),
    )

    render(<BabyMonitorPage />)
    expect(await screen.findByText("Zosia's room")).toBeInTheDocument()

    await user.click(screen.getByRole('button', { name: /delete/i }))
    const confirmed = await screen.findByRole('dialog')
    await user.click(within(confirmed).getByRole('button', { name: /delete/i }))

    await waitFor(() => expect(screen.queryByText("Zosia's room")).not.toBeInTheDocument())
    expect(await screen.findByText(/no profiles yet/i)).toBeInTheDocument()
  })

  it('shows a delete failure inline, not as a snackbar, and leaves the profile listed', async () => {
    const user = setupUser()
    signIn(true)
    server.use(
      http.get('/api/baby-monitor/profiles', () => HttpResponse.json([profileFixture()])),
      http.delete('/api/baby-monitor/profiles/:id', () =>
        HttpResponse.json(
          { title: 'Server error', status: 500, detail: 'Could not delete the profile right now.' },
          { status: 500 },
        ),
      ),
    )
    const events = captureNotifications()

    render(<BabyMonitorPage />)
    await user.click(await screen.findByRole('button', { name: /delete/i }))
    const confirmed = await screen.findByRole('dialog')
    await user.click(within(confirmed).getByRole('button', { name: /delete/i }))

    expect(await screen.findByText(/could not delete the profile right now/i)).toBeInTheDocument()
    expect(events).toHaveLength(0)
    expect(screen.getByText("Zosia's room")).toBeInTheDocument()
  })

  it('shows that the baby monitor was turned off elsewhere and re-reads /me when the list fails with baby-monitor-disabled', async () => {
    signIn(true)
    let meCalls = 0
    server.use(
      http.get('/api/baby-monitor/profiles', () =>
        HttpResponse.json(
          { title: 'Conflict', status: 409, errorCode: 'baby-monitor-disabled', detail: 'The baby monitor is disabled.' },
          { status: 409 },
        ),
      ),
      http.get('/api/auth/me', async () => {
        meCalls += 1
        const flags = { babyMonitor: false }
        return HttpResponse.json(buildUser(['babymonitor.manage'], ['Power User'], { matterBridge: false, ...flags }))
      }),
    )

    render(<BabyMonitorPage />)

    expect(await screen.findByText(/was turned off for this home/i)).toBeInTheDocument()
    expect(meCalls).toBe(1)
  })

  describe('Watching now', () => {
    function serveProfile() {
      server.use(http.get('/api/baby-monitor/profiles', () => HttpResponse.json([profileFixture()])))
    }

    it('lists who is watching a profile and tags the phone', async () => {
      signIn(true)
      serveProfile()
      server.use(
        http.get('/api/baby-monitor/profiles/:id/live-sessions', () =>
          HttpResponse.json([{ sessionId: '77777777-7777-4777-8777-777777777777', userId: ANNA, userDisplayName: 'Anna', deviceTag: '3f2a' }]),
        ),
      )

      render(<BabyMonitorPage />)

      const list = await screen.findByRole('list', { name: 'Watching now' })
      expect(within(list).getByRole('listitem')).toHaveTextContent('Anna · phone …3f2a')
    })

    it('polls again after the interval and stops once the page is gone', async () => {
      signIn(true)
      serveProfile()
      let reads = 0
      server.use(
        http.get('/api/baby-monitor/profiles/:id/live-sessions', () => {
          reads += 1
          return HttpResponse.json([])
        }),
      )
      vi.useFakeTimers({ shouldAdvanceTime: true })
      try {
        const view = render(<BabyMonitorPage />)
        await waitFor(() => expect(reads).toBe(1))

        await vi.advanceTimersByTimeAsync(15_000)
        await waitFor(() => expect(reads).toBe(2))

        view.unmount()
        await vi.advanceTimersByTimeAsync(45_000)
        expect(reads).toBe(2)
      } finally {
        vi.useRealTimers()
      }
    })

    it('shows a loading line under the heading until the sessions arrive', async () => {
      signIn(true)
      serveProfile()
      let release: () => void = () => {}
      const held = new Promise<void>((resolve) => { release = resolve })
      server.use(
        http.get('/api/baby-monitor/profiles/:id/live-sessions', async () => {
          await held
          return HttpResponse.json([])
        }),
      )

      render(<BabyMonitorPage />)

      expect(await screen.findByRole('status', { name: 'Loading live sessions' })).toBeInTheDocument()
      release()
      expect(await screen.findByText('Nobody is watching')).toBeInTheDocument()
      expect(screen.queryByRole('status', { name: 'Loading live sessions' })).not.toBeInTheDocument()
    })

    it('says nobody is watching when no session is live', async () => {
      signIn(true)
      serveProfile()

      render(<BabyMonitorPage />)

      expect(await screen.findByText('Nobody is watching')).toBeInTheDocument()
    })

    it('says live sessions are unavailable on a 503 and keeps the profile listed', async () => {
      signIn(true)
      serveProfile()
      server.use(
        http.get('/api/baby-monitor/profiles/:id/live-sessions', () =>
          HttpResponse.json(
            { title: 'Service Unavailable', status: 503, errorCode: 'baby-monitor-unavailable', detail: 'down' },
            { status: 503 },
          ),
        ),
      )

      render(<BabyMonitorPage />)

      expect(await screen.findByText('Live sessions unavailable')).toBeInTheDocument()
      expect(screen.getByText("Zosia's room")).toBeInTheDocument()
    })

    it('shows a plain error, not the outage message, when the read is refused', async () => {
      signIn(true)
      serveProfile()
      server.use(
        http.get('/api/baby-monitor/profiles/:id/live-sessions', () =>
          HttpResponse.json({ title: 'Forbidden', status: 403 }, { status: 403 }),
        ),
      )

      render(<BabyMonitorPage />)

      expect(await screen.findByText('Could not load the live sessions')).toBeInTheDocument()
      expect(screen.queryByText('Live sessions unavailable')).not.toBeInTheDocument()
    })
  })
})
