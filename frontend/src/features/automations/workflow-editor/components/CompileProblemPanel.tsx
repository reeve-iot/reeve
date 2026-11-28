import { Box, ButtonBase, Collapse, List, ListItem, ListItemButton, Paper, Typography } from '@mui/material'
import ErrorOutlinedIcon from '@mui/icons-material/ErrorOutlined'
import ExpandMoreIcon from '@mui/icons-material/ExpandMore'
import type { CanvasPathSegment } from '@reeve-iot/workflow-core'

export interface CompileProblem {
  ruleId: string
  message: string
  nodeId: string | null
  portName?: string | null
  canvasPath: readonly CanvasPathSegment[]
}

type Focus = (nodeId: string | null, canvasPath: readonly CanvasPathSegment[]) => void
type Label = (problem: CompileProblem) => string

function ProblemSection({ testId, title, problems, labelProblem, onFocus }: {
  testId: string
  title: string
  problems: readonly CompileProblem[]
  labelProblem: Label
  onFocus: Focus
}) {
  if (problems.length === 0) return null
  return (
    <Box data-testid={testId}>
      <Typography variant="overline" color="textSecondary" sx={{ px: 1.5 }}>{title}</Typography>
      <List dense disablePadding>
        {problems.map((problem, i) => (
          <ListItem key={`${problem.nodeId ?? ''}:${problem.portName ?? ''}:${problem.ruleId}:${i}`} disablePadding>
            <ListItemButton onClick={() => onFocus(problem.nodeId, problem.canvasPath)}>
              <Box>
                <Typography variant="body2" component="strong">{labelProblem(problem)}</Typography>
                <Typography variant="body2">{problem.message}</Typography>
                <Typography variant="caption" color="textSecondary">{problem.ruleId}</Typography>
              </Box>
            </ListItemButton>
          </ListItem>
        ))}
      </List>
    </Box>
  )
}

export function CompileProblemPanel({
  compile,
  saved,
  checking,
  checkFailure,
  open,
  onToggle,
  labelProblem,
  onFocus,
}: {
  compile: readonly CompileProblem[]
  saved: readonly CompileProblem[]
  checking: boolean
  checkFailure: string | null
  open: boolean
  onToggle: () => void
  labelProblem: Label
  onFocus: Focus
}) {
  const count = compile.length + saved.length
  return (
    <Paper variant="outlined" data-testid="workflow-compile-problems" data-checking={checking} sx={{ borderColor: 'error.main', overflow: 'hidden' }}>
      <ButtonBase
        onClick={onToggle}
        aria-expanded={open}
        aria-controls="workflow-compile-problems-body"
        sx={{ width: '100%', justifyContent: 'flex-start', gap: 1, px: 1.5, py: 1, color: 'error.main' }}
      >
        <ErrorOutlinedIcon fontSize="small" />
        <Typography variant="subtitle2" component="span" role="status" sx={{ flexGrow: 1, textAlign: 'left', opacity: checking ? 0.7 : 1 }}>
          {count > 0 ? `${count} problem(s) found by the server` : 'The server could not check this draft'}
          {checking ? ' (checking…)' : checkFailure !== null && count > 0 ? ' (check failed)' : ''}
        </Typography>
        <ExpandMoreIcon fontSize="small" sx={{ transform: open ? 'rotate(180deg)' : 'none' }} />
      </ButtonBase>
      <Collapse in={open} unmountOnExit>
        <Box id="workflow-compile-problems-body" sx={{ maxHeight: 'min(40vh, 320px)', overflowY: 'auto', opacity: checking ? 0.7 : 1 }}>
          {checkFailure !== null && (
            <Typography variant="body2" sx={{ px: 1.5, py: 1 }} data-testid="workflow-compile-check-failure">
              The server's check of this draft failed, so the problems below may be out of date: {checkFailure}
            </Typography>
          )}
          <ProblemSection testId="workflow-live-compile-problems" title="Compiling the draft" problems={compile} labelProblem={labelProblem} onFocus={onFocus} />
          <ProblemSection testId="workflow-compile-markers" title="From the last save" problems={saved} labelProblem={labelProblem} onFocus={onFocus} />
        </Box>
      </Collapse>
    </Paper>
  )
}
