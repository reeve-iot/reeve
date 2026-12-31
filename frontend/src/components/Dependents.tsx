import type { ReactNode } from 'react'
import { useQuery } from '@tanstack/react-query'
import Alert from '@mui/material/Alert'
import AlertTitle from '@mui/material/AlertTitle'
import Box from '@mui/material/Box'
import Typography from '@mui/material/Typography'
import type { DependentResponse } from '../contracts/generated/automations'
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
  const blocking = query.data.filter((dependent) => dependent.blocksDeletion)
  const breaking = query.data.filter((dependent) => !dependent.blocksDeletion)

  return (
    <>
      {blocking.length > 0 ? (
        <DependentList title="Used by" dependents={blocking}>
          A workflow that an automation runs directly cannot be deleted.
        </DependentList>
      ) : null}
      {breaking.length > 0 ? <DependentList title="Deleting it breaks" dependents={breaking} /> : null}
    </>
  )
}

function DependentList({ title, dependents, children }: { title: string; dependents: readonly DependentResponse[]; children?: ReactNode }) {
  return (
    <Alert severity="warning" role="note" sx={{ mt: 2 }}>
      <AlertTitle>{title}</AlertTitle>
      <Box component="ul" sx={{ m: 0, pl: 2.5, maxHeight: 200, overflowY: 'auto' }}>
        {dependents.map((dependent) => (
          <li key={`${dependent.kind}:${dependent.id}`}>
            {KIND_LABELS[dependent.kind] ?? dependent.kind} “{dependent.name}”
          </li>
        ))}
      </Box>
      {children}
    </Alert>
  )
}
