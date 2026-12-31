import Alert from '@mui/material/Alert'
import Box from '@mui/material/Box'
import CircularProgress from '@mui/material/CircularProgress'
import LinearProgress from '@mui/material/LinearProgress'
import MuiLink from '@mui/material/Link'
import Typography from '@mui/material/Typography'
import type { SvgIconComponent } from '@mui/icons-material'
import PowerOffOutlined from '@mui/icons-material/PowerOffOutlined'
import EventBusyOutlined from '@mui/icons-material/EventBusyOutlined'
import InsightsOutlined from '@mui/icons-material/InsightsOutlined'
import { useQuery } from '@tanstack/react-query'
import { useMemo } from 'react'
import { Link as RouterLink } from 'react-router-dom'

import { contentWidthSx } from '../../components/contentWidth'
import { PageHeader } from '../../components/PageHeader'
import { apiClient } from '../../lib/api'
import { useBasicUnavailableSet } from '../devices/basic/basicAvailability'
import { formatCanonicalNumber } from '../devices/controls/capabilityRendering'
import {
  batchSeries,
  ENERGY_STATISTICS_METRICS,
  homeMidnightIso,
  summariseCurrentDraw,
  sumEnergyRowsWattHours,
  topCurrentDrawConsumers,
} from './energyOverviewModel'
import { basicTypedDevicesQueryOptions } from '../devices/typedDevicesQuery'
import { useMainMeters } from './useMainMeters'
import { useHomeTimeZone } from '../home/useHomeTimeZone'
import { useHasAnyPermission } from '../auth/authStore'
import { countedSentences, type CountedSentences } from './countedSentences'

const UTILITY_METERS_PATH = '/app/utility/meters'
const UTILITY_METERS_LINK_LABEL = 'Open Utility meters'

const PAGE_TITLE = 'Energy'
const PAGE_SUBTITLE = 'What your home draws now and has used today.'
const CURRENT_DRAW_LABEL = 'Current draw'
const USED_TODAY_LABEL = 'Used today'
const TOP_CONSUMERS_LABEL = 'Top consumers'

const NO_POWER_LABEL = 'No power reporting yet.'
const NO_ENERGY_LABEL = 'No energy use recorded today.'
const NO_READINGS_LABEL = 'No energy readings yet.'

const CURRENT_DRAW_ERROR_LABEL = 'Current draw could not be loaded.'
const USED_TODAY_ERROR_LABEL = 'Energy use for today could not be loaded.'
const PAGE_ERROR_LABEL = 'Energy data could not be loaded.'

const NO_READINGS_HEADING = 'No energy data'

const CURRENT_DRAW_LOADING_LABEL = 'Loading current draw'
const USED_TODAY_LOADING_LABEL = 'Loading energy use'
const PAGE_LOADING_LABEL = 'Loading energy'

const WATT_UNIT = 'watt'
const WATT_HOUR_UNIT = 'watt_hour'

export function BasicEnergyOverview() {
  const devicesQuery = useQuery(basicTypedDevicesQueryOptions)
  const devices = useMemo(
    () => (devicesQuery.data ?? []).filter((device) => device.effectiveAccess.canView),
    [devicesQuery.data],
  )

  const unavailableDeviceIds = useBasicUnavailableSet(devices)
  const electricity = useMainMeters(devices, unavailableDeviceIds)
  const currentDraw = useMemo(
    () => summariseCurrentDraw(devices, unavailableDeviceIds, electricity.draw, electricity.mains),
    [devices, unavailableDeviceIds, electricity.draw, electricity.mains],
  )
  const topConsumers = useMemo(
    () => topCurrentDrawConsumers(currentDraw.consumers, electricity.mains),
    [currentDraw.consumers, electricity.mains],
  )

  const energySeries = electricity.use?.readings ?? []
  const seriesFingerprint = energySeries.map((reading) => `${reading.deviceId}:${reading.property}`).join('|')

  const { timeZone: homeZone, isPending: homeZonePending } = useHomeTimeZone()
  const energySeriesReady = energySeries.length > 0
  const usedTodayEnabled = energySeriesReady && !homeZonePending
  const usedTodayQuery = useQuery({
    queryKey: ['basic-energy', 'used-today', seriesFingerprint, homeZone ?? ''] as const,
    enabled: usedTodayEnabled,
    retry: false,
    refetchInterval: 60_000,
    queryFn: async () => {
      const now = new Date()
      const fromUtc = homeMidnightIso(now, homeZone)
      const toUtc = now.toISOString()
      const responses = await Promise.all(
        batchSeries(energySeries).map((batch) =>
          apiClient.analytics.getStatistics({
            fromUtc,
            toUtc,
            series: batch.map((reading) => ({
              deviceId: reading.deviceId,
              metricName: reading.property,
            })),
            metrics: [...ENERGY_STATISTICS_METRICS],
          }),
        ),
      )
      return sumEnergyRowsWattHours(responses.flatMap((response) => response.rows))
    },
  })

  const drawLoading = devicesQuery.isPending || electricity.isPending
  const drawError = devicesQuery.isLoadingError || electricity.isError
  const drawWatts = drawLoading || drawError ? null : currentDraw.totalWatts
  const drawAbsent = !drawLoading && !drawError && drawWatts === null

  const energyLoading =
    electricity.isPending || (energySeriesReady && (homeZonePending || usedTodayQuery.isPending))
  const energyError = electricity.isError || usedTodayQuery.isError
  const energyWattHours = energyLoading || energyError ? null : (usedTodayQuery.data ?? null)
  const energyAbsent = !energyLoading && !energyError && energyWattHours === null

  const drawSentences = drawWatts === null || electricity.draw === null ? null : countedSentences(electricity.draw)
  const useSentences = energyWattHours === null || electricity.use === null ? null : countedSentences(electricity.use)
  const sharedSentences =
    drawSentences !== null &&
    useSentences !== null &&
    drawSentences.counted === useSentences.counted &&
    drawSentences.advice === useSentences.advice
      ? drawSentences
      : null

  const pageLoading = drawLoading && energyLoading
  const pageError = drawError && energyError
  const bothAbsent = drawAbsent && energyAbsent

  return (
    <Box sx={(theme) => ({ p: theme.reeve.space.page, ...contentWidthSx(theme) })}>
      <Box sx={{ mb: 3 }}>
        <PageHeader title={PAGE_TITLE} subtitle={PAGE_SUBTITLE} />
      </Box>

      {pageLoading && (
        <Box sx={{ display: 'flex', justifyContent: 'center', py: 6 }}>
          <CircularProgress aria-label={PAGE_LOADING_LABEL} />
        </Box>
      )}

      {pageError && <Alert severity="error">{PAGE_ERROR_LABEL}</Alert>}

      {!pageLoading && !pageError && (
        <>
          <Box
            sx={{
              display: 'grid',
              gap: 2,
              gridTemplateColumns: { xs: '1fr', sm: '1fr 1fr' },
              mb: sharedSentences === null ? 3 : 1,
            }}
          >
            <Box>
              <Box data-testid="basic-energy-current-draw">
                <Typography id={CURRENT_DRAW_LABEL_ID} variant="body2" color="textSecondary">
                  {CURRENT_DRAW_LABEL}
                </Typography>
                {drawLoading && <CircularProgress size={24} aria-label={CURRENT_DRAW_LOADING_LABEL} />}
                {drawError && (
                  <Typography variant="body2" color="errorText">
                    {CURRENT_DRAW_ERROR_LABEL}
                  </Typography>
                )}
                {drawWatts !== null && (
                  <Typography variant="h4" component="p" sx={{ fontWeight: 700 }}>
                    {formatCanonicalNumber(drawWatts, WATT_UNIT)}
                  </Typography>
                )}
                {drawAbsent && !bothAbsent && (
                  <AbsenceLine
                    icon={PowerOffOutlined}
                    copy={NO_POWER_LABEL}
                    headingId={CURRENT_DRAW_LABEL_ID}
                  />
                )}
              </Box>
              {sharedSentences === null && drawSentences !== null && (
                <CountedCaption sentences={drawSentences} />
              )}
            </Box>

            <Box>
              <Box data-testid="basic-energy-used-today">
                <Typography id={USED_TODAY_LABEL_ID} variant="body2" color="textSecondary">
                  {USED_TODAY_LABEL}
                </Typography>
                {energyLoading && <CircularProgress size={24} aria-label={USED_TODAY_LOADING_LABEL} />}
                {energyError && (
                  <Typography variant="body2" color="errorText">
                    {USED_TODAY_ERROR_LABEL}
                  </Typography>
                )}
                {energyWattHours !== null && (
                  <Typography variant="h4" component="p" sx={{ fontWeight: 700 }}>
                    {formatCanonicalNumber(energyWattHours, WATT_HOUR_UNIT)}
                  </Typography>
                )}
                {energyAbsent && !bothAbsent && (
                  <AbsenceLine
                    icon={EventBusyOutlined}
                    copy={NO_ENERGY_LABEL}
                    headingId={USED_TODAY_LABEL_ID}
                  />
                )}
              </Box>
              {sharedSentences === null && useSentences !== null && <CountedCaption sentences={useSentences} />}
            </Box>
          </Box>

          {sharedSentences !== null && (
            <Box sx={{ mb: 3 }}>
              <CountedCaption sentences={sharedSentences} />
            </Box>
          )}

          {bothAbsent && (
            <Box
              role="status"
              aria-labelledby={NO_READINGS_HEADING_ID}
              data-testid="basic-energy-absence"
              sx={{
                display: 'flex',
                flexDirection: 'column',
                alignItems: 'center',
                textAlign: 'center',
                gap: 0.5,
                py: 4,
              }}
            >
              <InsightsOutlined aria-hidden fontSize="large" sx={{ color: 'text.disabled' }} />
              <Typography
                id={NO_READINGS_HEADING_ID}
                variant="subtitle1"
                component="h2"
                sx={{ fontWeight: 600 }}
              >
                {NO_READINGS_HEADING}
              </Typography>
              <Typography variant="body2" color="textSecondary">
                {NO_READINGS_LABEL}
              </Typography>
            </Box>
          )}

          {topConsumers.length > 0 && (
            <Box
              component="section"
              aria-labelledby={TOP_CONSUMERS_LABEL_ID}
              data-testid="basic-energy-top-consumers"
            >
              <Typography
                id={TOP_CONSUMERS_LABEL_ID}
                variant="subtitle1"
                component="h2"
                sx={{ fontWeight: 600, mb: 1 }}
              >
                {TOP_CONSUMERS_LABEL}
              </Typography>
              <Box
                component="ul"
                aria-labelledby={TOP_CONSUMERS_LABEL_ID}
                role="list"
                sx={{ listStyle: 'none', m: 0, p: 0 }}
              >
                {topConsumers.map((consumer) => (
                  <Box
                    component="li"
                    role="listitem"
                    key={consumer.deviceId}
                    data-testid="basic-energy-consumer"
                    sx={{ mb: 1.5 }}
                  >
                    <Box sx={{ display: 'flex', justifyContent: 'space-between', gap: 2 }}>
                      <Typography variant="body2">{consumer.friendlyName}</Typography>
                      <Typography variant="body2" sx={{ fontWeight: 600 }}>
                        {formatCanonicalNumber(consumer.watts, WATT_UNIT)}
                      </Typography>
                    </Box>
                    <LinearProgress
                      variant="determinate"
                      aria-hidden
                      value={barPercent(consumer.watts, topConsumers[0]?.watts ?? 0)}
                      sx={(theme) => ({ height: 8, borderRadius: theme.reeve.radius.surface })}
                    />
                  </Box>
                ))}
              </Box>
            </Box>
          )}
        </>
      )}
    </Box>
  )
}

function CountedCaption({ sentences }: { sentences: CountedSentences }) {
  const canManageMeters = useHasAnyPermission('utility.manage')
  return (
    <Box data-testid="basic-energy-counted">
      <Typography variant="caption" component="p" color="textSecondary">
        {sentences.counted}
      </Typography>
      {sentences.advice !== null && (
        <Typography variant="caption" component="p" color="textSecondary">
          {sentences.advice}
          {canManageMeters && (
            <>
              {' '}
              <MuiLink component={RouterLink} to={UTILITY_METERS_PATH}>
                {UTILITY_METERS_LINK_LABEL}
              </MuiLink>
            </>
          )}
        </Typography>
      )}
    </Box>
  )
}

function barPercent(watts: number, maxWatts: number): number {
  if (!(maxWatts > 0)) return 0
  return Math.min(100, (watts / maxWatts) * 100)
}

const CURRENT_DRAW_LABEL_ID = 'basic-energy-current-draw-label'
const USED_TODAY_LABEL_ID = 'basic-energy-used-today-label'
const TOP_CONSUMERS_LABEL_ID = 'basic-energy-top-consumers-label'
const NO_READINGS_HEADING_ID = 'basic-energy-absence-heading'

function AbsenceLine({
  icon: Icon,
  copy,
  headingId,
}: {
  icon: SvgIconComponent
  copy: string
  headingId: string
}) {
  return (
    <Box
      role="status"
      aria-labelledby={headingId}
      data-testid="basic-energy-absence-line"
      sx={{ display: 'flex', alignItems: 'center', gap: 0.75 }}
    >
      <Icon aria-hidden fontSize="small" sx={{ color: 'text.disabled' }} />
      <Typography variant="body2" color="textSecondary">
        {copy}
      </Typography>
    </Box>
  )
}
