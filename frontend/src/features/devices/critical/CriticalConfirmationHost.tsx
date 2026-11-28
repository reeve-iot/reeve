import { useEffect } from 'react'
import List from '@mui/material/List'
import ListItem from '@mui/material/ListItem'
import ListItemText from '@mui/material/ListItemText'
import { ConfirmDialog } from '../../ui/ConfirmDialog'
import {
  answerCriticalConfirmation,
  registerCriticalConfirmationHost,
  useCriticalConfirmationStore,
} from './criticalConfirmation'

export function CriticalConfirmationHost() {
  const head = useCriticalConfirmationStore((state) => state.queue[0])
  useEffect(() => registerCriticalConfirmationHost(), [])

  return (
    <ConfirmDialog
      key={head?.identity ?? 'idle'}
      open={head !== undefined}
      title="Confirm critical action"
      message={
        head !== undefined && head.items.length > 1
          ? 'These capabilities are marked critical. Send these values?'
          : 'This capability is marked critical. Send this value?'
      }
      confirmLabel="Send"
      onConfirm={() => answerCriticalConfirmation(true)}
      onCancel={() => answerCriticalConfirmation(false)}
    >
      <List dense disablePadding data-testid="critical-confirmation-items">
        {head?.items.map((item) => (
          <ListItem key={item.identity} disableGutters>
            <ListItemText
              primary={`${item.capabilityLabel}: ${item.valueText}`}
              secondary={item.deviceName}
            />
          </ListItem>
        ))}
      </List>
    </ConfirmDialog>
  )
}
