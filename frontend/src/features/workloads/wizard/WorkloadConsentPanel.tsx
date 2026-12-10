import { Fragment, type ReactNode } from 'react'
import Box from '@mui/material/Box'
import Chip from '@mui/material/Chip'
import Divider from '@mui/material/Divider'
import Stack from '@mui/material/Stack'
import Typography from '@mui/material/Typography'
import ReportProblemOutlinedIcon from '@mui/icons-material/ReportProblemOutlined'
import { InfoCallout } from '../../../components/InfoCallout'
import type {
  ConsentPrivilegeItem,
  ConsentVolumeItem,
  DangerousPointerAnnotation,
  WorkloadConsentPreviewResponse,
  WorkloadConsentProjection,
} from '../../../contracts/generated/workloads'

const AUTHOR_PROSE_CAP = 600

function capProse(text: string): string {
  if (text.length <= AUTHOR_PROSE_CAP) return text
  return `${text.slice(0, AUTHOR_PROSE_CAP)}…`
}

function escapeRegExp(s: string): string {
  return s.replace(/[.*+?^${}()|[\]\\]/g, String.raw`\$&`)
}

function renderVerbatimPatch(patch: string, pointers: DangerousPointerAnnotation[]): ReactNode {
  const paths = Array.from(new Set(pointers.map((p) => p.jsonPointer).filter((s) => s.length > 0))).sort(
    (a, b) => b.length - a.length,
  )
  if (paths.length === 0) {
    return patch
  }

  const alternation = paths.map(escapeRegExp).join('|')
  const splitter = new RegExp(`(${alternation})`, 'g')
  const parts = patch.split(splitter)
  const highlightSet = new Set(paths)

  return parts.map((part, index) =>
    highlightSet.has(part) ? (
      <Box
        key={index}
        component="span"
        data-testid="patch-highlight"
        sx={{ color: 'errorText.main', fontWeight: 700 }}
      >
        {part}
      </Box>
    ) : (
      <Fragment key={index}>{part}</Fragment>
    ),
  )
}

export function PrivilegeLine({ item }: { item: ConsentPrivilegeItem }) {
  const danger = item.severity === 'danger'
  return (
    <Stack
      direction="row"
      spacing={1}
      data-testid={`privilege-${item.code}`}
      data-severity={item.severity}
      sx={{ alignItems: 'center', color: danger ? 'errorText.main' : 'text.secondary' }}
    >
      {danger ? (
        <ReportProblemOutlinedIcon fontSize="small" color="error" aria-hidden />
      ) : (
        <Box component="span" sx={{ width: 20 }} aria-hidden />
      )}
      <Typography variant="body2" sx={{ color: 'inherit', fontWeight: danger ? 600 : 400 }}>
        {item.label}
      </Typography>
    </Stack>
  )
}

function VolumePanel({ volumes }: { volumes: ConsentVolumeItem[] }) {
  if (volumes.length === 0) return null
  return (
    <Box>
      <Typography variant="subtitle2" gutterBottom>
        Persistent volumes
      </Typography>
      <Stack spacing={1}>
        {volumes.map((v) => (
          <Box key={v.name} data-testid={`volume-${v.name}`}>
            <Stack direction="row" spacing={1} sx={{ alignItems: 'center', flexWrap: 'wrap' }}>
              <Typography variant="body2" sx={{ fontFamily: 'monospace' }}>
                {v.name}
              </Typography>
              <Chip size="small" label={v.size} variant="outlined" />
              <Chip size="small" label={v.criticality} variant="outlined" />
            </Stack>
            {v.criticalityDescription && (
              <Typography variant="caption" color="textSecondary">
                {v.criticalityDescription}
              </Typography>
            )}
          </Box>
        ))}
      </Stack>
      <InfoCallout tone="neutral" sx={{ p: 1.5, mt: 1 }}>
        <Typography variant="caption" data-testid="backup-note">
          Back up critical volumes: add the label selector{' '}
          <Box component="code" sx={{ fontFamily: 'monospace' }}>
            reeve-iot.dev/criticality=critical
          </Box>{' '}
          to your backup tool.
        </Typography>
      </InfoCallout>
    </Box>
  )
}

function AuthorProse({ w }: { w: WorkloadConsentProjection }) {
  const lines = [w.authorDisplayName, w.authorDescription, w.authorMdnsJustification]
    .map((s) => (s ?? '').trim())
    .filter((s) => s.length > 0)
  if (lines.length === 0) return null
  return (
    <InfoCallout tone="neutral" sx={{ p: 2 }}>
      <Box data-testid="author-prose">
        <Typography variant="caption" color="textSecondary" sx={{ fontStyle: 'italic' }}>
          plugin author says:
        </Typography>
        <Stack spacing={0.5} sx={{ mt: 0.5 }}>
          {lines.map((line, i) => (
            <Typography
              key={i}
              variant="body2"
              sx={{
                fontStyle: 'italic',
                pl: 1.5,
                borderLeft: '3px solid',
                borderColor: 'divider',
                color: 'text.secondary',
                whiteSpace: 'pre-wrap',
              }}
            >
              “{capProse(line)}”
            </Typography>
          ))}
        </Stack>
      </Box>
    </InfoCallout>
  )
}

function AdvisoryPrivileges({ items, workloadId }: { items: ConsentPrivilegeItem[]; workloadId: string }) {
  if (items.length === 0) return null
  return (
    <InfoCallout tone="neutral" sx={{ p: 2 }}>
      <Box data-testid={`consent-advisory-${workloadId}`}>
        <Typography variant="subtitle2" gutterBottom>
          Also worth knowing
        </Typography>
        <Stack spacing={0.75}>
          {items.map((p) => (
            <PrivilegeLine key={p.code} item={p} />
          ))}
        </Stack>
      </Box>
    </InfoCallout>
  )
}

function DeploymentCard({ w }: { w: WorkloadConsentProjection }) {
  const dangerItems = w.privileges.filter((p) => p.severity === 'danger')
  const infoItems = w.privileges.filter((p) => p.severity !== 'danger')
  return (
    <Box
      data-testid={`deployment-${w.workloadId}`}
      sx={{ border: '1px solid', borderColor: 'divider', borderRadius: 2, p: 2 }}
    >
      <Stack spacing={2}>
        <Typography variant="subtitle1" sx={{ fontWeight: 600 }}>
          {w.workloadId}
        </Typography>

        <Box data-testid={`image-provenance-${w.workloadId}`}>
          <Stack direction="row" spacing={1} sx={{ alignItems: 'center', flexWrap: 'wrap' }}>
            <Typography variant="body2" sx={{ fontFamily: 'monospace', wordBreak: 'break-all' }}>
              {w.imageRef}
            </Typography>
            {w.crossRegistry && (
              <Chip
                size="small"
                color="warning"
                icon={<ReportProblemOutlinedIcon />}
                label={`Different registry: ${w.registryHost}`}
                data-testid={`cross-registry-flag-${w.workloadId}`}
              />
            )}
          </Stack>
          <Typography variant="caption" color="textSecondary" sx={{ display: 'block' }}>
            Registry host: {w.registryHost}
          </Typography>
          {w.imageDigest && (
            <Typography
              variant="caption"
              color="textSecondary"
              sx={{ display: 'block', fontFamily: 'monospace', wordBreak: 'break-all' }}
            >
              {w.imageDigest}
            </Typography>
          )}
        </Box>

        {dangerItems.length > 0 && (
          <Box data-testid={`consent-requests-${w.workloadId}`}>
            <Typography variant="subtitle2" gutterBottom>
              This deployment requests
            </Typography>
            <Stack spacing={0.75}>
              {dangerItems.map((p) => (
                <PrivilegeLine key={p.code} item={p} />
              ))}
            </Stack>
          </Box>
        )}

        <AdvisoryPrivileges items={infoItems} workloadId={w.workloadId} />

        {w.unsupportedPodPatch && (
          <Box>
            <Typography variant="subtitle2" gutterBottom>
              Raw pod-spec override (verbatim)
            </Typography>
            <Box
              component="pre"
              data-testid={`patch-body-${w.workloadId}`}
              sx={(theme) => ({
                m: 0,
                p: 1.5,
                bgcolor: 'grey.900',
                color: 'grey.100',
                ...theme.applyStyles('dark', { bgcolor: theme.vars.palette.surface.inset, color: theme.vars.palette.text.primary }),
                borderRadius: 1,
                fontFamily: 'monospace',
                fontSize: '0.8rem',
                overflowX: 'auto',
                whiteSpace: 'pre',
              })}
            >
              {renderVerbatimPatch(w.unsupportedPodPatch, w.dangerousPointers)}
            </Box>
            {w.dangerousPointers.length > 0 && (
              <Stack spacing={0.5} sx={{ mt: 1 }}>
                {w.dangerousPointers.map((ptr) => (
                  <Stack
                    key={ptr.jsonPointer}
                    direction="row"
                    spacing={1}
                    data-testid="dangerous-pointer"
                    sx={{ alignItems: 'flex-start', color: 'errorText.main' }}
                  >
                    <ReportProblemOutlinedIcon fontSize="small" color="error" aria-hidden />
                    <Typography variant="caption" sx={{ color: 'inherit' }}>
                      <Box component="code" sx={{ fontFamily: 'monospace' }}>
                        {ptr.jsonPointer}
                      </Box>{' '}
                      — {ptr.explanation}
                    </Typography>
                  </Stack>
                ))}
              </Stack>
            )}
          </Box>
        )}

        <VolumePanel volumes={w.volumes} />

        <AuthorProse w={w} />
      </Stack>
    </Box>
  )
}

export interface WorkloadConsentPanelProps {
  preview: WorkloadConsentPreviewResponse
  userHasApprove: boolean
}

export function WorkloadConsentPanel({ preview, userHasApprove }: WorkloadConsentPanelProps) {
  const requiresApprove =
    preview.requiresApprove || preview.workloads.some((w) => w.requiresApprove)
  const approveBlocked = requiresApprove && !userHasApprove

  return (
    <Stack spacing={2} data-testid="consent-deployment-panel">
      {approveBlocked && (
        <InfoCallout tone="warning">
          <Stack direction="row" spacing={1} data-testid="approve-required-notice" sx={{ alignItems: 'flex-start' }}>
            <ReportProblemOutlinedIcon color="warning" aria-hidden />
            <Typography variant="body2">
              Approving a privileged deployment requires the{' '}
              <Box component="code" sx={{ fontFamily: 'monospace' }}>
                workloads.approve
              </Box>{' '}
              permission — ask an administrator to approve or grant it.
            </Typography>
          </Stack>
        </InfoCallout>
      )}

      {preview.workloads.map((w, index) => (
        <Fragment key={w.workloadId}>
          {index > 0 && <Divider />}
          <DeploymentCard w={w} />
        </Fragment>
      ))}
    </Stack>
  )
}
