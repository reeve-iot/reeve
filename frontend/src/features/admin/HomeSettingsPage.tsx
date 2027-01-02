import { Suspense, useEffect, useMemo, useRef, useState } from 'react'
import { useMutation, useQueryClient } from '@tanstack/react-query'
import Alert from '@mui/material/Alert'
import Autocomplete from '@mui/material/Autocomplete'
import Box from '@mui/material/Box'
import Button from '@mui/material/Button'
import Card from '@mui/material/Card'
import CardContent from '@mui/material/CardContent'
import CircularProgress from '@mui/material/CircularProgress'
import Grid from '@mui/material/Grid'
import IconButton from '@mui/material/IconButton'
import Stack from '@mui/material/Stack'
import Tooltip from '@mui/material/Tooltip'
import Typography from '@mui/material/Typography'
import MyLocationIcon from '@mui/icons-material/MyLocation'

import { apiClient } from '../../lib/api'
import { queryKeys } from '../../lib/queryKeys'
import { useAuthStore, useIsFeatureManaged } from '../auth/authStore'
import { featureKeys } from '../../contracts/featureKeys'
import { ManagedFeatureNotice } from '../../components/ManagedFeatureNotice'
import { ManagedSection, ManagedTextField } from '../../components/ManagedSection'
import { LazyLocationPicker } from '../location/LazyLocationPicker'
import type { HomeResponse } from '../../contracts/generated/home'
import { PageHeader } from '../../components/PageHeader'
import { isDemoRunActive } from '../../contracts/onboardingContracts'
import { DemoContentRunStatus } from '../onboarding/DemoContentRunStatus'
import { useLatestDemoRun } from '../onboarding/useLatestDemoRun'
import { DecimalField } from '../../components/DecimalField'
import { DecimalGuardContext, useDecimalGuard } from '../../lib/decimalGuard'
import { useAlerts } from '../alerts/useAlerts'
import { useSeedQuery } from '../../lib/useSeedQuery'
import { RetryButton } from '../../components/RetryButton'

function getBrowserTimeZones(): string[] {
  try {
    const intl = Intl as typeof Intl & { supportedValuesOf?: (key: string) => string[] }
    if (typeof intl.supportedValuesOf === 'function') {
      return intl.supportedValuesOf('timeZone')
    }
  } catch {
  }
  return []
}

function formKey(home: HomeResponse, managed: boolean): string {
  return managed
    ? `managed:${home.id}:${home.timeZoneId}:${home.latitude}:${home.longitude}:${home.radiusMeters}`
    : home.id
}

export function HomeSettingsPage() {
  const canManage = useAuthStore((state) => state.user?.permissions.includes('home.manage') ?? false)

  const managed = useIsFeatureManaged(featureKeys.home)
  const queryClient = useQueryClient()

  const homeQuery = useSeedQuery({
    queryKey: queryKeys.home,
    queryFn: ({ signal }) => apiClient.home.get(signal),
    enabled: canManage,
  })

  const wasManaged = useRef(managed)
  useEffect(() => {
    if (managed && !wasManaged.current) void queryClient.invalidateQueries({ queryKey: queryKeys.home })
    wasManaged.current = managed
  }, [managed, queryClient])

  if (!canManage) {
    return (
      <Box sx={{ p: 3 }}>
        <Alert severity="error">You do not have permission to manage home settings.</Alert>
      </Box>
    )
  }

  return (
    <Box sx={{ p: 3 }}>
      <PageHeader
        title="Home settings"
        subtitle="Settings that apply to the whole household."
        help="The time zone is used to interpret scheduled (cron) automations in your local wall-clock time; the coordinates are used to calculate sunrise/sunset triggers and to anchor geofences."
      />

      <Box role="status" aria-live="polite" sx={managed ? { mt: 2 } : undefined}>
        {managed ? <ManagedFeatureNotice /> : null}
        {managed ? <RefusedDeclarationNotice /> : null}
      </Box>

      <Grid container spacing={3} sx={{ mt: 1 }}>
        <Grid size={{ xs: 12, md: 8, lg: 6 }}>
          <Card>
            <CardContent>
              {homeQuery.isLoading ? (
                <CircularProgress size={24} />
              ) : homeQuery.isError || !homeQuery.data ? (
                <Alert severity="error" action={<RetryButton onRetry={homeQuery.refetch} />}>Failed to load home settings.</Alert>
              ) : (
                <HomeSettingsForm key={formKey(homeQuery.data, managed)} home={homeQuery.data} readOnly={managed} />
              )}
            </CardContent>
          </Card>
        </Grid>

        <Grid size={{ xs: 12, md: 8, lg: 6 }}>
          <Card>
            <CardContent>
              <DemoContentSection />
            </CardContent>
          </Card>
        </Grid>
      </Grid>
    </Box>
  )
}

const MANAGED_FILES_RULE = 'files'

function RefusedDeclarationNotice() {
  const alerts = useAlerts({ kind: 'configuration.invalid', state: 'Open' })
  const refusals = (alerts.data?.items ?? []).filter((alert) =>
    alert.parameters.feature === featureKeys.home || alert.parameters.feature === MANAGED_FILES_RULE)
  if (refusals.length === 0) return null
  return (
    <Alert severity="warning" sx={{ mt: 2 }} data-testid="home-declaration-refused">
      <Typography variant="body2" sx={{ fontWeight: 600 }}>
        The deployment declares home settings that are refused
      </Typography>
      <Typography variant="body2">A replica that refuses them keeps the home settings it applied last.</Typography>
      {refusals.map((alert) => (
        <Typography key={alert.id} variant="body2" sx={{ mt: 0.5, overflowWrap: 'anywhere' }}>
          {alert.message}
        </Typography>
      ))}
    </Alert>
  )
}

function DemoContentSection() {
  const queryClient = useQueryClient()
  const [watchedRunId, setWatchedRunId] = useState<string | null>(null)

  const seedMutation = useMutation({
    mutationFn: () => apiClient.home.seedDemoContent(),
    onSuccess: async (started) => {
      if (started.runId) {
        setWatchedRunId(started.runId)
        await queryClient.cancelQueries({ queryKey: queryKeys.demoContentLatest })
        queryClient.setQueryData(queryKeys.demoContentLatest, started)
      }
    },
  })
  const latestRun = useLatestDemoRun()

  const latestData = latestRun.data
  if (latestData?.runId && isDemoRunActive(latestData) && latestData.runId !== watchedRunId) {
    setWatchedRunId(latestData.runId)
  }

  const refused = seedMutation.data?.runId === null ? seedMutation.data : undefined
  const latest =
    latestData &&
    latestData.state !== 'none' &&
    (latestData.state !== 'succeeded' || latestData.runId === watchedRunId)
      ? latestData
      : undefined
  const status = refused ?? latest
  const running = seedMutation.isPending || isDemoRunActive(status)

  return (
    <Stack spacing={2}>
      <Typography variant="h6">Demo content</Typography>
      <Typography variant="body2" color="textSecondary">
        Seed the demonstration rooms, scenes, automations, and dashboards into this household. Useful if you
        onboarded while the device simulator was unavailable, or skipped onboarding. This installs the
        virtual-devices plugin when it is missing and is safe to run repeatedly — existing content is reused,
        not duplicated.
      </Typography>

      {seedMutation.isError ? (
        <Alert severity="error">
          {seedMutation.error instanceof Error
            ? seedMutation.error.message
            : String(seedMutation.error)}
        </Alert>
      ) : null}
      {status ? <DemoContentRunStatus status={status} showRetryHint={false} /> : null}

      <Box>
        <Button
          variant="outlined"
          disabled={running}
          onClick={() => seedMutation.mutate()}
          data-testid="seed-demo-content-button"
        >
          {running ? 'Seeding…' : 'Seed demo content'}
        </Button>
      </Box>
    </Stack>
  )
}

function homeFormValidity(
  timeZoneId: string,
  latitude: number | null,
  longitude: number | null,
  radiusMeters: number | null,
) {
  const noLocation = latitude === null && longitude === null
  const latNum = latitude ?? Number.NaN
  const lonNum = longitude ?? Number.NaN
  const radiusNum = radiusMeters ?? Number.NaN
  const latValid = Number.isFinite(latNum) && latNum >= -90 && latNum <= 90
  const lonValid = Number.isFinite(lonNum) && lonNum >= -180 && lonNum <= 180
  const radiusValid = Number.isFinite(radiusNum) && radiusNum > 0
  const halfLocation = (latitude === null) !== (longitude === null)
  const formValid = timeZoneId.trim().length > 0 && (noLocation || (latValid && lonValid)) && radiusValid
  return { noLocation, latNum, lonNum, radiusNum, latValid, lonValid, radiusValid, halfLocation, formValid }
}

function renderManagedIdentityFields(home: HomeResponse) {
  return (
  <>
    <ManagedTextField label="Name" value={home.name} size="small" data-testid="home-name-input" />
    <Box sx={{ display: 'flex', gap: 1 }}>
      <ManagedTextField
        label="Locale"
        value={home.locale ?? ''}
        placeholder="Not declared"
        size="small"
        sx={{ flex: 1 }}
        slotProps={{ inputLabel: { shrink: true } }}
        data-testid="home-locale-input"
      />
      <ManagedTextField
        label="Currency"
        value={home.currency ?? ''}
        placeholder="Not declared"
        size="small"
        sx={{ flex: 1 }}
        slotProps={{ inputLabel: { shrink: true } }}
        data-testid="home-currency-input"
      />
    </Box>
  </>
  )
}

interface CoordinatesProps {
  latitude: number | null
  longitude: number | null
  halfLocation: boolean
  readOnly: boolean
  geoLocating: boolean
  onLatitude: (value: number | null) => void
  onLongitude: (value: number | null) => void
  onUseMyLocation: () => void
}

function renderCoordinates(props: CoordinatesProps) {
  const { latitude, longitude, halfLocation, readOnly, geoLocating, onLatitude, onLongitude, onUseMyLocation } = props
  return (
  <Box>
    <Typography variant="body2" color="textSecondary" sx={{ mb: 1 }}>
      Home coordinates (needed for sun triggers and for phones to tell whether someone is home)
    </Typography>
    <Box sx={{ display: 'flex', flexDirection: 'row', gap: 1, alignItems: 'flex-start' }}>
      <DecimalField
        label="Latitude"
        value={latitude}
        onChange={onLatitude}
        size="small"
        min={-90}
        max={90}
        error={halfLocation && latitude === null}
        helperText={halfLocation && latitude === null ? 'Enter both, or clear both.' : 'e.g. 52.2297'}
        sx={{ flex: 1 }}
        data-testid="home-latitude-input"
      />
      <DecimalField
        label="Longitude"
        value={longitude}
        onChange={onLongitude}
        size="small"
        min={-180}
        max={180}
        error={halfLocation && longitude === null}
        helperText={halfLocation && longitude === null ? 'Enter both, or clear both.' : 'e.g. 21.0122'}
        sx={{ flex: 1 }}
        data-testid="home-longitude-input"
      />
      <Tooltip title="Use my current location">
        <span>
          <IconButton
            onClick={onUseMyLocation}
            disabled={readOnly || geoLocating || !('geolocation' in navigator)}
            size="small"
            sx={{ mt: 0.5 }}
            aria-label="Use my location"
          >
            {geoLocating ? <CircularProgress size={18} /> : <MyLocationIcon fontSize="small" />}
          </IconButton>
        </span>
      </Tooltip>
    </Box>
  </Box>
  )
}

interface LocationPickerProps {
  latValid: boolean
  lonValid: boolean
  latNum: number
  lonNum: number
  radiusValid: boolean
  radiusNum: number
  readOnly: boolean
  onPick: (picked: { latitude: number; longitude: number }) => void
}

function renderLocationPicker(props: LocationPickerProps) {
  const { latValid, lonValid, latNum, lonNum, radiusValid, radiusNum, readOnly, onPick } = props
  return (
  <Suspense
    fallback={
      <Box sx={{ display: 'flex', justifyContent: 'center', py: 3 }}>
        <CircularProgress size={24} />
      </Box>
    }
  >
    <LazyLocationPicker
      value={{
        latitude: latValid ? latNum : null,
        longitude: lonValid ? lonNum : null,
      }}
      onChange={(picked) => {
        if (readOnly) return
        onPick(picked)
      }}
      showRadius
      radiusMeters={radiusValid ? radiusNum : null}
      height={360}
      readOnly={readOnly}
    />
  </Suspense>
  )
}

function renderSettingsFeedback(
  showMissingLocation: boolean,
  geoError: string | null,
  saveMutation: { isError: boolean; isSuccess: boolean; error: unknown },
) {
  return (
    <>
    {showMissingLocation ? (
      <Alert severity="info" data-testid="home-location-missing">
        The home has no location. Sun triggers never fire, and phones cannot tell whether someone is home, until
        you set one.
      </Alert>
    ) : null}
    {geoError ? <Alert severity="warning">{geoError}</Alert> : null}
    {saveMutation.isError ? (
      <Alert severity="error">
        {saveMutation.error instanceof Error
          ? saveMutation.error.message
          : String(saveMutation.error)}
      </Alert>
    ) : null}
    {saveMutation.isSuccess ? <Alert severity="success">Home settings saved.</Alert> : null}
    </>
  )
}

function HomeSettingsForm({ home, readOnly }: { home: HomeResponse; readOnly: boolean }) {
  const queryClient = useQueryClient()

  const [timeZoneId, setTimeZoneId] = useState(home.timeZoneId)
  const [latitude, setLatitude] = useState<number | null>(home.latitude)
  const [longitude, setLongitude] = useState<number | null>(home.longitude)
  const [radiusMeters, setRadiusMeters] = useState<number | null>(home.radiusMeters)
  const [geoLocating, setGeoLocating] = useState(false)
  const [geoError, setGeoError] = useState<string | null>(null)

  const timeZoneOptions = useMemo(() => getBrowserTimeZones(), [])

  const saveMutation = useMutation({
    mutationFn: () =>
      apiClient.home.updateSettings({
        timeZoneId: timeZoneId.trim(),
        latitude,
        longitude,
        radiusMeters: radiusMeters ?? Number.NaN,
      }),
    onSuccess: (data) => {
      queryClient.setQueryData(queryKeys.home, data)
    },
  })

  function handleUseMyLocation() {
    if (!navigator.geolocation) return
    setGeoLocating(true)
    setGeoError(null)
    navigator.geolocation.getCurrentPosition(
      (pos) => {
        setLatitude(Number(pos.coords.latitude.toFixed(6)))
        setLongitude(Number(pos.coords.longitude.toFixed(6)))
        setGeoLocating(false)
      },
      () => {
        setGeoLocating(false)
        setGeoError('Could not read your location — enter the coordinates manually.')
      },
    )
  }

  const decimalGuard = useDecimalGuard()
  const { noLocation, latNum, lonNum, radiusNum, latValid, lonValid, radiusValid, halfLocation, formValid } =
    homeFormValidity(timeZoneId, latitude, longitude, radiusMeters)
  const locationNotDeclared = readOnly && (home.latitude === null || home.longitude === null)

  return (
    <DecimalGuardContext value={decimalGuard.registry}>
      <ManagedSection managed={readOnly}>
      <Stack spacing={2}>
        {readOnly ? renderManagedIdentityFields(home) : null}
        <Autocomplete
          freeSolo
          readOnly={readOnly}
          options={timeZoneOptions}
          value={timeZoneId}
          onChange={(_, newValue) => setTimeZoneId(newValue ?? '')}
          onInputChange={(_, newValue) => setTimeZoneId(newValue)}
          renderInput={(params) => (
            <ManagedTextField
              {...params}
              label="Time zone"
              size="small"
              required
              helperText="IANA time zone id, e.g. Europe/Warsaw or America/New_York."
              data-testid="home-timezone-input"
            />
          )}
        />

        {locationNotDeclared ? (
          <Alert severity="info">
            Location not set by the deployment. Sun triggers never fire, and phones cannot tell whether someone is
            home, until the deployment configuration declares the home&apos;s latitude and longitude.
          </Alert>
        ) : (
          renderCoordinates({
            latitude,
            longitude,
            halfLocation,
            readOnly,
            geoLocating,
            onLatitude: setLatitude,
            onLongitude: setLongitude,
            onUseMyLocation: handleUseMyLocation,
          })
        )}

        <DecimalField
          label="Geofence radius (meters)"
          value={radiusMeters}
          onChange={setRadiusMeters}
          size="small"
          error={Number.isFinite(radiusNum) && !radiusValid}
          helperText="Default home geofence radius. Must be greater than 0."
          data-testid="home-radius-input"
        />

        {locationNotDeclared
          ? null
          : renderLocationPicker({
              latValid,
              lonValid,
              latNum,
              lonNum,
              radiusValid,
              radiusNum,
              readOnly,
              onPick: (picked) => {
                setLatitude(Number(picked.latitude.toFixed(6)))
                setLongitude(Number(picked.longitude.toFixed(6)))
              },
            })}

        {renderSettingsFeedback(!readOnly && noLocation, geoError, saveMutation)}

        {readOnly ? null : (
          <Box>
            <Button
              variant="contained"
              disabled={!formValid || decimalGuard.blocked || saveMutation.isPending}
              onClick={() => saveMutation.mutate()}
              data-testid="home-settings-save-button"
            >
              {saveMutation.isPending ? 'Saving…' : 'Save'}
            </Button>
          </Box>
        )}
      </Stack>
      </ManagedSection>
    </DecimalGuardContext>
  )
}
