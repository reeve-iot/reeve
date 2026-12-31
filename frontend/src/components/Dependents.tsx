import { useQuery } from '@tanstack/react-query'
import Alert from '@mui/material/Alert'
import AlertTitle from '@mui/material/AlertTitle'
import Box from '@mui/material/Box'
import Typography from '@mui/material/Typography'
import { apiClient } from '../lib/api'
import { queryKeys } from '../lib/queryKeys'

const SOURCES = {
  scene: apiClient.scenes,
  workflow: apiClient.workflows,
  geofence: apiClient.geofences,
}

const KIND_LABELS: Readonly<Record<string, string>> = {
  automation: 'Automation',
  workflow: 'Workflow',
  dashboard: 'Dashboard',
}

export function Dependents({ object, id }: { object: keyof typeof SOURCES; id: string }) {
  const query = useQuery({
    queryKey: queryKeys.dependents(object, id),
    queryFn: ({ signal }) => SOURCES[object].dependents(id, signal),
    staleTime: 0,
    retry: false,
  })

  if (query.isError) {
    return <Typography variant="body2" sx={{ mt: 2 }}>What uses this could not be checked.</Typography>
  }
  if (query.data === undefined) {
    return <Typography variant="body2" sx={{ mt: 2 }}>Checking what uses this…</Typography>
  }
  if (query.data.length === 0) return null

  return (
    <Alert severity="warning" role="note" sx={{ mt: 2 }}>
      <AlertTitle>Deleting it breaks</AlertTitle>
      <Box component="ul" sx={{ m: 0, pl: 2.5, maxHeight: 200, overflowY: 'auto' }}>
        {query.data.map((dependent) => (
          <li key={`${dependent.kind}:${dependent.id}`}>
            {KIND_LABELS[dependent.kind] ?? dependent.kind} “{dependent.name}”
          </li>
        ))}
      </Box>
    </Alert>
  )
}
