import Box from '@mui/material/Box'
import Button from '@mui/material/Button'
import Chip from '@mui/material/Chip'
import Paper from '@mui/material/Paper'
import Stack from '@mui/material/Stack'
import Typography from '@mui/material/Typography'
import type { DiscoveryCandidateResponse } from '../../../contracts/generated/plugins'
import { Timestamp } from '../../../lib/Timestamp'
import { CAPABILITY_SWITCHED_OFF_TITLE } from '../../../components/CapabilitySwitchedOffNotice'
import { useIsCapabilityOn } from '../../auth/authStore'

interface DiscoveredCandidateCardProps {
  candidate: DiscoveryCandidateResponse
  onDismiss: (id: string) => void
  isDismissing: boolean
  onConfigureWithPlugin?: (pluginTypeId: string, prefillConfig: Record<string, string> | null | undefined) => void
}

function parseMetadata(metadataJson: string): Record<string, unknown> {
  try {
    return JSON.parse(metadataJson) as Record<string, unknown>
  } catch {
    return {}
  }
}

function formatFieldValue(value: unknown): string {
  if (value === null || value === undefined) return ''
  if (Array.isArray(value)) return value.join(', ')
  if (typeof value === 'string' || typeof value === 'number' || typeof value === 'boolean' || typeof value === 'bigint') {
    return String(value)
  }
  return JSON.stringify(value) ?? ''
}

export function DiscoveredCandidateCard({ candidate, onDismiss, isDismissing, onConfigureWithPlugin }: DiscoveredCandidateCardProps) {
  const pluginInstallOn = useIsCapabilityOn('pluginInstall')
  const metadata = parseMetadata(candidate.metadataJson)

  const displayedMetadataKeys = [
    'host', 'port', 'addresses', 'instanceName', 'serviceType',
    'address', 'st', 'server', 'location',
    'vendor', 'product', 'serial', 'manufacturer', 'productName', 'devPath',
    'rssi', 'name', 'manufacturerData', 'serviceUUIDs',
    'vendorClassIdentifier', 'hostname', 'parameterRequestList', 'messageType',
    'mac', 'ip', 'connectionType', 'oui',
  ]

  return (
    <Paper
      variant="outlined"
      role="group"
      aria-label={`Discovered device: ${candidate.identifier}`}
      data-testid="discovered-candidate-card"
      sx={{ p: 2, borderRadius: 1.5 }}
    >
      <Stack spacing={1.5}>
        <Box sx={{ display: 'flex', alignItems: 'flex-start', justifyContent: 'space-between', gap: 1 }}>
          <Box sx={{ minWidth: 0, flex: 1 }}>
            <Typography
              variant="subtitle2"
              sx={{ fontWeight: 600, wordBreak: 'break-all' }}
            >
              {candidate.identifier}
            </Typography>
            <Typography variant="caption" color="textSecondary">
              Type: {candidate.type}
            </Typography>
          </Box>
          <Stack direction="row" spacing={0.5} sx={{ flexShrink: 0 }}>
            <Chip label={candidate.type} size="small" variant="outlined" />
            {candidate.suggestedPluginTypeId ? (
              <Chip
                label={candidate.suggestedPluginTypeId}
                size="small"
                color="primary"
                variant="outlined"
                title="Suggested plugin type"
              />
            ) : null}
          </Stack>
        </Box>

        <Stack direction="row" spacing={3} sx={{ flexWrap: 'wrap' }}>
          {displayedMetadataKeys.map((key) =>
            metadata[key] !== undefined && metadata[key] !== null && metadata[key] !== '' ? (
              <Box key={key}>
                <Typography variant="caption" color="textSecondary" sx={{ display: 'block' }}>
                  {key}
                </Typography>
                <Typography variant="body2" sx={{ wordBreak: 'break-all' }}>
                  {formatFieldValue(metadata[key])}
                </Typography>
              </Box>
            ) : null,
          )}
        </Stack>

        <Stack direction="row" spacing={3} sx={{ flexWrap: 'wrap' }}>
          {candidate.lastSeenUtc ? (
            <Box>
              <Typography variant="caption" color="textSecondary" sx={{ display: 'block' }}>
                Last seen
              </Typography>
              <Typography variant="body2"><Timestamp value={candidate.lastSeenUtc} /></Typography>
            </Box>
          ) : null}
          {candidate.expiresAtUtc ? (
            <Box>
              <Typography variant="caption" color="textSecondary" sx={{ display: 'block' }}>
                Expires
              </Typography>
              <Typography variant="body2"><Timestamp value={candidate.expiresAtUtc} variant="absolute" /></Typography>
            </Box>
          ) : null}
        </Stack>

        <Stack direction="row" spacing={1} sx={{ flexWrap: 'wrap' }}>
          {candidate.suggestedPluginTypeId && onConfigureWithPlugin ? (
            <Button
              variant="contained"
              size="small"
              disabled={!pluginInstallOn}
              title={pluginInstallOn ? undefined : CAPABILITY_SWITCHED_OFF_TITLE}
              onClick={() => onConfigureWithPlugin(candidate.suggestedPluginTypeId!, candidate.prefillConfig ?? null)}
              aria-label={`Configure with ${candidate.suggestedPluginTypeId}`}
            >
              Configure with {candidate.suggestedPluginTypeId}
            </Button>
          ) : null}
          <Button
            variant="outlined"
            size="small"
            color="inherit"
            onClick={() => onDismiss(candidate.id)}
            disabled={isDismissing}
            aria-label={`Dismiss ${candidate.identifier}`}
          >
            Dismiss
          </Button>
        </Stack>
      </Stack>
    </Paper>
  )
}
