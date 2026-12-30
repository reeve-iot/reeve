import { useMemo, useState } from 'react'
import Box from '@mui/material/Box'
import Chip from '@mui/material/Chip'
import Collapse from '@mui/material/Collapse'
import Link from '@mui/material/Link'
import Stack from '@mui/material/Stack'
import Typography from '@mui/material/Typography'
import { formatJson } from '../../../lib/format'
import { Timestamp } from '../../../lib/Timestamp'
import type { DeviceCommandLogResponse } from '../../../contracts/generated/devices'
import type { CapabilityAvailability } from '../../../contracts/capabilityAvailability'
import { useAuthStore } from '../../auth/authStore'
import { useDeviceAreaLabels } from '../useDeviceAreaLabels'
import { buildCommandKeyInfo, describeCommand, listsAreas } from './describeCommand'

function commandStatusColor(status: string): 'success' | 'warning' | 'error' | 'info' | 'default' {
  const normalized = status.toLowerCase()
  if (normalized === 'succeeded') return 'success'
  if (normalized === 'failed') return 'error'
  if (normalized === 'pending') return 'warning'
  if (normalized === 'accepted') return 'info'
  return 'default'
}

function PayloadDetail({ payloadJson }: { payloadJson: string }) {
  const [open, setOpen] = useState(false)
  return (
    <Box sx={{ gridColumn: '1 / -1', mt: 0.25 }}>
      <Link component="button" type="button" variant="caption" underline="hover" aria-expanded={open} onClick={() => setOpen((v) => !v)}>
        {open ? 'Hide payload' : 'Show payload'}
      </Link>
      <Collapse in={open} unmountOnExit>
        <Box
          component="pre"
          sx={{ m: 0, mt: 0.5, p: 1, borderRadius: 1, bgcolor: 'surface.inset', fontSize: '0.65rem', whiteSpace: 'pre-wrap', overflowWrap: 'anywhere' }}
        >
          {formatJson(payloadJson)}
        </Box>
      </Collapse>
    </Box>
  )
}

export function RecentCommandsList({
  commands,
  capabilities,
  logicalDeviceId = null,
}: {
  commands: DeviceCommandLogResponse[]
  capabilities?: readonly CapabilityAvailability[] | null
  logicalDeviceId?: string | null
}) {
  const canSeePayload = useAuthStore((state) => state.user?.permissions.includes('devices.manage') ?? false)
  const keyInfo = useMemo(() => buildCommandKeyInfo(capabilities), [capabilities])
  const areaLabels = useDeviceAreaLabels(listsAreas(keyInfo) ? logicalDeviceId : null)
  return (
    <Stack spacing={0.5} sx={{ mt: 0.5 }}>
      {commands.map((command) => (
        <Box
          key={command.id}
          sx={{
            display: 'grid',
            gridTemplateColumns: 'minmax(0, 1fr) auto',
            columnGap: 1,
            alignItems: 'center',
            p: 1,
            borderRadius: 1.5,
            bgcolor: 'surface.inset',
            border: '1px solid',
            borderColor: 'divider',
          }}
        >
          <Typography variant="caption" color="textPrimary" sx={{ fontWeight: 600, overflowWrap: 'anywhere' }}>
            {describeCommand(command, keyInfo, areaLabels)}
          </Typography>
          <Chip
            label={command.status}
            size="small"
            color={commandStatusColor(command.status)}
            sx={{ gridColumn: 2, gridRow: '1 / span 2', flexShrink: 0 }}
          />
          <Typography variant="caption" color="textSecondary" sx={{ fontSize: '0.6rem', overflowWrap: 'anywhere' }}>
            <Timestamp value={command.createdAtUtc} fallback="Not reported" />
            {command.requestedBy ? ` · by ${command.requestedBy}` : ''}
            {command.failureReason ? ` · ${command.failureReason}` : ''}
          </Typography>
          {canSeePayload && command.payloadJson && <PayloadDetail payloadJson={command.payloadJson} />}
        </Box>
      ))}
    </Stack>
  )
}
