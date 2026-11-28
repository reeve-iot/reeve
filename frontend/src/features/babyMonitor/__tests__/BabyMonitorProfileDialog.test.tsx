import { describe, expect, it, vi } from 'vitest'
import { screen, within } from '@testing-library/react'
import { setupUser } from '../../../test/userEvent'
import { http, HttpResponse } from 'msw'

import { BabyMonitorProfileDialog } from '../BabyMonitorProfileDialog'
import { emptyForm, type BabyMonitorFormState } from '../babyMonitorForm'
import { render } from '../../../test/render'
import { server } from '../../../test/server'

const CAMERA = '22222222-2222-4222-8222-222222222222'
const CREATOR = '44444444-4444-4444-8444-444444444444'

function serveDialogDeps(options: { cameras?: boolean } = {}) {
  const { cameras = true } = options
  const state = { deviceType: null as string | null }
  server.use(
    http.get('/api/logical-devices', ({ request }) => {
      state.deviceType = new URL(request.url).searchParams.get('deviceType')
      return HttpResponse.json({
        items: cameras
          ? [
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
            ]
          : [],
        totalCount: cameras ? 1 : 0,
        pageIndex: 0,
        pageSize: 500,
        totalPages: cameras ? 1 : 0,
      })
    }),
    http.get('/api/baby-monitor/candidates', () => HttpResponse.json([])),
    http.get('/api/baby-monitor/sound-classes', () => HttpResponse.json([])),
  )
  return state
}

function renderDialog(overrides: {
  initial?: BabyMonitorFormState
  saving?: boolean
  error?: string | null
} = {}) {
  const onSave = vi.fn()
  const onCancel = vi.fn()
  render(
    <BabyMonitorProfileDialog
      title="New baby monitor profile"
      initial={overrides.initial ?? emptyForm(CREATOR)}
      knownMembers={[]}
      saving={overrides.saving ?? false}
      error={overrides.error ?? null}
      onCancel={onCancel}
      onSave={onSave}
    />,
  )
  return { onSave, onCancel }
}

function formWithCamera(): BabyMonitorFormState {
  return { ...emptyForm(CREATOR), name: 'Nursery room', cameraDeviceId: CAMERA }
}

describe('BabyMonitorProfileDialog', () => {
  it('disables Save and shows plain copy, not the raw schema message, when "Episode ends after quiet" is cleared', async () => {
    const user = setupUser()
    const logicalDevices = serveDialogDeps()
    const { onSave } = renderDialog({ initial: formWithCamera() })

    const dialog = await screen.findByRole('dialog')
    expect(within(dialog).getByRole('button', { name: /save/i })).not.toBeDisabled()
    await vi.waitFor(() => expect(logicalDevices.deviceType).toBe('Camera'))

    await user.clear(within(dialog).getByLabelText(/episode ends after quiet/i))

    expect(await within(dialog).findByText(/enter a whole number/i)).toBeInTheDocument()
    expect(within(dialog).queryByText(/expected number/i)).not.toBeInTheDocument()
    expect(within(dialog).getByRole('button', { name: /save/i })).toBeDisabled()
    expect(onSave).not.toHaveBeenCalled()
  })

  it('shows plain copy for an out-of-range value too, using the field’s own bounds', async () => {
    const user = setupUser()
    serveDialogDeps()
    renderDialog({ initial: formWithCamera() })

    const dialog = await screen.findByRole('dialog')
    const quiet = within(dialog).getByLabelText(/episode ends after quiet/i)
    await user.clear(quiet)
    await user.type(quiet, '999')

    expect(await within(dialog).findByText(/between 1 and 60/i)).toBeInTheDocument()
    expect(within(dialog).getByRole('button', { name: /save/i })).toBeDisabled()
  })

  it('flags an over-length sound class on the field itself and disables Save', async () => {
    const user = setupUser()
    serveDialogDeps()
    renderDialog({ initial: formWithCamera() })

    const dialog = await screen.findByRole('dialog')
    expect(within(dialog).getByRole('button', { name: /save/i })).not.toBeDisabled()

    const sounds = within(dialog).getByRole('combobox', { name: /react to sounds/i })
    await user.type(sounds, 'x'.repeat(65))
    await user.keyboard('{Enter}')

    expect(await within(dialog).findByText(/each sound must be at most 64 characters/i)).toBeInTheDocument()
    expect(within(dialog).getByRole('button', { name: /save/i })).toBeDisabled()
  })

  it('shows "Loading cameras…" while the list is pending, never the missing-camera fallback', async () => {
    let resolveDevices: (() => void) | undefined
    server.use(
      http.get('/api/logical-devices', () =>
        new Promise((resolve) => {
          resolveDevices = () =>
            resolve(
              HttpResponse.json({
                items: [],
                totalCount: 0,
                pageIndex: 0,
                pageSize: 500,
                totalPages: 0,
              }),
            )
        }),
      ),
      http.get('/api/baby-monitor/candidates', () => HttpResponse.json([])),
      http.get('/api/baby-monitor/sound-classes', () => HttpResponse.json([])),
    )
    renderDialog({ initial: formWithCamera() })

    const dialog = await screen.findByRole('dialog')
    expect(await within(dialog).findByText(/loading cameras/i)).toBeInTheDocument()
    expect(within(dialog).queryByText(/current camera \(not visible to you\)/i)).not.toBeInTheDocument()

    resolveDevices?.()
    expect(await within(dialog).findByText(/current camera \(not visible to you\)/i)).toBeInTheDocument()
  })

  it('shows the devices query failure inline instead of a silently empty camera list', async () => {
    server.use(
      http.get('/api/logical-devices', () =>
        HttpResponse.json({ title: 'Server error', status: 500, detail: 'Could not load cameras from the plugin host.' }, { status: 500 }),
      ),
      http.get('/api/baby-monitor/candidates', () => HttpResponse.json([])),
      http.get('/api/baby-monitor/sound-classes', () => HttpResponse.json([])),
    )
    renderDialog({ initial: { ...emptyForm(CREATOR), name: 'Nursery room' } })

    const dialog = await screen.findByRole('dialog')
    expect(await within(dialog).findByText(/could not load cameras from the plugin host/i)).toBeInTheDocument()
  })

  it('resets an invalid motion duration to the default when motion is turned off, rather than leaving Save blocked for an invisible reason', async () => {
    const user = setupUser()
    serveDialogDeps()
    renderDialog({ initial: formWithCamera() })

    const dialog = await screen.findByRole('dialog')
    await user.clear(within(dialog).getByLabelText(/motion lasting at least/i))
    expect(within(dialog).getByRole('button', { name: /save/i })).toBeDisabled()

    const motionSwitch = within(dialog).getByRole('switch', { name: /react to sustained motion/i })
    await user.click(motionSwitch)
    expect(within(dialog).getByRole('button', { name: /save/i })).not.toBeDisabled()

    await user.click(motionSwitch)
    expect(within(dialog).getByLabelText(/motion lasting at least/i)).toHaveValue(25)
  })

  it('keeps a chosen camera the manager can no longer see as a disabled, visible option', async () => {
    serveDialogDeps({ cameras: false })
    renderDialog({ initial: formWithCamera() })

    const dialog = await screen.findByRole('dialog')
    expect(await within(dialog).findByText(/current camera \(not visible to you\)/i)).toBeInTheDocument()
    expect(await within(dialog).findByText(/no cameras you can view/i)).toBeInTheDocument()
  })

  it('shows the candidates query failure inline instead of silently listing nobody', async () => {
    server.use(
      http.get('/api/logical-devices', () =>
        HttpResponse.json({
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
        }),
      ),
      http.get('/api/baby-monitor/candidates', () =>
        HttpResponse.json({ title: 'Server error', status: 500, detail: 'Could not check camera access.' }, { status: 500 }),
      ),
      http.get('/api/baby-monitor/sound-classes', () => HttpResponse.json([])),
    )
    renderDialog({ initial: formWithCamera() })

    const dialog = await screen.findByRole('dialog')
    expect(await within(dialog).findByText(/could not check camera access/i)).toBeInTheDocument()
  })

  it('ignores Escape while a save is in flight, so a pending mutation is never orphaned', async () => {
    const user = setupUser()
    serveDialogDeps()
    const { onCancel } = renderDialog({ initial: formWithCamera(), saving: true })

    await screen.findByRole('dialog')
    await user.keyboard('{Escape}')

    expect(onCancel).not.toHaveBeenCalled()
  })
})
