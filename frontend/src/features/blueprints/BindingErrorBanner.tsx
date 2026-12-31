import { useMemo, useState } from 'react'
import { useQuery } from '@tanstack/react-query'
import Alert from '@mui/material/Alert'
import AlertTitle from '@mui/material/AlertTitle'
import Box from '@mui/material/Box'
import Button from '@mui/material/Button'
import Stack from '@mui/material/Stack'
import { apiClient } from '../../lib/api'
import { queryKeys } from '../../lib/queryKeys'
import type { BlueprintInstallation } from '../../contracts/blueprintContracts'
import { RepairBlueprintDialog } from './RepairBlueprintDialog'
import { Timestamp } from '../../lib/Timestamp'

export function BindingErrorBanner() {
  const [repairing, setRepairing] = useState<BlueprintInstallation | null>(null)

  const installationsQuery = useQuery({
    queryKey: queryKeys.blueprintInstallations,
    queryFn: ({ signal }) => apiClient.blueprints.listInstallations(signal),
  })

  const broken = useMemo(
    () => (installationsQuery.data ?? []).filter((i) => i.status === 'BindingError'),
    [installationsQuery.data],
  )

  if (broken.length === 0) return null

  return (
    <Box sx={{ mb: 2 }}>
      <Alert severity="warning">
        <AlertTitle>
          {broken.length === 1
            ? 'A blueprint installation needs repair'
            : `${broken.length} blueprint installations need repair`}
        </AlertTitle>
        <Stack spacing={1} sx={{ mt: 1 }}>
          {broken.map((inst) => (
            <Stack
              key={inst.id}
              direction="row"
              sx={{ width: '100%', alignItems: 'center', justifyContent: 'space-between' }}
            >
              <Box>
                <Box sx={{ fontWeight: 600 }}>{inst.blueprintId}</Box>
                <Box sx={{ fontSize: 12, opacity: 0.8 }}>
                  <span>v{inst.installedVersion}</span> · Installed: <Timestamp value={inst.installedUtc} />
                </Box>
              </Box>
              <Button size="small" variant="outlined" onClick={() => setRepairing(inst)}>
                Repair
              </Button>
            </Stack>
          ))}
        </Stack>
      </Alert>

      {repairing && (
        <RepairBlueprintDialog
          installationId={repairing.id}
          repoId={repairing.repositoryId}
          blueprintId={repairing.blueprintId}
          onClose={() => setRepairing(null)}
          onRepaired={() => setRepairing(null)}
        />
      )}
    </Box>
  )
}
