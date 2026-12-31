import { useCallback, useEffect, useMemo, useRef, useState } from 'react'
import { useForm, useWatch, Controller } from 'react-hook-form'
import { zodResolver } from '@hookform/resolvers/zod'
import { useQuery } from '@tanstack/react-query'
import Alert from '@mui/material/Alert'
import Box from '@mui/material/Box'
import Button from '@mui/material/Button'
import Dialog from '@mui/material/Dialog'
import DialogActions from '@mui/material/DialogActions'
import DialogContent from '@mui/material/DialogContent'
import DialogTitle from '@mui/material/DialogTitle'
import FormControl from '@mui/material/FormControl'
import FormHelperText from '@mui/material/FormHelperText'
import InputLabel from '@mui/material/InputLabel'
import ListItemText from '@mui/material/ListItemText'
import MenuItem from '@mui/material/MenuItem'
import Select from '@mui/material/Select'
import TextField from '@mui/material/TextField'
import FormControlLabel from '@mui/material/FormControlLabel'
import Checkbox from '@mui/material/Checkbox'
import Autocomplete from '@mui/material/Autocomplete'
import Typography from '@mui/material/Typography'
import {
  type UtilityMeterResponse,
  type CreateUtilityMeterRequest,
  createUtilityMeterRequestSchema,
  type MeasurementKind,
  measurementKindSchema,
  utilityTypeSchema,
} from '../../../contracts/generated/dashboards'
import { InfoTip } from '../../../components/InfoTip'
import { apiClient } from '../../../lib/api'
import { queryKeys } from '../../../lib/queryKeys'
import {
  canonicalizeUnit,
  measurementKindDescription,
  measurementKindLabel,
  measurementKindOfferedFor,
  measurementKindOptionsFor,
  propertyLabel,
  propertyMatchesUtilityType,
  unitConversionNote,
  unitOptionDescription,
  unitOptionsFor,
  unitWarningFor,
} from '../utilityMeterOptions'

interface UtilityMeterDialogProps {
  open: boolean
  onClose: () => void
  onSave: (data: CreateUtilityMeterRequest) => void
  initialData?: UtilityMeterResponse | null
  saveError?: string | null
  saving?: boolean
}

function isMeasurementKind(value: string | null): value is MeasurementKind {
  return value !== null && (measurementKindSchema.options as string[]).includes(value)
}

const EMPTY_FORM: CreateUtilityMeterRequest = {
  name: '',
  utilityType: 'Electricity',
  sourceDeviceId: '',
  sourceProperty: '',
  unit: '',
  measurementKind: 'CumulativeCounter',
  locationId: null,
  parentMeterId: null,
  includeInCalculations: true,
  measuresWholeSupply: false,
  description: '',
}

function formValuesFor(meter: UtilityMeterResponse | null | undefined): CreateUtilityMeterRequest {
  return meter
    ? {
        name: meter.name,
        utilityType: meter.utilityType,
        sourceDeviceId: meter.sourceDeviceId,
        sourceProperty: meter.sourceProperty,
        unit: meter.unit,
        measurementKind: meter.measurementKind,
        locationId: meter.locationId,
        parentMeterId: meter.parentMeterId,
        includeInCalculations: meter.includeInCalculations,
        measuresWholeSupply: meter.measuresWholeSupply,
        description: meter.description,
      }
    : EMPTY_FORM
}

export function UtilityMeterDialog({ open, onClose, onSave, initialData, saveError, saving = false }: UtilityMeterDialogProps) {
  const {
    control,
    handleSubmit,
    setValue,
    formState: { errors },
  } = useForm<CreateUtilityMeterRequest>({
    resolver: zodResolver(createUtilityMeterRequestSchema),
    defaultValues: formValuesFor(initialData),
  })

  const {
    data: properties = [],
    isError: propertiesError,
    isPending: propertiesPending,
  } = useQuery({
    queryKey: queryKeys.utility.availableProperties,
    queryFn: ({ signal }) => apiClient.utility.meters.getAvailableProperties(signal),
  })

  const { data: rooms = [], isError: roomsError } = useQuery({
    queryKey: queryKeys.rooms,
    queryFn: ({ signal }) => apiClient.rooms.list(signal),
  })

  const { data: meters = [], isError: metersError } = useQuery({
    queryKey: queryKeys.utility.meters,
    queryFn: ({ signal }) => apiClient.utility.meters.list(signal),
  })

  const lookupsError = propertiesError || roomsError || metersError

  const utilityType = useWatch({ control, name: 'utilityType' })
  const sourceDeviceId = useWatch({ control, name: 'sourceDeviceId' })
  const sourceProperty = useWatch({ control, name: 'sourceProperty' })
  const currentUnit = useWatch({ control, name: 'unit' })
  const measurementKind = useWatch({ control, name: 'measurementKind' })
  const measuresWholeSupply = useWatch({ control, name: 'measuresWholeSupply' })

  const [locationTouched, setLocationTouched] = useState(Boolean(initialData))
  const previousUtilityType = useRef(utilityType)

  const matchingProperties = useMemo(
    () => properties.filter((p) => propertyMatchesUtilityType(p, utilityType)),
    [properties, utilityType],
  )
  const hiddenPropertyCount = properties.length - matchingProperties.length

  const selectedProperty =
    properties.find((p) => p.deviceId === sourceDeviceId && p.propertyName === sourceProperty) ?? null

  const propertyOptions = useMemo(
    () =>
      selectedProperty && !matchingProperties.includes(selectedProperty)
        ? [selectedProperty, ...matchingProperties]
        : matchingProperties,
    [matchingProperties, selectedProperty],
  )

  useEffect(() => {
    if (propertiesPending) return
    if (previousUtilityType.current === utilityType) return
    previousUtilityType.current = utilityType

    const stillOffered = properties.some(
      (p) =>
        p.deviceId === sourceDeviceId &&
        p.propertyName === sourceProperty &&
        propertyMatchesUtilityType(p, utilityType),
    )
    if (stillOffered) return

    setValue('sourceDeviceId', '')
    setValue('sourceProperty', '')
  }, [properties, propertiesPending, setValue, sourceDeviceId, sourceProperty, utilityType])

  const unitOptions = unitOptionsFor(utilityType, measurementKind, currentUnit)
  const kindOptions = measurementKindOptionsFor(utilityType, measurementKind)
  const sensorUnit = selectedProperty?.unit ?? null
  const unitWarning = unitWarningFor(currentUnit ?? '', measurementKind, utilityType, sensorUnit)
  const unitNote = unitConversionNote(currentUnit ?? '', measurementKind, utilityType, sensorUnit)
  const autoFilledRoomName = locationTouched ? undefined : selectedProperty?.roomName

  const previousTypeForKind = useRef(utilityType)
  useEffect(() => {
    if (previousTypeForKind.current === utilityType) return
    previousTypeForKind.current = utilityType

    if (measurementKind && !measurementKindOfferedFor(measurementKind, utilityType)) {
      setValue('measurementKind', 'CumulativeCounter', { shouldValidate: true })
    }
  }, [measurementKind, setValue, utilityType])

  const handlePropertyChange = useCallback(
    (newValue: (typeof properties)[number] | null) => {
      if (!newValue) {
        setValue('sourceDeviceId', '')
        setValue('sourceProperty', '')
        return
      }

      setValue('sourceDeviceId', newValue.deviceId, { shouldValidate: true })
      setValue('sourceProperty', newValue.propertyName, { shouldValidate: true })

      const propertyUnit = canonicalizeUnit(newValue.unit)
      if (propertyUnit) {
        setValue('unit', propertyUnit, { shouldValidate: true })
      }

      if (isMeasurementKind(newValue.suggestedMeasurementKind)) {
        setValue('measurementKind', newValue.suggestedMeasurementKind, { shouldValidate: true })
      }

      if (!locationTouched) {
        setValue('locationId', newValue.roomId ?? null)
      }
    },
    [locationTouched, setValue],
  )

  return (
    <Dialog open={open} onClose={onClose} maxWidth="sm" fullWidth>
      <form onSubmit={handleSubmit(onSave)}>
        <DialogTitle>{initialData ? 'Edit utility meter' : 'Add utility meter'}</DialogTitle>
        <DialogContent sx={{ display: 'flex', flexDirection: 'column', gap: 2, pt: 1 }}>
          {lookupsError && (
            <Alert severity="error">
              Failed to load some options (source properties, rooms, or parent meters). The lists
              below may be incomplete.
            </Alert>
          )}
          <Controller
            name="name"
            control={control}
            render={({ field }) => (
              <TextField
                {...field}
                label="Meter name"
                fullWidth
                error={!!errors.name}
                helperText={errors.name?.message}
              />
            )}
          />

          <Controller
            name="utilityType"
            control={control}
            render={({ field }) => (
              <FormControl fullWidth error={!!errors.utilityType}>
                <InputLabel id="utility-meter-type-label">Utility type</InputLabel>
                <Select
                  {...field}
                  labelId="utility-meter-type-label"
                  id="utility-meter-type"
                  label="Utility type"
                >
                  {utilityTypeSchema.options.map((type) => (
                    <MenuItem key={type} value={type}>
                      {type}
                    </MenuItem>
                  ))}
                </Select>
                <FormHelperText>{errors.utilityType?.message}</FormHelperText>
              </FormControl>
            )}
          />

          <Autocomplete
            options={propertyOptions}
            groupBy={(option) => option.deviceFriendlyName}
            getOptionLabel={propertyLabel}
            getOptionKey={(option) => `${option.deviceId}:${option.propertyName}`}
            isOptionEqualToValue={(option, value) =>
              option.deviceId === value.deviceId && option.propertyName === value.propertyName
            }
            value={selectedProperty}
            onChange={(_, newValue) => handlePropertyChange(newValue)}
            renderOption={(props, option) => {
              const { key, ...optionProps } = props as typeof props & { key: string }
              return (
                <li key={key} {...optionProps}>
                  <ListItemText
                    primary={option.displayName || option.propertyName}
                    secondary={option.unit ? `${option.propertyName} · ${option.unit}` : option.propertyName}
                  />
                </li>
              )
            }}
            renderInput={(params) => (
              <TextField
                {...params}
                label="Source property"
                error={!!errors.sourceDeviceId || !!errors.sourceProperty}
                helperText={
                  errors.sourceDeviceId?.message ||
                  errors.sourceProperty?.message ||
                  (matchingProperties.length === 0
                    ? `No device property can meter ${utilityType}.${hiddenPropertyCount > 0 ? ' ' + hiddenPropertyCount + ' unrelated ' + (hiddenPropertyCount === 1 ? 'property is' : 'properties are') + ' hidden.' : ''}`
                    : `Showing properties that can meter ${utilityType}${hiddenPropertyCount > 0 ? ' — ' + hiddenPropertyCount + ' unrelated hidden' : ''}.`)
                }
              />
            )}
          />

          <Box sx={{ display: 'flex', gap: 2, alignItems: 'flex-start' }}>
            <Controller
              name="unit"
              control={control}
              render={({ field }) => (
                <Autocomplete
                  sx={{
                    flex: 1,
                    ...(unitWarning && !errors.unit
                      ? { '& .MuiFormHelperText-root': { color: 'warning.main' } }
                      : {}),
                  }}
                  freeSolo
                  options={unitOptions}
                  value={field.value || ''}
                  inputValue={field.value || ''}
                  onInputChange={(_, newValue) => field.onChange(canonicalizeUnit(newValue))}
                  renderOption={(props, option) => {
                    const { key, ...optionProps } = props as typeof props & { key: string }
                    return (
                      <li key={key} {...optionProps}>
                        <ListItemText primary={option} secondary={unitOptionDescription(option)} />
                      </li>
                    )
                  }}
                  renderInput={(params) => (
                    <TextField
                      {...params}
                      label="Unit"
                      error={!!errors.unit}
                      inputRef={field.ref}
                      helperText={[errors.unit?.message, unitWarning, unitNote].filter(Boolean).join(' ') || ' '}
                    />
                  )}
                />
              )}
            />

            <Controller
              name="measurementKind"
              control={control}
              render={({ field }) => (
                <FormControl sx={{ flex: 1 }} error={!!errors.measurementKind}>
                  <InputLabel id="utility-meter-kind-label">Measurement kind</InputLabel>
                  <Select
                    {...field}
                    labelId="utility-meter-kind-label"
                    id="utility-meter-kind"
                    label="Measurement kind"
                    renderValue={(value) => measurementKindLabel(value as MeasurementKind)}
                    endAdornment={
                      <InfoTip
                        label="What do the measurement kinds mean?"
                        title={
                          <Box sx={{ display: 'flex', flexDirection: 'column', gap: 1 }}>
                            {kindOptions.map((option) => (
                              <Box key={option.value}>
                                <Typography variant="subtitle2">{option.label}</Typography>
                                <Typography variant="body2">{option.description}</Typography>
                              </Box>
                            ))}
                          </Box>
                        }
                        onMouseDown={(event) => event.stopPropagation()}
                        onClick={(event) => event.stopPropagation()}
                        sx={{ mr: 2 }}
                      />
                    }
                  >
                    {kindOptions.map((option) => (
                      <MenuItem key={option.value} value={option.value} sx={{ display: 'block', maxWidth: 420 }}>
                        <Typography variant="body2">{option.label}</Typography>
                        <Typography variant="caption" color="textSecondary" sx={{ whiteSpace: 'normal' }}>
                          {option.description}
                        </Typography>
                      </MenuItem>
                    ))}
                  </Select>
                  <FormHelperText>
                    {errors.measurementKind?.message ?? measurementKindDescription(measurementKind)}
                  </FormHelperText>
                </FormControl>
              )}
            />
          </Box>

          <Controller
            name="locationId"
            control={control}
            render={({ field }) => (
              <FormControl fullWidth error={!!errors.locationId}>
                <InputLabel id="utility-meter-location-label">Location (room)</InputLabel>
                <Select
                  {...field}
                  labelId="utility-meter-location-label"
                  id="utility-meter-location"
                  label="Location (room)"
                  value={field.value || ''}
                  onChange={(event) => {
                    setLocationTouched(true)
                    field.onChange(event.target.value === '' ? null : event.target.value)
                  }}
                >
                  <MenuItem value="">None</MenuItem>
                  {rooms.map((room) => (
                    <MenuItem key={room.id} value={room.id}>
                      {room.name}
                    </MenuItem>
                  ))}
                </Select>
                <FormHelperText>
                  {errors.locationId?.message ??
                    (autoFilledRoomName
                      ? `Filled in from the source device's room — change it if the meter sits elsewhere.`
                      : ' ')}
                </FormHelperText>
              </FormControl>
            )}
          />

          <Controller
            name="parentMeterId"
            control={control}
            render={({ field }) => (
              <FormControl fullWidth error={!!errors.parentMeterId}>
                <InputLabel id="utility-meter-parent-label">Parent meter</InputLabel>
                <Select
                  {...field}
                  labelId="utility-meter-parent-label"
                  id="utility-meter-parent"
                  label="Parent meter"
                  value={field.value || ''}
                >
                  <MenuItem value="">None</MenuItem>
                  {meters
                    .filter((m) => m.id !== initialData?.id)
                    .map((m) => (
                      <MenuItem key={m.id} value={m.id}>
                        {m.name}
                      </MenuItem>
                    ))}
                </Select>
                <FormHelperText>{errors.parentMeterId?.message}</FormHelperText>
              </FormControl>
            )}
          />

          <Controller
            name="includeInCalculations"
            control={control}
            render={({ field }) => (
              <FormControlLabel
                control={<Checkbox {...field} checked={field.value} />}
                label="Include in calculations"
              />
            )}
          />

          {(utilityType === 'Electricity' || measuresWholeSupply) && (
            <Controller
              name="measuresWholeSupply"
              control={control}
              render={({ field }) => (
                <Box>
                  <FormControlLabel
                    control={
                      <Checkbox
                        name={field.name}
                        onBlur={field.onBlur}
                        onChange={field.onChange}
                        checked={field.value ?? false}
                        slotProps={{ input: { 'aria-describedby': 'utility-meter-whole-supply-help' } }}
                      />
                    }
                    label="Measures the whole supply"
                  />
                  <FormHelperText id="utility-meter-whole-supply-help">
                    Turn on for the meter that measures everything, such as the one on your mains.
                  </FormHelperText>
                </Box>
              )}
            />
          )}

          <Controller
            name="description"
            control={control}
            render={({ field }) => (
              <TextField
                {...field}
                label="Description"
                multiline
                rows={2}
                fullWidth
                value={field.value || ''}
                error={!!errors.description}
                helperText={errors.description?.message}
              />
            )}
          />

          {saveError && <Alert severity="error">{saveError}</Alert>}
        </DialogContent>
        <DialogActions>
          <Button onClick={onClose}>Cancel</Button>
          <Button type="submit" variant="contained" disabled={saving || !open}>
            Save
          </Button>
        </DialogActions>
      </form>
    </Dialog>
  )
}
