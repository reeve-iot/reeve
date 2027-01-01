import { describe, it, expect, vi, beforeEach } from 'vitest'
import { screen, waitFor } from '@testing-library/react'
import { setupUser } from '../../../test/userEvent'
import { render } from '../../../test/render'
import { queryClient } from '../../../lib/queryClient'
import { apiClient } from '../../../lib/api'
import { WidgetConfigDialog } from './WidgetConfigDialog'
import type { CameraWidget } from '../types'

const CAMERA_ID = '3f2a1b4c-5d6e-4f70-8a91-b2c3d4e5f607'

const cameraWidget: CameraWidget = {
  id: 'w1',
  type: 'camera',
  label: 'Cameras',
  cameras: [
    {
      id: 'c1',
      label: 'Camera 1',
      url: 'https://camera.local/snapshot.jpg',
      streamType: 'snapshot',
      refreshIntervalSeconds: 30,
    },
  ],
}

const devices = [
  { id: CAMERA_ID, deviceType: 'Camera', friendlyName: 'C922', availability: 'Online' },
  {
    id: '9a8b7c6d-5e4f-4a3b-9c8d-7e6f5a4b3c2d',
    deviceType: 'Light',
    friendlyName: 'Kitchen light',
    availability: 'Online',
  },
]

beforeEach(() => {
  queryClient.clear()
  vi.restoreAllMocks()
  vi.spyOn(apiClient.devices, 'getTypedDevices').mockResolvedValue(devices as never)
})

async function openSourceMenu(user: ReturnType<typeof setupUser>) {
  render(<WidgetConfigDialog open widget={cameraWidget} onClose={vi.fn()} onSave={vi.fn()} />)
  await user.click(await screen.findByLabelText('Source'))
}

describe('WidgetConfigDialog — camera widget', () => {
  it('offers the Reeve cameras and not the rest of the house', async () => {
    const user = setupUser()
    await openSourceMenu(user)
    await user.click(screen.getByRole('option', { name: 'Camera device' }))

    await user.click(await screen.findByLabelText('Camera device'))

    await waitFor(() => {
      expect(screen.getByRole('option', { name: /C922/ })).toBeInTheDocument()
    })
    expect(screen.queryByRole('option', { name: /Kitchen light/ })).not.toBeInTheDocument()
  })

  it('stops asking for a URL once the picture comes from a device', async () => {
    const user = setupUser()
    await openSourceMenu(user)

    expect(screen.getByLabelText('URL')).toBeInTheDocument()

    await user.click(screen.getByRole('option', { name: 'Camera device' }))

    await waitFor(() => {
      expect(screen.queryByLabelText('URL')).not.toBeInTheDocument()
    })
    expect(screen.queryByLabelText(/Refresh interval/)).not.toBeInTheDocument()
    expect(screen.queryByLabelText(/Stream type/)).not.toBeInTheDocument()
  })

  it('saves the chosen device on the entry', async () => {
    const onSave = vi.fn()
    const user = setupUser()
    render(<WidgetConfigDialog open widget={cameraWidget} onClose={vi.fn()} onSave={onSave} />)

    await user.click(await screen.findByLabelText('Source'))
    await user.click(screen.getByRole('option', { name: 'Camera device' }))
    await user.click(await screen.findByLabelText('Camera device'))
    await user.click(await screen.findByRole('option', { name: /C922/ }))
    await user.click(screen.getByRole('button', { name: /save/i }))

    expect(onSave).toHaveBeenCalledTimes(1)
    const saved = onSave.mock.calls[0][0] as CameraWidget
    expect(saved.cameras?.[0]).toMatchObject({ source: 'device', deviceId: CAMERA_ID })
  })
})
