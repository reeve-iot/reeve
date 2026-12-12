import { useEffect, useRef, useState } from 'react'
import { useMutation, useQuery } from '@tanstack/react-query'
import Alert from '@mui/material/Alert'
import Box from '@mui/material/Box'
import Button from '@mui/material/Button'
import CircularProgress from '@mui/material/CircularProgress'
import Collapse from '@mui/material/Collapse'
import Divider from '@mui/material/Divider'
import FormControlLabel from '@mui/material/FormControlLabel'
import Stack from '@mui/material/Stack'
import Switch from '@mui/material/Switch'
import ToggleButton from '@mui/material/ToggleButton'
import ToggleButtonGroup from '@mui/material/ToggleButtonGroup'
import Typography from '@mui/material/Typography'
import { apiClient } from '../../../lib/api'
import { queryClient } from '../../../lib/queryClient'
import { queryKeys } from '../../../lib/queryKeys'
import { DiscoveredCandidateCard } from './DiscoveredCandidateCard'
import { formatTimestamp } from '../../../lib/formatDate'

const POLL_INTERVAL_MS = 30_000

interface DiscoveredDevicesSectionProps {
  onConfigureWithPlugin?: (pluginTypeId: string, prefillConfig: Record<string, string> | null | undefined) => void
  hideIntro?: boolean
}

function emptyCandidatesNotice(totalCount: number, matchFilter: 'matched' | 'all', showAll: () => void) {
  if (totalCount > 0 && matchFilter === 'matched') {
    return (
      <Box sx={{ py: 3, textAlign: 'center' }}>
        <Typography variant="body2" color="textSecondary" sx={{ fontWeight: 600 }}>
          No devices match a known plugin yet
        </Typography>
        <Typography variant="body2" color="textSecondary">
          {totalCount} device{totalCount === 1 ? '' : 's'} found, but none are
          claimed by an installed plugin. Switch to All to see them.
        </Typography>
        <Button
          variant="outlined"
          size="small"
          sx={{ mt: 1.5 }}
          onClick={showAll}
        >
          Show all
        </Button>
      </Box>
    )
  }
  return (
    <Box sx={{ py: 3, textAlign: 'center' }}>
      <Typography variant="body2" color="textSecondary" sx={{ fontWeight: 600 }}>
        No discovered devices
      </Typography>
      <Typography variant="body2" color="textSecondary">
        Trigger a scan to search for devices on your local network.
      </Typography>
    </Box>
  )
}

export function DiscoveredDevicesSection({ onConfigureWithPlugin, hideIntro = false }: DiscoveredDevicesSectionProps) {
  const [showDismissed, setShowDismissed] = useState(false)
  const [matchFilter, setMatchFilter] = useState<'matched' | 'all'>('matched')
  const [scanFeedback, setScanFeedback] = useState<string | null>(null)
  const [dismissingIds, setDismissingIds] = useState<Set<string>>(new Set())

  const candidatesQuery = useQuery({
    queryKey: queryKeys.discoveryCandidates({ dismissed: showDismissed }),
    queryFn: ({ signal }) =>
      apiClient.discovery.getCandidates({ dismissed: showDismissed }, signal),
    refetchInterval: POLL_INTERVAL_MS,
  })

  const scanMutation = useMutation({
    mutationFn: () => apiClient.discovery.triggerScan(),
    onSuccess: (response) => {
      const at = formatTimestamp(response.acceptedAtUtc, { variant: 'time', fallback: '' })
      setScanFeedback(`Scan accepted at ${at}. Results will appear within the next refresh.`)
      setTimeout(() => {
        void queryClient.invalidateQueries({ queryKey: queryKeys.discoveryCandidates() })
      }, 2000)
    },
    onError: (error) => {
      setScanFeedback(`Scan failed: ${error instanceof Error ? error.message : 'Unknown error'}`)
    },
  })

  const dismissMutation = useMutation({
    mutationFn: (id: string) => apiClient.discovery.dismissCandidate(id),
    onMutate: (id) => {
      setDismissingIds((prev) => new Set(prev).add(id))
    },
    onSettled: (_, __, id) => {
      setDismissingIds((prev) => {
        const next = new Set(prev)
        next.delete(id)
        return next
      })
    },
    onSuccess: () => {
      void queryClient.invalidateQueries({ queryKey: queryKeys.discoveryCandidates() })
    },
  })

  const feedbackTimerRef = useRef<ReturnType<typeof setTimeout> | null>(null)
  useEffect(() => {
    if (scanFeedback) {
      if (feedbackTimerRef.current) clearTimeout(feedbackTimerRef.current)
      feedbackTimerRef.current = setTimeout(() => setScanFeedback(null), 10_000)
    }
    return () => {
      if (feedbackTimerRef.current) clearTimeout(feedbackTimerRef.current)
    }
  }, [scanFeedback])

  const allCandidates = candidatesQuery.data ?? []
  const candidates =
    matchFilter === 'matched'
      ? allCandidates.filter((c) => c.suggestedPluginTypeId != null)
      : allCandidates

  return (
    <Stack spacing={2} data-testid="discovered-devices-section">
      <Box sx={{ display: 'flex', alignItems: 'center', justifyContent: hideIntro ? 'flex-end' : 'space-between', flexWrap: 'wrap', gap: 1 }}>
        {!hideIntro && (
          <Box>
            <Typography variant="overline" color="primary" sx={{ fontWeight: 600, display: 'block' }}>
              Discovered devices
            </Typography>
            <Typography variant="h6" sx={{ fontWeight: 600 }}>
              Devices found on your network that have not yet been added as integrations.
            </Typography>
          </Box>
        )}
        <Stack direction="row" spacing={1} sx={{ alignItems: 'center', flexWrap: 'wrap' }}>
          <FormControlLabel
            control={
              <Switch
                size="small"
                checked={showDismissed}
                onChange={(e) => setShowDismissed(e.target.checked)}
              />
            }
            label={<Typography variant="body2">Show dismissed</Typography>}
          />
          <ToggleButtonGroup
            size="small"
            exclusive
            value={matchFilter}
            onChange={(_e, v) => { if (v) setMatchFilter(v) }}
            aria-label="Match filter"
          >
            <ToggleButton value="matched">Matched</ToggleButton>
            <ToggleButton value="all">All</ToggleButton>
          </ToggleButtonGroup>
          <Button
            variant="outlined"
            size="small"
            onClick={() => scanMutation.mutate()}
            disabled={scanMutation.isPending}
            startIcon={scanMutation.isPending ? <CircularProgress size={14} /> : undefined}
          >
            Scan now
          </Button>
        </Stack>
      </Box>

      <Collapse in={Boolean(scanFeedback)}>
        <Alert
          severity={scanMutation.isError ? 'error' : 'info'}
          onClose={() => setScanFeedback(null)}
        >
          {scanFeedback}
        </Alert>
      </Collapse>

      {candidatesQuery.error ? (
        <Alert severity="error">{candidatesQuery.error.message}</Alert>
      ) : null}

      {candidatesQuery.isLoading ? (
        <Box sx={{ display: 'flex', justifyContent: 'center', py: 3 }}>
          <CircularProgress size={24} />
        </Box>
      ) : candidates.length === 0 ? (
        emptyCandidatesNotice(allCandidates.length, matchFilter, () => setMatchFilter('all'))
      ) : (
        <Stack spacing={2} divider={<Divider />}>
          {candidates.map((candidate) => (
            <DiscoveredCandidateCard
              key={candidate.id}
              candidate={candidate}
              onDismiss={(id) => dismissMutation.mutate(id)}
              isDismissing={dismissingIds.has(candidate.id)}
              onConfigureWithPlugin={onConfigureWithPlugin}
            />
          ))}
        </Stack>
      )}
    </Stack>
  )
}
