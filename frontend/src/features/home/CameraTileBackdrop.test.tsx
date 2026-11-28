import { render, screen } from '@testing-library/react'
import { afterEach, describe, expect, it, vi } from 'vitest'
import * as media from '../devices/camera/useCameraMedia'
import { CameraTileBackdrop } from './CameraTileBackdrop'

afterEach(() => {
  vi.restoreAllMocks()
})

describe('CameraTileBackdrop', () => {
  it('asks the camera for nothing: no media subscription and no picture request', () => {
    const subscription = vi.spyOn(media, 'useCameraMedia')
    const { container } = render(<CameraTileBackdrop hiddenReason={null} />)

    expect(subscription).not.toHaveBeenCalled()
    expect(container.querySelector('img, video')).toBeNull()
  })

  it('invites a tap when the picture is simply not started', () => {
    render(<CameraTileBackdrop hiddenReason={null} />)

    expect(screen.getByText('Tap to open')).toBeInTheDocument()
  })

  it('says why the camera cannot be opened when there is a reason', () => {
    render(<CameraTileBackdrop hiddenReason="Offline" />)

    expect(screen.getByText('Offline')).toBeInTheDocument()
    expect(screen.queryByText('Tap to open')).not.toBeInTheDocument()
  })

})
