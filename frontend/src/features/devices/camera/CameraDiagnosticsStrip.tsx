import Box from '@mui/material/Box'
import Chip from '@mui/material/Chip'
import type { CameraDiagnostics, CameraMediaPhase, CameraTransportKind } from './cameraDiagnostics'

export interface CameraDiagnosticsStripProps {
  diagnostics: Partial<CameraDiagnostics>
}

const TRANSPORTS: Record<CameraTransportKind, string> = {
  webrtc: 'WebRTC',
  fmp4: 'fMP4',
  snapshot: 'Snapshots',
}

const PHASES: Record<CameraMediaPhase, string> = {
  connecting: 'Connecting',
  negotiating: 'Negotiating',
  connected: 'Connected',
  playing: 'Playing',
  failed: 'Failed',
}

const HOPS = new Map([
  ['camera', 'from the camera'],
  ['media-plane', 'from the media plane'],
])

type ChipColor = 'default' | 'success' | 'error' | 'warning'

function phaseColor(phase: CameraMediaPhase): ChipColor {
  if (phase === 'playing') return 'success'
  if (phase === 'failed') return 'error'
  return phase === 'connected' ? 'warning' : 'default'
}

function tracks({ video, audio }: Partial<CameraDiagnostics>): string | null {
  if (!video && !audio) return null
  return `${video ?? 'no video'} · ${audio ?? 'no audio'}`
}

function route({ candidateType, protocol }: Partial<CameraDiagnostics>): string | null {
  if (!candidateType && !protocol) return null
  return [candidateType, protocol].filter(Boolean).join(' · ')
}

export function CameraDiagnosticsStrip({ diagnostics }: CameraDiagnosticsStripProps) {
  const { transport, phase, via } = diagnostics
  const named = tracks(diagnostics)
  const carried = route(diagnostics)
  const chips: { key: string; label: string; color: ChipColor }[] = [
    transport ? { key: 'transport', label: TRANSPORTS[transport], color: 'default' as const } : null,
    phase ? { key: 'phase', label: PHASES[phase], color: phaseColor(phase) } : null,
    via ? { key: 'via', label: HOPS.get(via) ?? via, color: 'default' as const } : null,
    named ? { key: 'codecs', label: named, color: 'default' as const } : null,
    carried ? { key: 'route', label: carried, color: 'default' as const } : null,
  ].filter((chip) => chip !== null)

  if (chips.length === 0) return null

  return (
    <Box data-testid="camera-diagnostics" sx={{ display: 'flex', gap: 0.5, flexWrap: 'wrap' }}>
      {chips.map((chip) => (
        <Chip
          key={chip.key}
          data-testid={`camera-diagnostics-${chip.key}`}
          label={chip.label}
          size="small"
          color={chip.color}
          variant="outlined"
        />
      ))}
    </Box>
  )
}
