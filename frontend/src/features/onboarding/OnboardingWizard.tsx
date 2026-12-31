import { Suspense, useState } from 'react'
import { useNavigate } from 'react-router-dom'
import { useQuery, useQueryClient } from '@tanstack/react-query'
import Alert from '@mui/material/Alert'
import Box from '@mui/material/Box'
import Button from '@mui/material/Button'
import Card from '@mui/material/Card'
import CardContent from '@mui/material/CardContent'
import CardActionArea from '@mui/material/CardActionArea'
import CircularProgress from '@mui/material/CircularProgress'
import Collapse from '@mui/material/Collapse'
import Dialog from '@mui/material/Dialog'
import DialogContent from '@mui/material/DialogContent'
import DialogTitle from '@mui/material/DialogTitle'
import MuiLink from '@mui/material/Link'
import Step from '@mui/material/Step'
import StepLabel from '@mui/material/StepLabel'
import Stepper from '@mui/material/Stepper'
import TextField from '@mui/material/TextField'
import Typography from '@mui/material/Typography'
import Stack from '@mui/material/Stack'
import Tooltip from '@mui/material/Tooltip'
import IconButton from '@mui/material/IconButton'
import MyLocationIcon from '@mui/icons-material/MyLocation'
import { apiClient } from '../../lib/api'
import { ApiError } from '../../lib/http'
import { isFeatureManagedCode } from '../../lib/apiErrors'
import { queryKeys } from '../../lib/queryKeys'
import { useHasAnyPermission, useIsFeatureManaged } from '../auth/authStore'
import { featureKeys } from '../../contracts/featureKeys'
import { LazyLocationPicker } from '../location/LazyLocationPicker'
import type { DemoContentPreflightResponse, DemoContentSeedStatusResponse, OnboardingStatusResponse } from '../../contracts/generated/ops'
import { ReeveMark } from '../../components/ReeveMark'
import { PoolBlockerNotice } from './PoolBlockerNotice'
import { WORKLOAD_SETTINGS_PATH } from '../workloads/workloadSettingsPath'
import { DecimalField } from '../../components/DecimalField'
import { DecimalGuardContext, useDecimalGuard } from '../../lib/decimalGuard'

interface OnboardingWizardProps {
  serverSuggestions: OnboardingStatusResponse
  onClose: () => void
  onToast?: (message: string) => void
  onDemoStarted?: (status: DemoContentSeedStatusResponse | null) => void
}

const STEPS = ['Home basics', 'First room', 'Choose start']
const MANAGED_HOME_STEPS = STEPS.slice(1)

function toCoord(value: number | null, min: number, max: number): number | null {
  return value !== null && Number.isFinite(value) && value >= min && value <= max ? value : null
}

function getBrowserLocale(): { timezone: string; locale: string } {
  try {
    const options = Intl.DateTimeFormat().resolvedOptions()
    return {
      timezone: options.timeZone || '',
      locale: options.locale || '',
    }
  } catch {
    return { timezone: '', locale: '' }
  }
}

const PLUGIN_POOLS_PATH = '/app/admin/plugin-pools'

const DEMO_PREFLIGHT_RECHECK_MS = 5_000

interface CompletionInputs {
  homeManaged: boolean
  homeName: string
  timezone: string
  locale: string
  currency: string
  canAddRoom: boolean
  firstRoomName: string
}

function buildCompletionRequest(
  inputs: CompletionInputs,
  serverSuggestions: OnboardingStatusResponse,
  choseDemo: boolean,
) {
  const { homeManaged } = inputs
  return {
    homeName: homeManaged ? undefined : inputs.homeName.trim() || undefined,
    timezone: homeManaged ? serverSuggestions.suggestedTimezone || 'Etc/UTC' : inputs.timezone,
    locale: homeManaged ? serverSuggestions.suggestedLocale || 'en-US' : inputs.locale,
    currency: homeManaged ? serverSuggestions.suggestedCurrency || 'USD' : inputs.currency,
    firstRoomName: inputs.canAddRoom ? inputs.firstRoomName.trim() || undefined : undefined,
    choseDemo,
  }
}

async function saveHomeLocation(
  latitude: number | null,
  longitude: number | null,
  onToast: ((message: string) => void) | undefined,
): Promise<void> {
  const lat = latitude ?? Number.NaN
  const lon = longitude ?? Number.NaN
  if (Number.isNaN(lat) || Number.isNaN(lon)) return
  try {
    await apiClient.home.updateLocation({ latitude: lat, longitude: lon, radiusMeters: 100 })
  } catch (err) {
    if (err instanceof ApiError && isFeatureManagedCode(err.errorCode)) {
      onToast?.('Setup complete. The home location is managed by the deployment configuration, so the one you entered was not saved.')
    } else {
      onToast?.('Setup complete, but saving your location failed. You can set it again later.')
    }
  }
}

function DemoPreflightNotices({
  preflight,
  forbidden,
  failed,
  submitting,
  onOpenPools,
  onOpenWorkloadSettings,
}: {
  preflight: DemoContentPreflightResponse | undefined
  forbidden: boolean
  failed: boolean
  submitting: boolean
  onOpenPools: () => void
  onOpenWorkloadSettings: () => void
}) {
  const blocked = preflight?.ready === false

  return (
    <>
      {blocked && preflight?.blocker ? (
        <PoolBlockerNotice preflight={preflight} disabled={submitting} onOpenPools={onOpenPools} />
      ) : null}

      {blocked && !preflight?.blocker ? (
        <Alert
          severity="warning"
          data-testid="demo-preflight-blocked"
          action={
            <Button color="inherit" size="small" onClick={onOpenWorkloadSettings} disabled={submitting}>
              Open workload settings
            </Button>
          }
        >
          Demo content cannot be deployed yet. {preflight?.reason ?? ''} Opening the workload
          settings finishes setup without demo content; you can add it later from System → Home settings.
        </Alert>
      ) : null}

      {forbidden ? (
        <Alert severity="info" data-testid="demo-preflight-forbidden">
          Your account cannot add demo content: that needs the permission to manage the home. An
          administrator can add it later from System → Home settings.
        </Alert>
      ) : null}

      {failed && !forbidden && !blocked ? (
        <Alert severity="info" data-testid="demo-preflight-unknown">
          Could not check whether demo content can be deployed. If it cannot, the reason is shown once
          setup finishes.
        </Alert>
      ) : null}
    </>
  )
}

export function OnboardingWizard({ serverSuggestions, onClose, onToast, onDemoStarted }: OnboardingWizardProps) {
  const navigate = useNavigate()
  const queryClient = useQueryClient()

  const browserLocale = getBrowserLocale()

  const [homeName, setHomeName] = useState('')
  const [timezone, setTimezone] = useState(browserLocale.timezone || serverSuggestions.suggestedTimezone)
  const [locale, setLocale] = useState(
    serverSuggestions.suggestedLocale || browserLocale.locale || 'en-US',
  )
  const [currency, setCurrency] = useState(serverSuggestions.suggestedCurrency)
  const [latitude, setLatitude] = useState<number | null>(null)
  const [longitude, setLongitude] = useState<number | null>(null)
  const decimalGuard = useDecimalGuard()
  const [showMap, setShowMap] = useState(false)
  const [geoLocating, setGeoLocating] = useState(false)
  const [firstRoomName, setFirstRoomName] = useState('')
  const [requestedStep, setRequestedStep] = useState(0)
  const homeManaged = useIsFeatureManaged(featureKeys.home)
  const canAddRoom = useHasAnyPermission('rooms.manage')
  const steps = homeManaged ? MANAGED_HOME_STEPS : STEPS
  const firstStep = homeManaged ? 1 : 0
  const activeStep = Math.max(requestedStep, firstStep)
  const activeStepIndex = activeStep - firstStep
  const [submitting, setSubmitting] = useState(false)
  const [errorMessage, setErrorMessage] = useState<string | null>(null)
  const [geoError, setGeoError] = useState<string | null>(null)

  const demoPreflight = useQuery({
    queryKey: queryKeys.onboarding.demoPreflight,
    queryFn: ({ signal }) => apiClient.users.getDemoContentPreflight(signal),
    enabled: activeStep === 2,
    retry: false,
    refetchOnWindowFocus: false,
    // A refusal can be momentary (the simulator reconnecting after a plugin restart), so ask again while it stands
    // rather than leave the demo card disabled until the step is reopened.
    refetchInterval: (query) => (query.state.data?.ready === false ? DEMO_PREFLIGHT_RECHECK_MS : false),
  })
  const demoBlocked = demoPreflight.data?.ready === false
  const demoForbidden = demoPreflight.error instanceof ApiError && demoPreflight.error.status === 403
  const demoUnavailable = demoPreflight.isPending || demoBlocked || demoForbidden

  function handleUseMyLocation() {
    if (!navigator.geolocation) return
    setGeoError(null)
    setGeoLocating(true)
    navigator.geolocation.getCurrentPosition(
      (pos) => {
        setLatitude(Number(pos.coords.latitude.toFixed(6)))
        setLongitude(Number(pos.coords.longitude.toFixed(6)))
        setGeoLocating(false)
      },
      () => {
        setGeoError('Could not get your location. Allow location access or enter the coordinates manually.')
        setGeoLocating(false)
      },
    )
  }

  async function handleSkip() {
    setSubmitting(true)
    setErrorMessage(null)
    try {
      await apiClient.users.skipOnboarding()
      await queryClient.invalidateQueries({ queryKey: queryKeys.onboarding.status })
      onClose()
    } catch (err) {
      setErrorMessage(err instanceof ApiError ? err.message : 'Could not skip setup. Please try again.')
    } finally {
      setSubmitting(false)
    }
  }

  async function handleComplete(choseDemo: boolean, navigateTo?: string) {
    setSubmitting(true)
    setErrorMessage(null)
    try {
      let demoSeed: DemoContentSeedStatusResponse | null = null
      try {
        const result = await apiClient.users.completeOnboarding(
          buildCompletionRequest(
            { homeManaged, homeName, timezone, locale, currency, canAddRoom, firstRoomName },
            serverSuggestions,
            choseDemo,
          ),
        )
        demoSeed = result.demoSeed ?? null
      } catch (err) {
        setErrorMessage(
          err instanceof ApiError ? err.message : 'Could not complete setup. Please check your details and try again.',
        )
        return
      }

      await saveHomeLocation(latitude, longitude, onToast)
      await queryClient.invalidateQueries({ queryKey: queryKeys.onboarding.status })

      if (choseDemo) {
        onDemoStarted?.(demoSeed)
      }

      onClose()

      if (navigateTo) {
        void navigate(navigateTo)
      }
    } finally {
      setSubmitting(false)
    }
  }

  function handleNext() {
    setRequestedStep(activeStep + 1)
  }

  function handleBack() {
    setRequestedStep(activeStep - 1)
  }

  return (
    <Dialog
      open
      onClose={(_event, reason) => {
        if (reason === 'backdropClick' || reason === 'escapeKeyDown') {
          return
        }
      }}
      maxWidth="sm"
      fullWidth
      slotProps={{
        paper: { sx: { borderRadius: 2 } },
        backdrop: { onClick: (e) => e.preventDefault() },
      }}
    >
      <DialogTitle sx={{ pb: 0 }}>
        <Box sx={{ display: 'flex', alignItems: 'center', gap: 1.5, color: 'primary.main', mb: 0.5 }}>
          <ReeveMark size={32} />
          <Typography variant="h5" component="div" sx={{ fontFamily: '"Spectral", serif', fontWeight: 600 }}>
            Welcome to Reeve
          </Typography>
        </Box>
        <Typography variant="body2" color="textSecondary" sx={{ mt: 0.5 }}>
          Let&apos;s set up your home in a few quick steps.
        </Typography>
      </DialogTitle>

      <DecimalGuardContext value={decimalGuard.registry}>
        <DialogContent sx={{ pt: 2 }}>
          <Stepper activeStep={activeStepIndex} sx={{ mb: 3 }}>
            {steps.map((label) => (
              <Step key={label}>
                <StepLabel>{label}</StepLabel>
              </Step>
            ))}
          </Stepper>

          {errorMessage && (
            <Alert severity="error" sx={{ mb: 2 }} onClose={() => setErrorMessage(null)}>
              {errorMessage}
            </Alert>
          )}

          {activeStep === 0 && (
            <Stack spacing={2}>
              {serverSuggestions.homeAlreadyConfigured && (
                <Alert severity="info">
                  Home settings (name and timezone) were already set by another household member.
                  They are shown here for reference — to change them, go to{' '}
                  <strong>System → Home settings</strong> after setup.
                </Alert>
              )}
              <TextField
                label="Home name (optional)"
                value={homeName}
                onChange={(e) => setHomeName(e.target.value)}
                placeholder="My home"
                fullWidth
                size="small"
                disabled={serverSuggestions.homeAlreadyConfigured}
              />
              <TextField
                label="Timezone"
                value={timezone}
                onChange={(e) => setTimezone(e.target.value)}
                fullWidth
                size="small"
                required
                helperText="E.g. Europe/Warsaw, America/New_York"
                disabled={serverSuggestions.homeAlreadyConfigured}
              />
              <TextField
                label="Locale"
                value={locale}
                onChange={(e) => setLocale(e.target.value)}
                fullWidth
                size="small"
                required
                helperText="E.g. en-US, pl-PL, de-DE"
              />
              <TextField
                label="Currency"
                value={currency}
                onChange={(e) => setCurrency(e.target.value)}
                fullWidth
                size="small"
                required
                helperText="E.g. EUR, USD, PLN"
              />

              <Box>
                <Typography variant="body2" color="textSecondary" sx={{ mb: 1 }}>
                  Home coordinates (optional — needed for geofence and sun triggers)
                </Typography>
                <Box sx={{ display: 'flex', flexDirection: 'row', gap: 1, alignItems: 'flex-start' }}>
                  <DecimalField
                    label="Latitude"
                    value={latitude}
                    onChange={setLatitude}
                    min={-90}
                    max={90}
                    size="small"
                    helperText="e.g. 52.2297"
                    sx={{ flex: 1 }}
                  />
                  <DecimalField
                    label="Longitude"
                    value={longitude}
                    onChange={setLongitude}
                    min={-180}
                    max={180}
                    size="small"
                    helperText="e.g. 21.0122"
                    sx={{ flex: 1 }}
                  />
                  <Tooltip title="Use my current location">
                    <span>
                      <IconButton
                        onClick={handleUseMyLocation}
                        disabled={geoLocating || !('geolocation' in navigator)}
                        size="small"
                        sx={{ mt: 0.5 }}
                        aria-label="Use my location"
                      >
                        {geoLocating ? <CircularProgress size={18} /> : <MyLocationIcon fontSize="small" />}
                      </IconButton>
                    </span>
                  </Tooltip>
                </Box>
                {geoError && (
                  <Alert severity="warning" sx={{ mt: 1 }}>
                    {geoError}
                  </Alert>
                )}
                <Button
                  size="small"
                  variant="text"
                  onClick={() => setShowMap((open) => !open)}
                  sx={{ mt: 0.5 }}
                >
                  {showMap ? 'Hide map' : 'Pick on map'}
                </Button>
                <Collapse in={showMap} unmountOnExit>
                  <Box sx={{ mt: 1 }}>
                    <Suspense
                      fallback={
                        <Box sx={{ display: 'flex', justifyContent: 'center', py: 3 }}>
                          <CircularProgress size={24} />
                        </Box>
                      }
                    >
                      <LazyLocationPicker
                        value={{
                          latitude: toCoord(latitude, -90, 90),
                          longitude: toCoord(longitude, -180, 180),
                        }}
                        onChange={({ latitude: lat, longitude: lon }) => {
                          setLatitude(Number(lat.toFixed(6)))
                          setLongitude(Number(lon.toFixed(6)))
                        }}
                        height={280}
                      />
                    </Suspense>
                  </Box>
                </Collapse>
              </Box>

              <Box sx={{ display: 'flex', justifyContent: 'flex-end', mt: 1 }}>
                <Button
                  variant="contained"
                  onClick={handleNext}
                  disabled={!timezone.trim() || !locale.trim() || !currency.trim() || decimalGuard.blocked}
                >
                  Continue
                </Button>
              </Box>
            </Stack>
          )}

          {activeStep === 1 && (
            <Stack spacing={2}>
              {canAddRoom ? (
                <TextField
                  label="First room name (optional)"
                  value={firstRoomName}
                  onChange={(e) => setFirstRoomName(e.target.value)}
                  placeholder="Living room"
                  fullWidth
                  size="small"
                  helperText="You can always add more rooms later."
                />
              ) : (
                <Alert severity="info" data-testid="first-room-forbidden">
                  Your account cannot add rooms: that needs the permission to manage rooms. Someone who has it can
                  add them later.
                </Alert>
              )}

              <Box sx={{ display: 'flex', justifyContent: 'space-between', alignItems: 'center', mt: 1 }}>
                <Box>
                  {homeManaged ? null : (
                    <Button variant="text" size="small" onClick={handleBack} sx={{ mr: 1 }}>
                      Back
                    </Button>
                  )}
                  <MuiLink
                    component="button"
                    variant="body2"
                    onClick={handleSkip}
                    disabled={submitting}
                    sx={{ cursor: 'pointer', verticalAlign: 'middle' }}
                  >
                    Skip setup
                  </MuiLink>
                </Box>
                <Button variant="contained" onClick={handleNext}>
                  Continue
                </Button>
              </Box>
            </Stack>
          )}

          {activeStep === 2 && (
            <Stack spacing={2}>
              <Typography variant="body2" color="textSecondary" sx={{ mb: 1 }}>
                How would you like to start?
              </Typography>

              <Card variant="outlined" sx={demoUnavailable ? { opacity: 0.6 } : { '&:hover': { borderColor: 'primary.main' } }}>
                <CardActionArea
                  onClick={() => handleComplete(true)}
                  disabled={submitting || demoUnavailable}
                  data-testid="demo-path-card"
                >
                  <CardContent>
                    <Typography variant="subtitle1" sx={{ fontWeight: 600 }}>
                      Enable demo content
                    </Typography>
                    <Typography variant="body2" color="textSecondary">
                      Adds a set of simulated, fully controllable devices to explore the interface.
                    </Typography>
                    {demoPreflight.isPending ? (
                      <Typography variant="caption" color="textSecondary" data-testid="demo-preflight-pending">
                        Checking whether demo content can be deployed…
                      </Typography>
                    ) : null}
                  </CardContent>
                </CardActionArea>
              </Card>

              <DemoPreflightNotices
                preflight={demoPreflight.data}
                forbidden={demoForbidden}
                failed={demoPreflight.isError}
                submitting={submitting}
                onOpenPools={() => handleComplete(false, PLUGIN_POOLS_PATH)}
                onOpenWorkloadSettings={() => handleComplete(false, WORKLOAD_SETTINGS_PATH)}
              />

              <Card variant="outlined" sx={{ '&:hover': { borderColor: 'primary.main' } }}>
                <CardActionArea
                  onClick={() => handleComplete(false, '/app/admin/plugins')}
                  disabled={submitting}
                  data-testid="connect-integration-card"
                >
                  <CardContent>
                    <Typography variant="subtitle1" sx={{ fontWeight: 600 }}>
                      Connect an integration
                    </Typography>
                    <Typography variant="body2" color="textSecondary">
                      Set up Zigbee2MQTT, ESPHome, or another plugin to discover real devices.
                    </Typography>
                  </CardContent>
                </CardActionArea>
              </Card>

              <Card variant="outlined" sx={{ '&:hover': { borderColor: 'primary.main' } }}>
                <CardActionArea
                  onClick={() => handleComplete(false)}
                  disabled={submitting}
                  data-testid="start-empty-card"
                >
                  <CardContent>
                    <Typography variant="subtitle1" sx={{ fontWeight: 600 }}>
                      Start empty
                    </Typography>
                    <Typography variant="body2" color="textSecondary">
                      Set everything up yourself at your own pace.
                    </Typography>
                  </CardContent>
                </CardActionArea>
              </Card>

              <Box sx={{ display: 'flex', justifyContent: 'space-between', alignItems: 'center', mt: 1 }}>
                <Box>
                  <Button variant="text" size="small" onClick={handleBack} sx={{ mr: 1 }}>
                    Back
                  </Button>
                  <MuiLink
                    component="button"
                    variant="body2"
                    onClick={handleSkip}
                    disabled={submitting}
                    sx={{ cursor: 'pointer', verticalAlign: 'middle' }}
                  >
                    Skip setup
                  </MuiLink>
                </Box>
                {submitting && <CircularProgress size={20} />}
              </Box>
            </Stack>
          )}
        </DialogContent>
      </DecimalGuardContext>
    </Dialog>
  )
}
