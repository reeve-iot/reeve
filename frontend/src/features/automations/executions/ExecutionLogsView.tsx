import { useState, useMemo } from 'react'
import Box from '@mui/material/Box'
import Link from '@mui/material/Link'
import Typography from '@mui/material/Typography'
import Stack from '@mui/material/Stack'
import Accordion from '@mui/material/Accordion'
import AccordionSummary from '@mui/material/AccordionSummary'
import AccordionDetails from '@mui/material/AccordionDetails'
import ExpandMoreIcon from '@mui/icons-material/ExpandMore'
import Chip from '@mui/material/Chip'
import type { WorkflowExecutionLogEntryResponse } from '../../../contracts/automationContracts'
import { Timestamp } from '../../../lib/Timestamp'
import { pluralize } from '../../../lib/plural'
import { attemptOf } from './attempts'
import { callFramesOf, parseCallStack } from './callStack'
import { calledWorkflowLabel, useCalledWorkflowName } from './useCalledWorkflowName'
import { useExecutionBlockNames } from './useExecutionBlockNames'

interface ExecutionLogsViewProps {
  workflowId: string
  entries: WorkflowExecutionLogEntryResponse[]
  severalAttempts: boolean
}

type WorkflowName = (workflowId: string) => string | null

type CallBlockName = ReturnType<typeof useExecutionBlockNames>['callBlockName']

interface LogGroup {
  key: string
  nodeId: string
  blockTypeId: string
  attempt: number
  calledWorkflowId: string | null
  entries: WorkflowExecutionLogEntryResponse[]
}

function groupByNode(entries: WorkflowExecutionLogEntryResponse[]): LogGroup[] {
  const groups = new Map<string, LogGroup>()

  for (const entry of entries) {
    const nodeId = entry.nodeId || 'system'
    const frames = callFramesOf(entry.callStackJson)
    const attempt = attemptOf(entry)
    const key = JSON.stringify([attempt, frames.map((frame) => [frame.node, frame.workflowId]), nodeId])
    const group = groups.get(key)
    if (group) {
      group.entries.push(entry)
    } else {
      groups.set(key, {
        key,
        nodeId,
        blockTypeId: entry.blockTypeId,
        attempt,
        calledWorkflowId: frames.at(-1)?.workflowId ?? null,
        entries: [entry],
      })
    }
  }

  return [...groups.values()]
}

export function ExecutionLogsView({ workflowId, entries, severalAttempts }: ExecutionLogsViewProps) {
  const groups = useMemo(() => groupByNode(entries), [entries])
  const workflowName = useCalledWorkflowName(entries.some((entry) => callFramesOf(entry.callStackJson).length > 0))
  const { blockName, callBlockName } = useExecutionBlockNames(workflowId, entries)

  if (groups.length === 0) {
    return (
      <Box sx={{ p: 4, textAlign: 'center', bgcolor: 'surface.inset', borderRadius: 1 }}>
        <Typography variant="body2" color="textSecondary">
          No logs found for the selected filter.
        </Typography>
      </Box>
    )
  }

  return (
    <Stack spacing={1}>
      {groups.map(group => (
        <Accordion key={group.key} defaultExpanded variant="outlined">
          <AccordionSummary expandIcon={<ExpandMoreIcon />}>
            <Box sx={{ display: 'flex', alignItems: 'center', gap: 2, width: '100%' }}>
              <Typography variant="subtitle2" sx={{ fontWeight: 600 }}>
                Node: {blockName(group.entries[0]!) ?? group.nodeId}
              </Typography>
              <Chip label={group.blockTypeId} size="small" variant="outlined" sx={{ height: 20, fontSize: '0.65rem' }} />
              {severalAttempts && (
                <Chip label={`Attempt ${group.attempt}`} size="small" variant="outlined" sx={{ height: 20, fontSize: '0.65rem' }} />
              )}
              {group.calledWorkflowId && (
                <Chip label={calledWorkflowLabel(workflowName(group.calledWorkflowId))} size="small" color="info" variant="outlined" sx={{ height: 20, fontSize: '0.65rem' }} />
              )}
              <Typography variant="caption" color="textSecondary" sx={{ ml: 'auto', mr: 2 }}>
                {pluralize(group.entries.length, 'entry', 'entries')}
              </Typography>
            </Box>
          </AccordionSummary>
          <AccordionDetails sx={{ p: 0 }}>
            <Box sx={{ bgcolor: 'surface.inset', p: 1 }}>
              {group.entries.map(entry => (
                <LogEntryItem
                  key={entry.id}
                  entry={entry}
                  workflowId={workflowId}
                  workflowName={workflowName}
                  callBlockName={callBlockName}
                />
              ))}
            </Box>
          </AccordionDetails>
        </Accordion>
      ))}
    </Stack>
  )
}

interface LogEntryItemProps {
  entry: WorkflowExecutionLogEntryResponse
  workflowId: string
  workflowName: WorkflowName
  callBlockName: CallBlockName
}

function LogEntryItem({ entry, workflowId, workflowName, callBlockName }: LogEntryItemProps) {
  const [expanded, setExpanded] = useState(false)

  const levelColor = useMemo(() => {
    switch (entry.level.toLowerCase()) {
      case 'debug': return 'info.main'
      case 'info': return 'primary.main'
      case 'warning': return 'warning.main'
      case 'error': return 'error.main'
      default: return 'text.primary'
    }
  }, [entry.level])

  const callStack = useMemo(() => parseCallStack(entry.callStackJson), [entry.callStackJson])
  const callLines = useMemo(() => {
    if (!callStack) return null
    return callStack.kind === 'names'
      ? callStack.names
      : callStack.frames.map((frame, i) => {
          const caller = i === 0 ? workflowId : callStack.frames[i - 1]!.workflowId
          const block = callBlockName(caller, frame.node) ?? frame.node
          return `${calledWorkflowLabel(workflowName(frame.workflowId))} (call block: ${block})`
        })
  }, [callStack, workflowId, workflowName, callBlockName])

  return (
    <Box sx={{ 
      py: 0.5, 
      px: 1, 
      borderLeft: '3px solid', 
      borderColor: levelColor,
      mb: 0.5,
      bgcolor: 'background.paper',
      borderRadius: '0 4px 4px 0',
      fontSize: '0.875rem'
    }}>
      <Box sx={{ display: 'flex', gap: 1, alignItems: 'flex-start' }}>
        <Typography variant="caption" color="textDisabled" sx={{ minWidth: 80, fontFamily: 'monospace' }}>
          <Timestamp value={entry.timestamp} variant="trace" fallback="N/A" />
        </Typography>
        <Typography variant="caption" sx={{ fontWeight: 700, color: levelColor, minWidth: 60, textTransform: 'uppercase' }}>
          {entry.level}
        </Typography>
        <Box sx={{ flex: 1 }}>
          <Typography variant="body2" sx={{ wordBreak: 'break-word', whiteSpace: 'pre-wrap' }}>
            {entry.iterationIndex !== null ? `[Loop ${entry.iterationIndex}] ` : ''}
            {entry.message}
          </Typography>
          
          {(entry.dataJson || callLines) && (
            <Link
              component="button"
              type="button"
              variant="caption"
              underline="none"
              color="primary"
              aria-expanded={expanded}
              sx={{ cursor: 'pointer', mt: 0.5, display: 'inline-block' }}
              onClick={() => setExpanded(!expanded)}
            >
              {expanded ? 'Show less' : 'Show details'}
            </Link>
          )}

          {expanded && (
            <Box sx={{ mt: 1, p: 1, bgcolor: 'surface.inset', borderRadius: 1, border: '1px solid', borderColor: 'divider' }}>
              {callLines && (
                <Box sx={{ mb: entry.dataJson ? 1 : 0 }}>
                  <Typography variant="caption" sx={{ fontWeight: 700, display: 'block' }}>Call stack:</Typography>
                  <Box component="pre" sx={{ m: 0, fontSize: '0.75rem', color: 'text.secondary' }}>
                    {callLines.map((line, i) => (
                      <div key={i}>{'  '.repeat(i)}↳ {line}</div>
                    ))}
                  </Box>
                </Box>
              )}
              {entry.dataJson && (
                <Box>
                  <Typography variant="caption" sx={{ fontWeight: 700, display: 'block' }}>Data:</Typography>
                  <Box component="pre" sx={{ m: 0, fontSize: '0.75rem', whiteSpace: 'pre-wrap', color: 'text.secondary' }}>
                    {entry.dataJson}
                  </Box>
                </Box>
              )}
            </Box>
          )}
        </Box>
      </Box>
    </Box>
  )
}
