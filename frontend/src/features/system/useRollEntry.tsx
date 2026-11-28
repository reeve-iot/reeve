import { Alert as MuiAlert, Button, Stack } from '@mui/material'
import type { SystemStatusBox } from '../../contracts/systemStatusContracts'
import { useAlerts } from '../alerts/useAlerts'
import { AlertsLink } from './AlertRows'
import type { BoxEntry } from './BoxStack'
import { RollRows } from './PluginRollBox'

const ROLL_KIND = 'plugin.roll_incomplete'

const plural = (count: number, one: string, many: string) => (count === 1 ? one : `${count} ${many}`)

export function useRollEntry(): BoxEntry {
  const query = useAlerts({ boxId: 'roll', state: 'Open', limit: 200 })
  if (query.error) {
    const box: SystemStatusBox = { id: 'roll', state: 'Unavailable', fact: 'Plugin rolls could not be read' }
    return {
      box,
      alerts: { own: true },
      body: (
        <MuiAlert severity="error" action={<Button color="inherit" size="small" onClick={() => { void query.refetch() }}>Retry</Button>}>
          The plugin rolls could not be loaded: {query.error.message}
        </MuiAlert>
      ),
    }
  }
  if (!query.data) return { box: { id: 'roll', state: 'Information', fact: 'Reading plugin rolls' }, alerts: { own: true } }
  const alerts = query.data.items
  if (alerts.length === 0) return { box: { id: 'roll', state: 'Ok', fact: 'No update in progress' }, alerts: { own: true } }
  const rolling = alerts.filter((alert) => alert.kind === ROLL_KIND && alert.needsAttention)
  const halted = rolling.filter((alert) => alert.severity === 'Error' || alert.severity === 'Critical').length
  const waiting = rolling.length - halted
  const failed = alerts.filter((alert) => alert.kind !== ROLL_KIND && alert.needsAttention).length
  const parts = [
    halted > 0 ? plural(halted, 'Roll halted', 'rolls halted') : null,
    waiting > 0 ? plural(waiting, 'Roll waiting', 'rolls waiting') : null,
    failed > 0 ? plural(failed, 'Rollback failed', 'rollbacks failed') : null,
  ].filter((part): part is string => part !== null)
  const body = <Stack spacing={1}><RollRows alerts={alerts} /><AlertsLink boxId="roll" /></Stack>
  if (parts.length === 0) return { box: { id: 'roll', state: 'Information', fact: 'Acknowledged or silenced' }, body, alerts: { own: true } }
  return { box: { id: 'roll', state: 'Attention', fact: parts.join(' · ') }, body, alerts: { own: true } }
}
