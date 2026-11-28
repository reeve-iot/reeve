import { useState } from 'react'
import Alert from '@mui/material/Alert'
import FormControlLabel from '@mui/material/FormControlLabel'
import Paper from '@mui/material/Paper'
import Switch from '@mui/material/Switch'
import Typography from '@mui/material/Typography'
import { useMutation, useQueryClient } from '@tanstack/react-query'

import type { TypedDeviceDetail, TypedDeviceSummary } from '../../../contracts/typedDeviceContracts'
import { apiClient } from '../../../lib/api'
import { queryKeys } from '../../../lib/queryKeys'
import { hasTemperatureReading } from '../averageTemperature'

export function AverageTemperatureSection({ typed, canManage }: { typed: TypedDeviceDetail; canManage: boolean }) {
  const queryClient = useQueryClient()
  const [error, setError] = useState<string | null>(null)
  const excluded = typed.excludeFromAverageTemperature === true

  const mutation = useMutation({
    mutationFn: (exclude: boolean) => apiClient.logicalDevices.setAverageTemperatureExclusion(typed.id, exclude),
    onSuccess: (_result, exclude) => {
      queryClient.setQueryData<TypedDeviceDetail>(queryKeys.typedDevice(typed.id), (current) =>
        current === undefined ? current : { ...current, excludeFromAverageTemperature: exclude },
      )
      queryClient.setQueryData<TypedDeviceSummary[]>(queryKeys.typedDevices, (current) =>
        current?.map((entry) => (entry.id === typed.id ? { ...entry, excludeFromAverageTemperature: exclude } : entry)),
      )
      void queryClient.invalidateQueries({ queryKey: ['logical-devices'] })
      setError(null)
    },
    onError: (failure: Error) => setError(failure.message || 'The setting could not be saved.'),
  })

  if (!hasTemperatureReading(typed)) return null

  return (
    <Paper elevation={1} sx={{ p: 3 }} component="section" aria-labelledby="average-temperature-heading">
      <Typography id="average-temperature-heading" variant="h6" sx={{ mb: 0.5 }}>Average temperature</Typography>
      <Typography variant="body2" color="textSecondary" sx={{ mb: 1 }}>
        The room tile and the Start summary average the temperature of every device in a room or home. Leave out a
        reading that is not the air&apos;s, such as a water heater&apos;s tank or an outdoor sensor. The setting is shared by
        the whole household.
        {!canManage && ' You need the manage permission to change it.'}
      </Typography>
      <FormControlLabel
        control={
          <Switch
            checked={excluded}
            disabled={!canManage || mutation.isPending}
            onChange={(event) => mutation.mutate(event.target.checked)}
          />
        }
        label="Do not include in the average temperature"
      />
      {error !== null && (
        <Alert severity="error" role="alert" sx={{ mt: 2 }}>{error}</Alert>
      )}
    </Paper>
  )
}
