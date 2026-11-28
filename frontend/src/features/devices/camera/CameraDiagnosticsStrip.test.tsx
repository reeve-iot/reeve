import { render, screen } from '@testing-library/react'
import { describe, expect, it } from 'vitest'

import { CameraDiagnosticsStrip } from './CameraDiagnosticsStrip'

const chip = (key: string) => screen.queryByTestId(`camera-diagnostics-${key}`)

describe('CameraDiagnosticsStrip', () => {
  it('shows nothing at all until something has been measured', () => {
    render(<CameraDiagnosticsStrip diagnostics={{}} />)

    expect(screen.queryByTestId('camera-diagnostics')).toBeNull()
  })

  it('names the rung, the phase and the hop that answered', () => {
    render(<CameraDiagnosticsStrip diagnostics={{ transport: 'webrtc', phase: 'playing', via: 'media-plane' }} />)

    expect(chip('transport')).toHaveTextContent('WebRTC')
    expect(chip('phase')).toHaveTextContent('Playing')
    expect(chip('via')).toHaveTextContent('from the media plane')
  })

  it('names the camera itself when the camera answered', () => {
    render(<CameraDiagnosticsStrip diagnostics={{ via: 'camera' }} />)

    expect(chip('via')).toHaveTextContent('from the camera')
    expect(chip('via')).not.toHaveTextContent('plane')
  })

  it('colours the phase by what it means', () => {
    const { rerender } = render(<CameraDiagnosticsStrip diagnostics={{ phase: 'connected' }} />)
    expect(chip('phase')).toHaveClass('MuiChip-colorWarning')

    rerender(<CameraDiagnosticsStrip diagnostics={{ phase: 'playing' }} />)
    expect(chip('phase')).toHaveClass('MuiChip-colorSuccess')

    rerender(<CameraDiagnosticsStrip diagnostics={{ phase: 'failed' }} />)
    expect(chip('phase')).toHaveClass('MuiChip-colorError')

    rerender(<CameraDiagnosticsStrip diagnostics={{ phase: 'negotiating' }} />)
    expect(chip('phase')).toHaveClass('MuiChip-colorDefault')
  })

  it('says out loud that a track is missing', () => {
    render(<CameraDiagnosticsStrip diagnostics={{ transport: 'webrtc', video: 'H264', audio: null }} />)

    expect(chip('codecs')).toHaveTextContent('H264 · no audio')
  })

  it('names the path the media is on', () => {
    render(<CameraDiagnosticsStrip diagnostics={{ candidateType: 'srflx', protocol: 'udp' }} />)

    expect(chip('route')).toHaveTextContent('srflx · udp')
  })

  it('leaves out the chips nothing has measured yet', () => {
    render(<CameraDiagnosticsStrip diagnostics={{ transport: 'snapshot' }} />)

    expect(chip('transport')).toHaveTextContent('Snapshots')
    expect(chip('via')).toBeNull()
    expect(chip('codecs')).toBeNull()
    expect(chip('route')).toBeNull()
  })

  it('shows a hop it has no wording for as the backend named it', () => {
    render(<CameraDiagnosticsStrip diagnostics={{ via: 'something-new' }} />)

    expect(chip('via')).toHaveTextContent('something-new')
  })
})
