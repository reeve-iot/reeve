import type { ReactNode } from 'react'
import Alert from '@mui/material/Alert'
import Box from '@mui/material/Box'
import Card from '@mui/material/Card'
import CardContent from '@mui/material/CardContent'
import Chip from '@mui/material/Chip'
import Divider from '@mui/material/Divider'
import Stack from '@mui/material/Stack'
import Typography from '@mui/material/Typography'
import { PageHeader } from '../../../components/PageHeader'
import { getHealthTone } from '../../ui/statusTone'
import { formatIntegrationHealth, formatIntegrationKind, toneToChipColor } from './helpers'
import { RetryButton } from '../../../components/RetryButton'

interface IntegrationStatusEntry {
  kind: string
  healthStatus: string
  message: string | null
}

export function IntegrationHealthCard({ statuses }: { statuses: IntegrationStatusEntry[] }) {
  if (statuses.length === 0) {
    return null
  }
  return (
    <Card elevation={1} sx={{ borderRadius: 2 }}>
      <CardContent sx={{ p: 3 }}>
        <Typography variant="overline" color="primary" sx={{ fontWeight: 600, display: 'block' }}>
          Integration health
        </Typography>
        <Stack spacing={0} divider={<Divider />} sx={{ mt: 1 }}>
          {statuses.map((status) => (
            <Box key={status.kind} sx={{ py: 1.5, display: 'flex', alignItems: 'center', justifyContent: 'space-between', gap: 2 }}>
              <Box>
                <Typography variant="body2" sx={{ fontWeight: 600 }}>{formatIntegrationKind(status.kind)}</Typography>
                <Typography variant="caption" color="textSecondary">
                  {status.message ?? 'No status message reported.'}
                </Typography>
              </Box>
              <Chip
                label={formatIntegrationHealth(status.healthStatus)}
                color={toneToChipColor(getHealthTone(status.healthStatus))}
                size="small"
              />
            </Box>
          ))}
        </Stack>
      </CardContent>
    </Card>
  )
}

export function IntegrationsPageShell({
  title,
  subtitle,
  error,
  onRetry,
  canManage,
  requirement = 'The current role does not include integrations.manage permission.',
  children,
}: {
  title: string
  subtitle?: ReactNode
  error?: Error | null
  onRetry?: () => unknown
  canManage: boolean
  requirement?: string
  children: ReactNode
}) {
  if (error) {
    return (
      <Box sx={{ p: 3 }}>
        <Alert severity="error" role="alert" action={onRetry ? <RetryButton onRetry={onRetry} /> : undefined}>
          <Typography variant="body2" sx={{ fontWeight: 600 }}>Integration settings are unavailable</Typography>
          <Typography variant="body2" color="textSecondary">{error.message}</Typography>
        </Alert>
      </Box>
    )
  }

  if (!canManage) {
    return (
      <Box sx={{ p: 3 }}>
        <Alert severity="warning" role="alert">
          <Typography variant="body2" sx={{ fontWeight: 600 }}>Integration settings are restricted</Typography>
          <Typography variant="body2" color="textSecondary">
            {requirement}
          </Typography>
        </Alert>
      </Box>
    )
  }

  return (
    <Stack spacing={3} sx={{ p: 3 }}>
      <PageHeader title={title} subtitle={subtitle} />
      {children}
    </Stack>
  )
}
