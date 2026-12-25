import React, { useState } from 'react'
import {
  Box,
  Drawer,
  Typography,
  IconButton,
  Tooltip,
  Divider,
  Stack,
  Chip,
  Paper,
  List,
  ListItem,
  ListItemText,
  Accordion,
  Alert,
  AccordionSummary,
  AccordionDetails,
} from '@mui/material'
import CloseIcon from '@mui/icons-material/Close'
import SkipNextIcon from '@mui/icons-material/SkipNext'
import PlayArrowIcon from '@mui/icons-material/PlayArrow'
import StopIcon from '@mui/icons-material/Stop'
import ExpandMoreIcon from '@mui/icons-material/ExpandMore'
import type { DebugSessionResponse, DebugSnapshotResponse } from '../hooks/useWorkflowDebugSession'
import type { DebugStartRefusal } from '../debugStartRefusal'
import { CompilationDiagnosticList } from '../../WorkflowSaveAnswerSummary'
import type { CompilationDiagnosticResponse } from '../../../../contracts/generated/automations'
import { Timestamp } from '../../../../lib/Timestamp'
import { pluralize } from '../../../../lib/plural'

interface DebugPanelProps {
  open: boolean
  onClose: () => void
  session: DebugSessionResponse | null
  snapshots: DebugSnapshotResponse[]
  latestSnapshot: DebugSnapshotResponse | null
  isPaused: boolean
  currentPauseNodeId: string | null
  breakpoints: string[]
  draftDiffers?: boolean
  isConnected: boolean
  commandError?: string | null
  commandPending?: boolean
  sessionLost?: boolean
  startRefusal?: DebugStartRefusal | null
  labelNode: (nodeId: string) => string
  describeProblem: (problem: CompilationDiagnosticResponse) => string

  onStep: () => void
  onStepInto: () => void
  onStepOver: () => void
  onResume: () => void
  onKill: () => void

  onFocusNode?: (nodeId: string) => void
}

export const DebugPanel: React.FC<DebugPanelProps> = ({
  open,
  onClose,
  session,
  snapshots,
  latestSnapshot,
  isPaused,
  currentPauseNodeId,
  breakpoints,
  draftDiffers = false,
  isConnected,
  commandError,
  commandPending = false,
  sessionLost = false,
  startRefusal,
  labelNode,
  describeProblem,
  onStep,
  onStepInto,
  onStepOver,
  onResume,
  onKill,
  onFocusNode,
}) => {
  const [expandedSection, setExpandedSection] = useState<string | false>('trace')

  const statusColor = (): 'default' | 'info' | 'warning' | 'success' | 'error' => {
    if (!session) return 'default'
    switch (session.status) {
      case 'Paused': return 'warning'
      case 'Running': return 'info'
      case 'Completed': return 'success'
      case 'Cancelled': return 'error'
      case 'Failed': return 'error'
      default: return 'default'
    }
  }

  const parsedInputs = (() => {
    if (!latestSnapshot?.inputsJson) return null
    try { return JSON.parse(latestSnapshot.inputsJson) } catch { return null }
  })()

  const parsedVariables = (() => {
    if (!latestSnapshot?.variablesJson) return null
    try { return JSON.parse(latestSnapshot.variablesJson) } catch { return null }
  })()

  return (
    <Drawer
      anchor="right"
      open={open}
      onClose={onClose}
      variant="persistent"
      sx={{ '& .MuiDrawer-paper': { width: 360, display: 'flex', flexDirection: 'column' } }}
    >
      <Box sx={{ display: 'flex', alignItems: 'center', px: 2, py: 1, borderBottom: 1, borderColor: 'divider' }}>
        <Typography variant="subtitle1" sx={{ fontWeight: 'bold', flexGrow: 1 }}>
          Debugger
        </Typography>
        {sessionLost ? (
          <Chip label="Session lost" size="small" color="warning" sx={{ mr: 1 }} />
        ) : isConnected ? (
          <Chip label="Connected" size="small" color="success" sx={{ mr: 1 }} />
        ) : (
          <Chip label="Disconnected" size="small" color="error" sx={{ mr: 1 }} />
        )}
        {session && (
          <Chip label={session.status} size="small" color={statusColor()} sx={{ mr: 1 }} />
        )}
        <IconButton size="small" onClick={onClose} aria-label="Close debug panel">
          <CloseIcon fontSize="small" />
        </IconButton>
      </Box>

      {startRefusal && (
        <Alert severity="error" data-testid="debug-start-refusal" sx={{ borderRadius: 0 }}>
          {startRefusal.detail}
          <CompilationDiagnosticList diagnostics={startRefusal.diagnostics} describe={describeProblem} />
        </Alert>
      )}

      {sessionLost && (
        <Alert severity="warning" data-testid="debug-session-lost" sx={{ borderRadius: 0 }}>
          The debugger lost this run, most likely because Reeve restarted, and cannot control it any more. A run that was
          moving goes on and does not stop at breakpoints. A run that was paused either goes on or is cancelled after a
          few minutes. The run history of this workflow shows how it ended. To step through it again, start a new debug
          session.
        </Alert>
      )}

      {commandError && (
        <Alert severity="warning" data-testid="debug-command-error" sx={{ borderRadius: 0 }}>{commandError}</Alert>
      )}

      <Box sx={{ px: 2, py: 1, borderBottom: 1, borderColor: 'divider' }}>
        <Stack direction="row" spacing={0.5} sx={{ alignItems: 'center' }}>
          <Tooltip title="Step (advance one node)">
            <span>
              <IconButton
                size="small"
                onClick={onStep}
                disabled={!isPaused || commandPending}
                aria-label="Step"
                data-testid="debug-step-button"
              >
                <SkipNextIcon fontSize="small" />
              </IconButton>
            </span>
          </Tooltip>
          <Tooltip title="Step into (enter sub-canvas)">
            <span>
              <IconButton
                size="small"
                onClick={onStepInto}
                disabled={!isPaused || commandPending}
                aria-label="Step into"
                data-testid="debug-step-into-button"
              >
                <SkipNextIcon fontSize="small" color={isPaused ? 'primary' : undefined} />
              </IconButton>
            </span>
          </Tooltip>
          <Tooltip title="Step over (skip sub-canvas)">
            <span>
              <IconButton
                size="small"
                onClick={onStepOver}
                disabled={!isPaused || commandPending}
                aria-label="Step over"
                data-testid="debug-step-over-button"
              >
                <SkipNextIcon fontSize="small" color={isPaused ? 'action' : undefined} />
              </IconButton>
            </span>
          </Tooltip>
          <Tooltip title="Resume (run until next breakpoint)">
            <span>
              <IconButton
                size="small"
                onClick={onResume}
                disabled={!isPaused || commandPending}
                aria-label="Resume"
                data-testid="debug-resume-button"
                color="success"
              >
                <PlayArrowIcon fontSize="small" />
              </IconButton>
            </span>
          </Tooltip>
          <Tooltip title="Kill (cancel run)">
            <span>
              <IconButton
                size="small"
                onClick={onKill}
                disabled={commandPending || (session?.status !== 'Running' && session?.status !== 'Paused')}
                aria-label="Kill"
                data-testid="debug-kill-button"
                color="error"
              >
                <StopIcon fontSize="small" />
              </IconButton>
            </span>
          </Tooltip>
        </Stack>
      </Box>

      {currentPauseNodeId && (
        <Box sx={{ px: 2, py: 1, bgcolor: 'warning.50', borderBottom: 1, borderColor: 'divider' }}>
          <Typography variant="caption" color="warningText" sx={{ fontWeight: 'bold' }}>
            Paused at:
          </Typography>
          <Typography
            variant="body2"
            sx={{ cursor: onFocusNode ? 'pointer' : 'default', wordBreak: 'break-all' }}
            onClick={() => onFocusNode?.(currentPauseNodeId)}
          >
            {labelNode(currentPauseNodeId)}
          </Typography>
        </Box>
      )}

      {draftDiffers && (
        <Box sx={{ px: 2, py: 1, borderBottom: 1, borderColor: 'divider' }}>
          <Typography variant="caption" color="textSecondary">
            A debug run uses the published version, so a breakpoint on a block that is only in the draft does not hold.
          </Typography>
        </Box>
      )}

      <Box sx={{ flexGrow: 1, overflowY: 'auto' }}>

        {parsedInputs && (
          <Accordion
            expanded={expandedSection === 'inputs'}
            onChange={(_, exp) => setExpandedSection(exp ? 'inputs' : false)}
            disableGutters
          >
            <AccordionSummary expandIcon={<ExpandMoreIcon />}>
              <Typography variant="body2" sx={{ fontWeight: 'bold' }}>Inputs</Typography>
            </AccordionSummary>
            <AccordionDetails sx={{ p: 1 }}>
              <Paper variant="outlined" sx={{ p: 1 }}>
                <pre style={{ margin: 0, fontSize: 11, whiteSpace: 'pre-wrap', wordBreak: 'break-all' }}>
                  {JSON.stringify(parsedInputs, null, 2)}
                </pre>
              </Paper>
            </AccordionDetails>
          </Accordion>
        )}

        {parsedVariables && (
          <Accordion
            expanded={expandedSection === 'variables'}
            onChange={(_, exp) => setExpandedSection(exp ? 'variables' : false)}
            disableGutters
          >
            <AccordionSummary expandIcon={<ExpandMoreIcon />}>
              <Typography variant="body2" sx={{ fontWeight: 'bold' }}>Variables in scope</Typography>
            </AccordionSummary>
            <AccordionDetails sx={{ p: 1 }}>
              <Paper variant="outlined" sx={{ p: 1 }}>
                <pre style={{ margin: 0, fontSize: 11, whiteSpace: 'pre-wrap', wordBreak: 'break-all' }}>
                  {JSON.stringify(parsedVariables, null, 2)}
                </pre>
              </Paper>
            </AccordionDetails>
          </Accordion>
        )}

        <Accordion
          expanded={expandedSection === 'trace'}
          onChange={(_, exp) => setExpandedSection(exp ? 'trace' : false)}
          disableGutters
        >
          <AccordionSummary expandIcon={<ExpandMoreIcon />}>
            <Typography variant="body2" sx={{ fontWeight: 'bold' }}>
              Trace ({pluralize(snapshots.length, 'pause')})
            </Typography>
          </AccordionSummary>
          <AccordionDetails sx={{ p: 0 }}>
            {snapshots.length === 0 ? (
              <Box sx={{ px: 2, py: 1 }}>
                <Typography variant="caption" color="textSecondary">
                  No snapshots captured yet.
                </Typography>
              </Box>
            ) : (
              <List dense disablePadding>
                {snapshots.map((snap, idx) => (
                  <ListItem
                    key={snap.id}
                    divider={idx < snapshots.length - 1}
                    sx={{ cursor: onFocusNode ? 'pointer' : 'default' }}
                    onClick={() => onFocusNode?.(snap.nodeId)}
                  >
                    <ListItemText
                      primary={
                        <Typography variant="body2">
                          {labelNode(snap.nodeId)}
                        </Typography>
                      }
                      secondary={<Timestamp value={snap.capturedAtUtc} variant="timeSeconds" />}
                    />
                    {snap.nodeId === currentPauseNodeId && (
                      <Chip label="current" size="small" color="warning" />
                    )}
                  </ListItem>
                ))}
              </List>
            )}
          </AccordionDetails>
        </Accordion>

        <Accordion
          expanded={expandedSection === 'breakpoints'}
          onChange={(_, exp) => setExpandedSection(exp ? 'breakpoints' : false)}
          disableGutters
        >
          <AccordionSummary expandIcon={<ExpandMoreIcon />}>
            <Typography variant="body2" sx={{ fontWeight: 'bold' }}>
              Breakpoints ({breakpoints.length})
            </Typography>
          </AccordionSummary>
          <AccordionDetails sx={{ p: 0 }}>
            {breakpoints.length === 0 ? (
              <Box sx={{ px: 2, py: 1 }}>
                <Typography variant="caption" color="textSecondary">
                  No breakpoints set. Right-click a canvas node to toggle.
                </Typography>
              </Box>
            ) : (
              <List dense disablePadding>
                {breakpoints.map((nodeId, idx) => (
                  <ListItem
                    key={nodeId}
                    divider={idx < breakpoints.length - 1}
                    sx={{ cursor: onFocusNode ? 'pointer' : 'default' }}
                    onClick={() => onFocusNode?.(nodeId)}
                  >
                    <ListItemText
                      primary={
                        <Stack direction="row" spacing={1} sx={{ alignItems: 'center' }}>
                          <Box
                            sx={{
                              width: 10,
                              height: 10,
                              borderRadius: '50%',
                              bgcolor: 'error.main',
                              flexShrink: 0,
                            }}
                          />
                          <Typography variant="body2">
                            {labelNode(nodeId)}
                          </Typography>
                        </Stack>
                      }
                    />
                  </ListItem>
                ))}
              </List>
            )}
          </AccordionDetails>
        </Accordion>

      </Box>

      <Divider />
      <Box sx={{ px: 2, py: 1 }}>
        <Typography variant="caption" color="textSecondary">
          Session: {session?.id?.slice(0, 8) ?? 'none'}
        </Typography>
      </Box>
    </Drawer>
  )
}
