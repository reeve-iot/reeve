import Alert from '@mui/material/Alert'
import AlertTitle from '@mui/material/AlertTitle'
import Box from '@mui/material/Box'
import Link from '@mui/material/Link'
import { Link as RouterLink } from 'react-router-dom'
import type { MissingReferenceResponse } from '../../contracts/generated/automations'
import { describeRemovedTargets, targetKind } from '../../lib/missingReferences'
import { findingEditorRoute } from '../alerts/findingLinks'
import { useStoredBlocks } from './useStoredBlocks'
import { agreedBlockName } from './workflow-editor/utils/storedBlocks'

function workflowNodeId(reference: string): string | null {
  const match = /^node:([^:#]+)/.exec(reference)
  if (!match) return null
  try {
    return decodeURIComponent(match[1])
  } catch {
    return match[1]
  }
}

function describePlace(
  location: string,
  triggerIds: readonly string[],
  inputLabels: Readonly<Record<string, string>>,
  blockName: (nodeId: string) => string,
  calledWorkflow: string | null,
): string {
  const separator = location.indexOf(':')
  const place = separator < 0 ? location : location.slice(0, separator)
  const key = separator < 0 ? '' : location.slice(separator + 1)
  switch (place) {
    case 'trigger': {
      const index = triggerIds.indexOf(key)
      return index >= 0 ? `Trigger ${String(index + 1)}` : 'A trigger'
    }
    case 'input':
      return `Input “${inputLabels[key] ?? key}”`
    case 'workflow': {
      const node = workflowNodeId(key)
      if (calledWorkflow !== null) {
        const block = node === null ? 'A block' : `Block “${blockName(node)}”`
        return `${block} of the called workflow “${calledWorkflow}”`
      }
      return node === null ? 'A block of the workflow' : `Workflow block “${blockName(node)}”`
    }
    default:
      return location
  }
}

interface MissingReferenceListProps {
  references: readonly MissingReferenceResponse[]
  triggerIds: readonly string[]
  inputLabels?: Readonly<Record<string, string>>
  workflowId: string
}

export function MissingReferenceList({ references, triggerIds, inputLabels = {}, workflowId }: MissingReferenceListProps) {
  const inWorkflow = references.some((reference) => reference.location.startsWith('workflow:') && !reference.calledWorkflowId)
  const calledIds = references.flatMap((reference) => reference.calledWorkflowId ?? [])
  const onlyCalled = calledIds.length === references.length
  const blocksOf = useStoredBlocks(inWorkflow ? [workflowId, ...calledIds] : calledIds)
  return (
    <Alert severity="warning" data-testid="automation-missing-references">
      <AlertTitle>Refers to {describeRemovedTargets(references)}</AlertTitle>
      <Box component="ul" sx={{ m: 0, pl: 2.5 }}>
        {references.map((reference) => {
          const owner = reference.calledWorkflowId ?? workflowId
          const blockName = (nodeId: string) => agreedBlockName(blocksOf(owner), nodeId) ?? nodeId
          const calledWorkflow = reference.calledWorkflowId ? reference.calledWorkflowName ?? reference.calledWorkflowId : null
          return (
            <li key={`${reference.calledWorkflowId ?? ''}|${reference.location}|${reference.kind}|${reference.targetId}`}>
              {describePlace(reference.location, triggerIds, inputLabels, blockName, calledWorkflow)}: removed {targetKind(reference.kind)}
              {reference.calledWorkflowId ? (
                <>
                  {' '}
                  <Link
                    component={RouterLink}
                    to={findingEditorRoute({ objectType: 'workflow', objectId: reference.calledWorkflowId })}
                    underline="always"
                    aria-label={`Edit ${reference.calledWorkflowName ?? 'the called workflow'}`}
                  >
                    Edit
                  </Link>
                </>
              ) : null}
            </li>
          )
        })}
      </Box>
      {onlyCalled ? 'A run that needs one fails. Edit the called workflow.' : (
        <>
          A trigger among them never fires, and a run that needs one fails. Point the trigger or input at something that exists
          {inWorkflow ? (
            <>
              {calledIds.length > 0 ? ', ' : ', or '}
              <Link component={RouterLink} to={findingEditorRoute({ objectType: 'workflow', objectId: workflowId })} underline="always">
                edit the workflow
              </Link>
            </>
          ) : null}
          {calledIds.length > 0 ? ', or edit the called workflow.' : '.'}
        </>
      )}
    </Alert>
  )
}
