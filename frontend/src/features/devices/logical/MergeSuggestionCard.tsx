import Alert from '@mui/material/Alert'
import Box from '@mui/material/Box'
import Button from '@mui/material/Button'
import Card from '@mui/material/Card'
import CardContent from '@mui/material/CardContent'
import Chip from '@mui/material/Chip'
import Skeleton from '@mui/material/Skeleton'
import Typography from '@mui/material/Typography'
import { useState } from 'react'
import { CanonicalDeviceType } from '../../../contracts/capabilityAvailability'
import { type LogicalDevice, type MergeMatchKind, type MergeSuggestion } from '../../../contracts/generated/devices'
import {
  deviceLiveness,
  lastHeardAt,
  recommendedTarget,
  sourceAttribution,
  type DeviceLiveness,
} from './deviceLiveness'
import { Timestamp } from '../../../lib/Timestamp'
import { useHasAnyPermission } from '../../auth/authStore'

const matchKindLabels: Record<MergeMatchKind, string> = {
  Ieee: 'IEEE Address',
  Mac: 'MAC Address',
  Ip: 'IP Address',
  Name: 'Friendly name',
}

const livenessLabels: Record<DeviceLiveness, string> = {
  Online: 'Online',
  Quiet: 'Quiet',
  Offline: 'Offline',
  Unknown: 'No sources',
}

const livenessDotColors: Record<DeviceLiveness, string> = {
  Online: 'success.main',
  Quiet: 'warning.main',
  Offline: 'text.disabled',
  Unknown: 'text.disabled',
}

const UNCLASSIFIED = CanonicalDeviceType.Unknown

function sameType(a: string, b: string): boolean {
  return a.toLowerCase() === b.toLowerCase()
}

function isUnclassified(type: string | null): boolean {
  return type !== null && sameType(type, UNCLASSIFIED)
}

export type MergeSideState =
  | { status: 'loading'; id: string }
  | { status: 'missing'; id: string }
  | { status: 'error'; id: string; message: string }
  | { status: 'ready'; id: string; device: LogicalDevice; roomName: string | null }

export interface MergeRequest {
  targetId: string
  sourceId: string
}

export function MergeSuggestionCard({
  suggestion,
  left,
  right,
  mergeErrorMessage,
  onMerge,
  onDismiss,
}: {
  suggestion: MergeSuggestion
  left: MergeSideState
  right: MergeSideState
  mergeErrorMessage: string | null
  onMerge: (request: MergeRequest) => void
  onDismiss: () => void
}) {
  const [nowMs] = useState(() => Date.now())

  const bothReady = left.status === 'ready' && right.status === 'ready'

  const leftType = left.status === 'ready' ? left.device.deviceType : null
  const rightType = right.status === 'ready' ? right.device.deviceType : null

  const anyUnclassified = bothReady && (isUnclassified(leftType) || isUnclassified(rightType))

  const typesRejected =
    bothReady && leftType !== null && rightType !== null && !sameType(leftType, rightType) && !anyUnclassified

  const recommended =
    !typesRejected && left.status === 'ready' && right.status === 'ready'
      ? recommendedTarget(left.device, right.device, nowMs)
      : null

  return (
    <Card elevation={1} data-testid={`merge-card-${suggestion.id}`}>
      <CardContent>
        <Box
          sx={{
            display: 'flex',
            alignItems: 'center',
            justifyContent: 'space-between',
            gap: 1,
            flexWrap: 'wrap',
            mb: 2,
          }}
        >
          <Box sx={{ display: 'flex', gap: 1, flexWrap: 'wrap' }}>
            <Chip
              label={`Match: ${matchKindLabels[suggestion.matchKind]}`}
              size="small"
              variant="outlined"
            />
            <Chip label={suggestion.matchValue} size="small" />
          </Box>
          <Button variant="text" size="small" color="inherit" onClick={onDismiss}>
            Dismiss
          </Button>
        </Box>

        {mergeErrorMessage !== null && (
          <Alert severity="error" sx={{ mb: 2 }}>
            {mergeErrorMessage}
          </Alert>
        )}

        {typesRejected && (
          <Alert severity="warning" sx={{ mb: 2 }}>
            These devices have different device types, so this merge will be rejected.
          </Alert>
        )}

        {anyUnclassified && (
          <Alert severity="info" sx={{ mb: 2 }}>
            One of these devices is unclassified, so this merge will go through. The device you
            merge into keeps its own type, so merging into the unclassified one leaves the result
            unclassified.
          </Alert>
        )}

        <Box
          sx={{
            display: 'grid',
            gridTemplateColumns: { xs: '1fr', sm: '1fr 1fr' },
            gap: 2,
            alignItems: 'stretch',
          }}
        >
          <MergeSidePanel
            suggestionId={suggestion.id}
            state={left}
            isRecommended={recommended === 'left'}
            mergeRequest={bothReady ? { targetId: left.id, sourceId: right.id } : null}
            onMerge={onMerge}
          />
          <MergeSidePanel
            suggestionId={suggestion.id}
            state={right}
            isRecommended={recommended === 'right'}
            mergeRequest={bothReady ? { targetId: right.id, sourceId: left.id } : null}
            onMerge={onMerge}
          />
        </Box>

        <Typography variant="caption" color="textSecondary" sx={{ display: 'block', mt: 2 }}>
          Merging is not reversible. The device you merge into keeps its name, room, failover policy
          and device type, and gains the other device&apos;s channel labels for slots it does not
          already have. The other device disappears: its sources move over at the bottom of the
          priority order, and the scenes, helpers and access grants that point at it are deleted with
          it.
        </Typography>
      </CardContent>
    </Card>
  )
}

function MergeSidePanel({
  suggestionId,
  state,
  isRecommended,
  mergeRequest,
  onMerge,
}: {
  suggestionId: string
  state: MergeSideState
  isRecommended: boolean
  mergeRequest: MergeRequest | null
  onMerge: (request: MergeRequest) => void
}) {
  const shortId = state.id.slice(0, 8)
  const canMerge = useHasAnyPermission('devices.manage')

  return (
    <Box
      data-testid={`merge-panel-${suggestionId}-${state.id}`}
      sx={{
        display: 'flex',
        flexDirection: 'column',
        p: 2,
        borderRadius: 1,
        border: isRecommended ? 2 : 1,
        borderColor: isRecommended ? 'primary.main' : 'divider',
        opacity: state.status === 'missing' ? 0.6 : 1,
      }}
    >
      {isRecommended && (
        <Chip
          label="Recommended target"
          size="small"
          color="primary"
          sx={{ alignSelf: 'flex-start', mb: 1 }}
        />
      )}

      {state.status === 'loading' && (
        <>
          <Skeleton width="70%" height={28} />
          <Skeleton width="90%" />
          <Skeleton width="50%" />
        </>
      )}

      {state.status === 'missing' && (
        <Typography variant="body2" color="textSecondary">
          This device no longer exists.
        </Typography>
      )}

      {state.status === 'error' && (
        <Typography variant="body2" color="errorText">
          {`Could not load this device: ${state.message}`}
        </Typography>
      )}

      {state.status === 'ready' && <MergeSideDetails state={state} />}

      <Typography
        variant="caption"
        color="textSecondary"
        sx={{ display: 'block', mt: 1, fontFamily: 'monospace' }}
      >
        {shortId}
      </Typography>

      {canMerge && mergeRequest !== null && state.status === 'ready' && (
        <Button
          data-testid={`merge-into-${suggestionId}-${state.id}`}
          aria-label={`Merge into ${state.device.friendlyName} (${shortId})`}
          variant={isRecommended ? 'contained' : 'outlined'}
          size="small"
          sx={{ mt: 2 }}
          onClick={() => onMerge(mergeRequest)}
        >
          Merge into this one
        </Button>
      )}
    </Box>
  )
}

function MergeSideDetails({ state }: { state: Extract<MergeSideState, { status: 'ready' }> }) {
  const liveness = deviceLiveness(state.device)
  const attribution = sourceAttribution(state.device)
  const heardAt = lastHeardAt(state.device)
  const sourceCount = state.device.sources.length

  return (
    <>
      <Box sx={{ display: 'flex', alignItems: 'center', gap: 1 }}>
        <Box
          sx={{
            width: 8,
            height: 8,
            borderRadius: '50%',
            flex: 'none',
            bgcolor: livenessDotColors[liveness],
          }}
        />
        <Typography variant="subtitle1" sx={{ fontWeight: 700 }}>
          {state.device.friendlyName}
        </Typography>
      </Box>

      <Typography variant="body2" color="textSecondary" sx={{ mt: 0.5 }}>
        {attribution === null
          ? 'No sources attached'
          : `${attribution.pluginName} · ${attribution.externalId}${
              attribution.extraSourceCount > 0 ? ` +${attribution.extraSourceCount}` : ''
            }`}
      </Typography>

      <Typography variant="body2" color="textSecondary">
        {livenessLabels[liveness]} · last heard <Timestamp value={heardAt} fallback="never" />
      </Typography>

      <Typography variant="body2" color="textSecondary">
        {`${state.device.deviceType} · ${sourceCount} ${
          sourceCount === 1 ? 'source' : 'sources'
        } · ${state.roomName ?? 'no room'}`}
      </Typography>
    </>
  )
}
