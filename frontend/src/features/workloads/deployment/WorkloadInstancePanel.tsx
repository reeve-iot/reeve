import Accordion from '@mui/material/Accordion'
import AccordionDetails from '@mui/material/AccordionDetails'
import AccordionSummary from '@mui/material/AccordionSummary'
import Box from '@mui/material/Box'
import Chip from '@mui/material/Chip'
import Divider from '@mui/material/Divider'
import ExpandMoreIcon from '@mui/icons-material/ExpandMore'
import Stack from '@mui/material/Stack'
import Typography from '@mui/material/Typography'
import { StatusPill } from '../../ui/StatusPill'
import { stateTone } from './workloadState'
import { WorkloadStatusPanel } from './WorkloadStatusPanel'
import { WorkloadDegradations } from './WorkloadDegradations'
import { WorkloadVolumesPanel } from './WorkloadVolumesPanel'
import { WorkloadResourceLimitsPanel } from './WorkloadResourceLimitsPanel'
import { WorkloadLogsPanel } from './WorkloadLogsPanel'
import { WorkloadSessionDiagnosticsPanel } from './WorkloadSessionDiagnosticsPanel'
import { WorkloadCommandButtons } from './WorkloadCommandButtons'
import { WorkloadForgetAction } from './WorkloadForgetAction'
import { WorkloadObserveOnlyToggle } from './WorkloadObserveOnlyToggle'
import { WorkloadTokenRotatePanel } from './WorkloadTokenRotatePanel'
import { WorkloadArtifactsPanel } from './WorkloadArtifactsPanel'
import { WorkloadRelocateDialog } from './WorkloadRelocateDialog'
import { WorkloadReferenceRolloutPrompt } from './WorkloadReferenceRolloutPrompt'
import { resolveCurrentNodeSelector } from './workloadParameters'
import type { WorkloadForgetResponse, WorkloadInstanceSummary } from '../../../contracts/generated/workloads'
import { pluralize } from '../../../lib/plural'
import { CapabilitySwitchedOffNotice } from '../../../components/CapabilitySwitchedOffNotice'
import { useIsCapabilityOn } from '../../auth/authStore'

export function WorkloadInstancePanel({
  instance,
  canManage,
  canApprove,
  manifestJson = null,
  onForgotten = () => undefined,
}: {
  instance: WorkloadInstanceSummary
  canManage: boolean
  canApprove: boolean
  manifestJson?: string | null
  onForgotten?: (result: WorkloadForgetResponse) => void
}) {
  const operationsOn = useIsCapabilityOn('workloadOperations')
  const currentSelector = resolveCurrentNodeSelector(
    manifestJson,
    instance.workloadId,
    instance.resolvedParameters,
  )
  return (
    <>
    {canManage ? <WorkloadReferenceRolloutPrompt instanceId={instance.id} /> : null}
    <Accordion defaultExpanded data-testid={`workload-instance-panel-${instance.workloadId}`}>
      <AccordionSummary expandIcon={<ExpandMoreIcon />}>
        <Stack direction="row" spacing={1} sx={{ alignItems: 'center', flexWrap: 'wrap' }} useFlexGap>
          <Typography variant="subtitle1" sx={{ fontWeight: 600 }}>
            {instance.workloadId}
          </Typography>
          <span data-testid={`workload-state-chip-${instance.workloadId}`}>
            <StatusPill tone={stateTone(instance.state)}>{instance.state}</StatusPill>
          </span>
          {instance.provider ? (
            <Chip size="small" variant="outlined" label={instance.provider} />
          ) : null}
          {instance.restartCount > 0 ? (
            <Chip size="small" variant="outlined" label={pluralize(instance.restartCount, 'restart')} />
          ) : null}
        </Stack>
      </AccordionSummary>
      <AccordionDetails>
        <Stack spacing={2}>
          <Box>
            <Typography variant="caption" color="textSecondary">
              {instance.stateReason}
            </Typography>
            {instance.stateMessage ? (
              <Typography variant="body2" sx={{ display: 'block' }}>
                {instance.stateMessage}
              </Typography>
            ) : null}
          </Box>

          <WorkloadDegradations workloadId={instance.workloadId} degradations={instance.degradations} />

          {canManage && !operationsOn ? <CapabilitySwitchedOffNotice /> : null}

          <WorkloadCommandButtons
            id={instance.id}
            canManage={canManage}
            state={instance.state}
            kind={instance.kind}
            provider={instance.provider}
          />

          <WorkloadForgetAction
            id={instance.id}
            workloadId={instance.workloadId}
            canManage={canManage && operationsOn}
            state={instance.state}
            onForgotten={onForgotten}
          />

          <WorkloadObserveOnlyToggle
            id={instance.id}
            observeOnly={instance.observeOnly}
            canManage={canManage}
          />

          <Divider />
          <WorkloadStatusPanel id={instance.id} />

          <WorkloadVolumesPanel
            id={instance.id}
            canManage={canManage && operationsOn}
            reconciles={!instance.observeOnly && instance.state !== 'Suspended' && instance.state !== 'ExternallyManaged'}
          />

          <WorkloadResourceLimitsPanel id={instance.id} canManage={canManage && operationsOn} />

          {canManage ? (
            <>
              <Divider />
              <WorkloadLogsPanel id={instance.id} provider={instance.provider ?? null} />

              <Divider />
              <WorkloadSessionDiagnosticsPanel id={instance.id} />
            </>
          ) : null}

          <Divider />
          <WorkloadTokenRotatePanel
            id={instance.id}
            provider={instance.provider ?? null}
            canManage={canManage && operationsOn}
          />

          {canManage ? (
            <>
              <Divider />
              <WorkloadArtifactsPanel id={instance.id} pluginTypeId={instance.pluginTypeId} canApprove={canApprove} />
            </>
          ) : null}

          {canManage && canApprove && isRelocatable(instance.provider) ? (
            <>
              <Divider />
              <Box>
                <Typography variant="subtitle2" color="textSecondary" gutterBottom>
                  Relocate
                </Typography>
                <WorkloadRelocateDialog
                  id={instance.id}
                  canApprove={canApprove}
                  currentSelector={currentSelector}
                />
              </Box>
            </>
          ) : null}
        </Stack>
      </AccordionDetails>
    </Accordion>
    </>
  )
}

function isRelocatable(provider: WorkloadInstanceSummary['provider']): boolean {
  return provider === null || provider === undefined || provider === 'kubernetes'
}
