import { Box } from '@mui/material'
import type { SystemTab } from './systemTabs'
import { SEVERITY_TONE } from '../alerts/severity'
import { useAlerts } from '../alerts/useAlerts'
import type { AlertSeverity } from '../../contracts/alertContracts'

export function TabBadge({ label, count, worst }: { label: string; count: number; worst: AlertSeverity | null }) {
  if (count === 0) return <>{label}</>
  const tone = worst ? SEVERITY_TONE[worst] : 'error'
  return (
    <Box component="span" sx={{ display: 'inline-flex', alignItems: 'center', gap: 0.75 }}>
      {label}
      <Box component="span" aria-label={`${count} need attention`} sx={{ px: 0.75, minWidth: 20, borderRadius: 10, bgcolor: `${tone}.main`, color: `${tone}.contrastText`, fontSize: '0.75rem', lineHeight: '20px', textAlign: 'center' }}>
        {count}
      </Box>
    </Box>
  )
}

export function AreaTabLabel({ tab }: { tab: SystemTab }) {
  const { data } = useAlerts({ box: tab.area, needsAttention: true, state: 'Open', limit: 1 })
  return <TabBadge label={tab.label} count={data?.total ?? 0} worst={data?.items[0]?.severity ?? null} />
}
