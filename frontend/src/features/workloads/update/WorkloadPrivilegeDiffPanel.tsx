import { Fragment } from 'react'
import Box from '@mui/material/Box'
import Chip from '@mui/material/Chip'
import Divider from '@mui/material/Divider'
import Stack from '@mui/material/Stack'
import Typography from '@mui/material/Typography'
import ReportProblemOutlinedIcon from '@mui/icons-material/ReportProblemOutlined'
import ArrowDownwardIcon from '@mui/icons-material/ArrowDownward'
import InfoOutlinedIcon from '@mui/icons-material/InfoOutlined'
import { InfoCallout } from '../../../components/InfoCallout'
import { PrivilegeLine } from '../wizard/WorkloadConsentPanel'
import { reviewedInstances, type ReviewedInstance } from './reviewedInstances'
import { usePluginInstances } from '../../system/usePluginNames'
import type {
  ConsentPrivilegeItem,
  WorkloadUpdateDiffResponse,
  WorkloadUpdateWorkloadDiff,
} from '../../../contracts/generated/workloads'

function EscalationLine({ text }: { text: string }) {
  return (
    <Stack
      direction="row"
      spacing={1}
      data-testid="escalation-line"
      data-severity="danger"
      sx={{ alignItems: 'flex-start', color: 'errorText.main' }}
    >
      <ReportProblemOutlinedIcon fontSize="small" color="error" aria-hidden />
      <Typography variant="body2" sx={{ color: 'inherit', fontWeight: 600 }}>
        {text}
      </Typography>
    </Stack>
  )
}

function NarrowingLine({ text }: { text: string }) {
  return (
    <Stack
      direction="row"
      spacing={1}
      data-testid="narrowing-line"
      data-severity="info"
      sx={{ alignItems: 'flex-start', color: 'successText.main' }}
    >
      <ArrowDownwardIcon fontSize="small" color="success" aria-hidden />
      <Typography variant="body2" sx={{ color: 'inherit' }}>
        {text}
      </Typography>
    </Stack>
  )
}

function InformationalLine({ text }: { text: string }) {
  return (
    <Stack
      direction="row"
      spacing={1}
      data-testid="informational-line"
      data-severity="info"
      sx={{ alignItems: 'flex-start', color: 'text.secondary' }}
    >
      <InfoOutlinedIcon fontSize="small" aria-hidden sx={{ color: 'text.disabled' }} />
      <Typography variant="body2" sx={{ color: 'inherit' }}>
        {text}
      </Typography>
    </Stack>
  )
}

function CodedPrivileges({
  items,
  testKey,
  includeDanger,
}: {
  items: ConsentPrivilegeItem[]
  testKey: string
  includeDanger: boolean
}) {
  const danger = includeDanger ? items.filter((p) => p.severity === 'danger') : []
  const info = items.filter((p) => p.severity !== 'danger')
  if (danger.length === 0 && info.length === 0) return null
  return (
    <Box data-testid={`added-privileges-${testKey}`}>
      {danger.length > 0 && (
        <Box>
          <Typography variant="subtitle2" gutterBottom sx={{ color: 'errorText.main' }}>
            This version requests
          </Typography>
          <Stack spacing={0.75}>
            {danger.map((p) => (
              <PrivilegeLine key={p.code} item={p} />
            ))}
          </Stack>
        </Box>
      )}
      {info.length > 0 && (
        <InfoCallout tone="neutral" sx={{ p: 2, mt: danger.length > 0 ? 1 : 0 }}>
          <Box data-testid={`update-advisory-${testKey}`}>
            <Typography variant="subtitle2" gutterBottom>
              Also worth knowing
            </Typography>
            <Stack spacing={0.75}>
              {info.map((p) => (
                <PrivilegeLine key={p.code} item={p} />
              ))}
            </Stack>
          </Box>
        </InfoCallout>
      )}
    </Box>
  )
}

function DiffCard({ w, testKey }: { w: WorkloadUpdateWorkloadDiff; testKey: string }) {
  const protocolFlag = w.protocolFloorRaised || w.protocolUnparseable
  const apiSchemaFlag = (w.apiSchemaChanged ?? false) || (w.apiSchemaUnparseable ?? false)
  const codedPrivileges = w.addedPrivileges ?? []
  const includeCodedDanger = !w.isAdded
  const addedPrivileged = w.isAdded && w.addedWorkloadRequiresApproval
  return (
    <Box
      data-testid={`update-diff-${testKey}`}
      sx={{ border: '1px solid', borderColor: 'divider', borderRadius: 2, p: 2 }}
    >
      <Stack spacing={1.5}>
        <Stack direction="row" spacing={1} sx={{ alignItems: 'center', flexWrap: 'wrap' }}>
          <Typography variant="subtitle1" sx={{ fontWeight: 600 }}>
            {w.workloadId}
          </Typography>
          {w.isAdded && (
            <Chip
              size="small"
              color={addedPrivileged ? 'error' : 'info'}
              icon={addedPrivileged ? <ReportProblemOutlinedIcon /> : undefined}
              label={addedPrivileged ? 'New privileged deployment' : 'New deployment'}
            />
          )}
          {w.securityChange === 'Escalation' && (
            <Chip
              size="small"
              color="error"
              icon={<ReportProblemOutlinedIcon />}
              label="Security escalation"
            />
          )}
        </Stack>

        {addedPrivileged && (
          <Box>
            <Stack
              direction="row"
              spacing={1}
              data-testid="added-privileged-warning"
              data-severity="danger"
              sx={{ alignItems: 'flex-start', color: 'errorText.main' }}
            >
              <ReportProblemOutlinedIcon fontSize="small" color="error" aria-hidden />
              <Typography variant="body2" sx={{ color: 'inherit', fontWeight: 600 }}>
                This update adds a privileged deployment. Review the access it requests before approving.
              </Typography>
            </Stack>
            {w.escalations.length > 0 && (
              <Stack spacing={0.75} sx={{ mt: 1 }}>
                {w.escalations.map((e, i) => (
                  <EscalationLine key={`add-esc-${i}`} text={e} />
                ))}
              </Stack>
            )}
          </Box>
        )}

        {w.digestChanged && (
          <Box data-testid={`digest-change-${testKey}`}>
            <Typography variant="caption" color="textSecondary" sx={{ display: 'block' }}>
              Image digest
            </Typography>
            <Typography
              variant="caption"
              color="textSecondary"
              sx={{ display: 'block', fontFamily: 'monospace', wordBreak: 'break-all' }}
            >
              {w.fromDigest ? `${w.fromDigest} → ` : '(new) → '}
              {w.toDigest}
            </Typography>
          </Box>
        )}

        {!addedPrivileged && w.escalations.length > 0 && (
          <Box>
            <Typography variant="subtitle2" gutterBottom sx={{ color: 'errorText.main' }}>
              This update escalates privileges
            </Typography>
            <Stack spacing={0.75}>
              {w.escalations.map((e, i) => (
                <EscalationLine key={`esc-${i}`} text={e} />
              ))}
            </Stack>
          </Box>
        )}

        <CodedPrivileges
          items={codedPrivileges}
          testKey={testKey}
          includeDanger={includeCodedDanger}
        />

        {protocolFlag && (
          <Stack
            direction="row"
            spacing={1}
            data-testid="protocol-floor-raised"
            sx={{ alignItems: 'flex-start', color: 'warning.main' }}
          >
            <ReportProblemOutlinedIcon fontSize="small" color="warning" aria-hidden />
            <Typography variant="body2" sx={{ color: 'inherit' }}>
              {w.protocolUnparseable
                ? 'Protocol version could not be parsed for this update — treated as a floor change.'
                : `Protocol floor raised${
                    w.fromProtocolVersion && w.toProtocolVersion
                      ? ` (${w.fromProtocolVersion} → ${w.toProtocolVersion})`
                      : ''
                  }.`}
            </Typography>
          </Stack>
        )}

        {apiSchemaFlag && (
          <Stack
            direction="row"
            spacing={1}
            data-testid="api-schema-changed"
            sx={{ alignItems: 'flex-start', color: 'warning.main' }}
          >
            <ReportProblemOutlinedIcon fontSize="small" color="warning" aria-hidden />
            <Typography variant="body2" sx={{ color: 'inherit' }}>
              {w.apiSchemaUnparseable
                ? 'The module↔sidecar contract could not be parsed for this update — treated as a change.'
                : `Module↔sidecar contract changed${
                    w.fromApiSchema && w.toApiSchema ? ` (${w.fromApiSchema} → ${w.toApiSchema})` : ''
                  }. Both halves are replaced together.`}
            </Typography>
          </Stack>
        )}

        {w.newRequiredParameters.length > 0 && (
          <Box>
            <Typography variant="subtitle2" gutterBottom color="warningText">
              New required parameters
            </Typography>
            <Stack spacing={0.5}>
              {w.newRequiredParameters.map((p) => (
                <Stack
                  key={p}
                  direction="row"
                  spacing={1}
                  data-testid="new-required-parameter"
                  sx={{ alignItems: 'center', color: 'warning.main' }}
                >
                  <ReportProblemOutlinedIcon fontSize="small" color="warning" aria-hidden />
                  <Typography variant="body2" sx={{ fontFamily: 'monospace', color: 'inherit' }}>
                    {p}
                  </Typography>
                </Stack>
              ))}
            </Stack>
          </Box>
        )}

        {w.narrowings.length > 0 && (
          <Box>
            <Typography variant="subtitle2" gutterBottom>
              This update reduces privileges
            </Typography>
            <Stack spacing={0.5}>
              {w.narrowings.map((n, i) => (
                <NarrowingLine key={`nar-${i}`} text={n} />
              ))}
            </Stack>
          </Box>
        )}

        {w.informationalChanges.length > 0 && (
          <Box>
            <Typography variant="subtitle2" gutterBottom>
              Other changes
            </Typography>
            <Stack spacing={0.5}>
              {w.informationalChanges.map((c, i) => (
                <InformationalLine key={`inf-${i}`} text={c} />
              ))}
            </Stack>
          </Box>
        )}
      </Stack>
    </Box>
  )
}

export interface WorkloadPrivilegeDiffPanelProps {
  diff: WorkloadUpdateDiffResponse
}

function DiffCards({ workloads, instanceId }: { workloads: WorkloadUpdateWorkloadDiff[]; instanceId?: string }) {
  return workloads.map((w, index) => (
    <Fragment key={w.workloadId}>
      {index > 0 && <Divider />}
      <DiffCard w={w} testKey={instanceId ? `${instanceId}-${w.workloadId}` : w.workloadId} />
    </Fragment>
  ))
}

function InstanceSection({ instance, name }: { instance: ReviewedInstance; name: string }) {
  return (
    <Stack spacing={2} data-testid={`update-diff-instance-${instance.instanceId}`}>
      <Typography variant="subtitle2">{name}</Typography>
      {instance.error ? (
        <Typography variant="body2" sx={{ color: 'errorText.main' }}>
          {instance.error}
        </Typography>
      ) : (
        <DiffCards workloads={instance.workloads} instanceId={instance.instanceId} />
      )}
    </Stack>
  )
}

export function WorkloadPrivilegeDiffPanel({ diff }: WorkloadPrivilegeDiffPanelProps) {
  const instances = reviewedInstances(diff)
  const { nameOf } = usePluginInstances()
  return (
    <Stack spacing={2} data-testid="privilege-diff-panel">
      {instances.length === 1 ? (
        <DiffCards workloads={instances[0].workloads} />
      ) : (
        instances.map((instance, index) => (
          <Fragment key={instance.instanceId}>
            {index > 0 && <Divider />}
            <InstanceSection instance={instance} name={nameOf(instance.instanceId)} />
          </Fragment>
        ))
      )}

      {diff.informationalNotes.length > 0 && (
        <InfoCallout tone="neutral" sx={{ p: 2 }}>
          <Box data-testid="update-informational-notes">
            <Stack spacing={0.5}>
              {diff.informationalNotes.map((note, i) => (
                <Typography key={i} variant="body2" color="textSecondary">
                  {note}
                </Typography>
              ))}
            </Stack>
          </Box>
        </InfoCallout>
      )}
    </Stack>
  )
}
