import { useQuery } from '@tanstack/react-query'
import Alert from '@mui/material/Alert'
import AlertTitle from '@mui/material/AlertTitle'
import Box from '@mui/material/Box'
import { apiClient } from '../../lib/api'
import { queryKeys } from '../../lib/queryKeys'
import { helperQueryOptions } from './helperRealtime'

export function RenameHelperWarning({ deviceId }: { deviceId: string }) {
  const { data: helpers } = useQuery({
    queryKey: queryKeys.helpersReadingDevice(deviceId),
    ...helperQueryOptions,
    queryFn: ({ signal }) => apiClient.helpers.listReadingDevice(deviceId, signal),
  })
  if (!helpers || helpers.length === 0) return null
  return (
    <Alert severity="warning" role="note" sx={{ mt: 2 }}>
      <AlertTitle>These helpers will stop updating after a rename</AlertTitle>
      <Box component="ul" sx={{ m: 0, pl: 2.5 }}>
        {helpers.map((helper) => (
          <li key={helper.id}>{helper.displayName}</li>
        ))}
      </Box>
    </Alert>
  )
}
