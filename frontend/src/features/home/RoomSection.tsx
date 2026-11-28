import Box from '@mui/material/Box'
import Button from '@mui/material/Button'
import Typography from '@mui/material/Typography'
import { memo, useCallback, useId, useState } from 'react'

import type { TypedDeviceSummary } from '../../contracts/typedDeviceContracts'
import { DeviceTile } from './DeviceTile'

const REVEAL_LABEL = 'Show all'

const REVEAL_LABEL_ONE = 'Show 1 device'

function revealLabel(count: number): string {
  return count === 1 ? REVEAL_LABEL_ONE : `${REVEAL_LABEL} (${String(count)})`
}

export interface RoomSectionProps {
  title: string
  headingId?: string
  devices: TypedDeviceSummary[]
  onOpenDevice: (device: TypedDeviceSummary, sectionHeadingId: string) => void
  initialVisibleCount?: number
}

export const RoomSection = memo(function RoomSection({
  title,
  headingId: providedHeadingId,
  devices,
  onOpenDevice,
  initialVisibleCount,
}: RoomSectionProps) {
  const generatedHeadingId = useId()
  const headingId = providedHeadingId ?? generatedHeadingId
  const [revealed, setRevealed] = useState(false)
  const reveal = useCallback(() => {
    setRevealed(true)
  }, [])
  const openDevice = useCallback(
    (device: TypedDeviceSummary) => {
      onOpenDevice(device, headingId)
    },
    [onOpenDevice, headingId],
  )

  const isCapped =
    !revealed && initialVisibleCount !== undefined && devices.length > initialVisibleCount
  const visibleDevices = isCapped ? devices.slice(0, initialVisibleCount) : devices

  return (
    <Box component="section" aria-labelledby={headingId} sx={{ mb: 4 }}>
      <Typography
        id={headingId}
        component="h2"
        variant="h6"
        sx={{ fontWeight: 700, mb: 1.5, fontSize: '1.25rem' }}
      >
        {title}
      </Typography>

      <Box
        sx={{
          display: 'grid',
          gap: 1.5,
          gridTemplateColumns: 'repeat(auto-fill, minmax(13rem, 1fr))',
        }}
      >
        {visibleDevices.map((device) => (
          <DeviceTile key={device.id} device={device} onOpen={openDevice} />
        ))}
      </Box>

      {isCapped && (
        <Button
          variant="text"
          size="small"
          onClick={reveal}
          sx={{ mt: 1 }}
          data-testid="basic-room-reveal"
          aria-describedby={headingId}
        >
          {revealLabel(devices.length)}
        </Button>
      )}
    </Box>
  )
})
