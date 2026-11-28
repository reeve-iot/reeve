import Box from '@mui/material/Box'
import Divider from '@mui/material/Divider'
import Stack from '@mui/material/Stack'
import Typography from '@mui/material/Typography'
import { isDiagnosticCapability } from '../capabilityRole'
import {
  buildCapabilityModel,
  formatCapabilityValue,
  type CanonicalCapabilitySource,
  type CapabilityModelEntry,
} from './capabilityRendering'
import { DiagnosticsBlock } from '../components/DiagnosticsSection'

function diagnosticCapabilities(device: CanonicalCapabilitySource): CapabilityModelEntry[] {
  return [...(buildCapabilityModel(device)?.values() ?? [])].filter((entry) => isDiagnosticCapability(entry.key))
}

export function DiagnosticCapabilitiesBlock({ device }: { device: CanonicalCapabilitySource }) {
  const entries = diagnosticCapabilities(device)
  if (entries.length === 0) return null
  return (
    <DiagnosticsBlock id="diagnostic-capabilities" title="Diagnostic readings" count={entries.length}>
      <Stack divider={<Divider />} data-testid="diagnostic-capabilities">
        {entries.map((entry) => (
          <Box key={entry.key} sx={{ display: 'flex', justifyContent: 'space-between', gap: 2, py: 0.75 }}>
            <Typography variant="caption" color="textSecondary">{entry.label || entry.key}</Typography>
            <Typography variant="caption" sx={{ fontWeight: 600 }} data-testid={`diagnostic-${entry.key}`}>
              {formatCapabilityValue(entry)}
            </Typography>
          </Box>
        ))}
      </Stack>
    </DiagnosticsBlock>
  )
}
