import { zodResolver } from '@hookform/resolvers/zod'
import { useEffect } from 'react'
import { useForm, useWatch } from 'react-hook-form'
import { z } from 'zod'
import Alert from '@mui/material/Alert'
import Box from '@mui/material/Box'
import Button from '@mui/material/Button'
import Paper from '@mui/material/Paper'
import Stack from '@mui/material/Stack'
import TextField from '@mui/material/TextField'
import Typography from '@mui/material/Typography'
import type { CreateGeofenceRequest, GeofenceResponse } from '../../contracts/generated/home'
import { AddressSearchField } from '../location/AddressSearchField'
import { formatDecimalInput, localeDecimalMark, parseDecimal } from '../../lib/decimal'

const coordinateText = (value: number) => value.toFixed(6).replace('.', localeDecimalMark())

const numericFieldSchema = (label: string, min: number, max: number) =>
  z.string()
    .trim()
    .min(1, `${label} is required`)
    .refine((value) => !Number.isNaN(parseDecimal(value)), `${label} must be a valid number`)
    .refine((value) => parseDecimal(value) >= min && parseDecimal(value) <= max, `${label} must be between ${min} and ${max}`)

const geofenceFormSchema = z.object({
  name: z.string().trim().min(1, 'Name is required').max(200, 'Name must be at most 200 characters'),
  latitude: numericFieldSchema('Latitude', -90, 90),
  longitude: numericFieldSchema('Longitude', -180, 180),
  radiusMeters: numericFieldSchema('Radius', 0.01, 100000),
})

type GeofenceFormValues = z.infer<typeof geofenceFormSchema>

interface DraftPreview {
  name: string
  latitude: number | null
  longitude: number | null
  radiusMeters: number | null
}

interface GeofenceFormProps {
  geofence?: GeofenceResponse
  isPending: boolean
  pickedLocation?: { latitude: number; longitude: number } | null
  draftRadiusMeters?: number | null
  errorMessage?: string | null
  onCancel: () => void
  onSubmit: (payload: CreateGeofenceRequest) => void
  onDraftChange: (draft: DraftPreview) => void
}

function toFormValues(geofence?: GeofenceResponse): GeofenceFormValues {
  return {
    name: geofence?.name ?? '',
    latitude: geofence ? coordinateText(geofence.latitude) : '',
    longitude: geofence ? coordinateText(geofence.longitude) : '',
    radiusMeters: geofence ? formatDecimalInput(geofence.radiusMeters) : '100',
  }
}

export function GeofenceForm({
  geofence,
  isPending,
  pickedLocation,
  draftRadiusMeters,
  errorMessage,
  onCancel,
  onSubmit,
  onDraftChange,
}: GeofenceFormProps) {
  const {
    register,
    control,
    reset,
    setValue,
    handleSubmit,
    formState: { errors },
  } = useForm<GeofenceFormValues>({
    resolver: zodResolver(geofenceFormSchema),
    defaultValues: toFormValues(geofence),
  })

  useEffect(() => {
    reset(toFormValues(geofence))
  }, [geofence, reset])

  useEffect(() => {
    if (!pickedLocation) {
      return
    }

    setValue('latitude', coordinateText(pickedLocation.latitude), { shouldDirty: true, shouldValidate: true })
    setValue('longitude', coordinateText(pickedLocation.longitude), { shouldDirty: true, shouldValidate: true })
  }, [pickedLocation, setValue])

  useEffect(() => {
    if (draftRadiusMeters === null || draftRadiusMeters === undefined) {
      return
    }

    setValue('radiusMeters', formatDecimalInput(draftRadiusMeters), { shouldDirty: true, shouldValidate: true })
  }, [draftRadiusMeters, setValue])

  const watchedName = useWatch({
    control,
    name: 'name',
  })
  const watchedLatitude = useWatch({
    control,
    name: 'latitude',
  })
  const watchedLongitude = useWatch({
    control,
    name: 'longitude',
  })
  const watchedRadiusMeters = useWatch({
    control,
    name: 'radiusMeters',
  })

  useEffect(() => {
    const latitude = parseDecimal(watchedLatitude ?? '')
    const longitude = parseDecimal(watchedLongitude ?? '')
    const radiusMeters = parseDecimal(watchedRadiusMeters ?? '')

    onDraftChange({
      name: watchedName ?? '',
      latitude: Number.isFinite(latitude) ? latitude : null,
      longitude: Number.isFinite(longitude) ? longitude : null,
      radiusMeters: Number.isFinite(radiusMeters) ? radiusMeters : null,
    })
  }, [onDraftChange, watchedLatitude, watchedLongitude, watchedName, watchedRadiusMeters])

  return (
    <Paper variant="outlined" sx={{ p: 3, borderRadius: 3 }}>
      <Stack spacing={2.5} component="form" noValidate onSubmit={handleSubmit((values) => {
        onSubmit({
          name: values.name.trim(),
          latitude: parseDecimal(values.latitude),
          longitude: parseDecimal(values.longitude),
          radiusMeters: parseDecimal(values.radiusMeters),
        })
      })}>
        <Box>
          <Typography variant="overline" color="primary" sx={{ fontWeight: 700 }}>
            {geofence ? 'Edit geofence' : 'New geofence'}
          </Typography>
          <Typography variant="h6" sx={{ fontWeight: 700 }}>
            {geofence ? geofence.name : 'Create a monitored place'}
          </Typography>
          <Typography variant="body2" color="textSecondary">
            Name the location, position its center, and define the trigger radius in meters.
          </Typography>
        </Box>

        {errorMessage ? <Alert severity="error">{errorMessage}</Alert> : null}

        <TextField
          {...register('name')}
          label="Name"
          required
          fullWidth
          disabled={isPending}
          error={!!errors.name}
          helperText={errors.name?.message ?? 'Up to 200 characters'}
        />

        <AddressSearchField
          disabled={isPending}
          helperText="Search to drop the center, then fine-tune it on the map or below."
          data-testid="geofence-address-search"
          onSelect={(result) => {
            setValue('latitude', coordinateText(result.latitude), { shouldDirty: true, shouldValidate: true })
            setValue('longitude', coordinateText(result.longitude), { shouldDirty: true, shouldValidate: true })
          }}
        />

        <Stack direction={{ xs: 'column', sm: 'row' }} spacing={2}>
          <TextField
            {...register('latitude')}
            label="Latitude"
            required
            fullWidth
            disabled={isPending}
            error={!!errors.latitude}
            helperText={errors.latitude?.message ?? 'Range: -90 to 90'}
            inputMode="decimal"
          />
          <TextField
            {...register('longitude')}
            label="Longitude"
            required
            fullWidth
            disabled={isPending}
            error={!!errors.longitude}
            helperText={errors.longitude?.message ?? 'Range: -180 to 180'}
            inputMode="decimal"
          />
        </Stack>

        <TextField
          {...register('radiusMeters')}
          label="Radius (meters)"
          required
          fullWidth
          disabled={isPending}
          error={!!errors.radiusMeters}
          helperText={errors.radiusMeters?.message ?? 'Range: 0.01 to 100000'}
          inputMode="decimal"
        />

        <Box sx={{ display: 'flex', gap: 1.5, justifyContent: 'flex-end', flexWrap: 'wrap' }}>
          <Button variant="text" color="inherit" onClick={onCancel} disabled={isPending}>
            Cancel
          </Button>
          <Button type="submit" variant="contained" disabled={isPending}>
            {geofence ? 'Save changes' : 'Create geofence'}
          </Button>
        </Box>
      </Stack>
    </Paper>
  )
}
