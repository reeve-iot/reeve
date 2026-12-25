import type { ReactNode } from 'react'
import { Box, ButtonBase, Collapse, List, ListItem, ListItemButton, Paper, Typography } from '@mui/material'
import ErrorOutlinedIcon from '@mui/icons-material/ErrorOutlined'
import ExpandMoreIcon from '@mui/icons-material/ExpandMore'
import type { CanvasPathSegment } from '@reeve-iot/workflow-core'
import { validationMessage, type ValidationSummary } from '../utils/validationSummary'
import type { ProblemToWord } from '../utils/problemText'

export interface CompileProblem {
  ruleId: string
  message: string
  nodeId: string | null
  portName?: string | null
  canvasPath: readonly CanvasPathSegment[]
}

type WordProblem = (problem: ProblemToWord) => string
type Focus = (nodeId: string | null, canvasPath: readonly CanvasPathSegment[]) => void

interface Row {
  key: string
  label: string
  message: string
  ruleId?: string
  nodeId: string | null
  canvasPath: readonly CanvasPathSegment[]
}

function rowsOfGroups(groups: ValidationSummary['groupedByNode'], wordProblem: WordProblem): Row[] {
  return groups.flatMap((group, g) => group.findings.map((finding, i) => ({
    key: `check:${g}:${i}`, label: group.nodeLabel,
    message: wordProblem({ ruleId: finding.ruleId, nodeId: finding.nodeId, message: validationMessage(finding) }),
    nodeId: group.nodeId, canvasPath: group.canvasPath,
  })))
}

function rowsOfProblems(
  problems: readonly CompileProblem[], labelProblem: (problem: CompileProblem) => string, wordProblem: WordProblem,
): Row[] {
  return problems.map((problem, i) => ({
    key: `compile:${i}`, label: labelProblem(problem), message: wordProblem(problem), ruleId: problem.ruleId,
    nodeId: problem.nodeId, canvasPath: problem.canvasPath,
  }))
}

function Section({ testId, title, rows, onFocus }: { testId: string; title: string; rows: readonly Row[]; onFocus: Focus }) {
  if (rows.length === 0) return null
  return (
    <Box data-testid={testId}>
      <Typography variant="overline" color="textSecondary" sx={{ px: 1.5 }}>{title}</Typography>
      <List dense disablePadding>
        {rows.map((row) => (
          <ListItem key={row.key} disablePadding>
            <ListItemButton onClick={() => onFocus(row.nodeId, row.canvasPath)}>
              <Box>
                <Typography variant="body2" component="strong">{row.label}</Typography>
                <Typography variant="body2">{row.message}</Typography>
                {row.ruleId !== undefined && <Typography variant="caption" color="textSecondary">{row.ruleId}</Typography>}
              </Box>
            </ListItemButton>
          </ListItem>
        ))}
      </List>
    </Box>
  )
}

const counted = (count: number, one: string, many: string) => (count === 0 ? [] : [`${count} ${count === 1 ? one : many}`])

export interface FindingsPanelProps {
  summary: ValidationSummary
  compile: readonly CompileProblem[]
  saved: readonly CompileProblem[]
  modelFindingCount: number
  modelFindings: ReactNode
  checking: boolean
  checkFailure: string | null
  open: boolean
  onToggle: () => void
  labelProblem: (problem: CompileProblem) => string
  wordProblem: WordProblem
  onFocus: Focus
}

export function FindingsPanel({
  summary, compile, saved, modelFindingCount, modelFindings, checking, checkFailure, open, onToggle, labelProblem, wordProblem, onFocus,
}: FindingsPanelProps) {
  const problemCount = summary.uniqueErrorCount + compile.length + saved.length
  const parts = [
    ...counted(problemCount, 'problem to fix', 'problems to fix'),
    ...counted(modelFindingCount, 'device problem', 'device problems'),
    ...counted(summary.uniqueWarningCount, 'warning', 'warnings'),
  ]
  if (parts.length === 0 && checkFailure === null) return null
  const color = problemCount + modelFindingCount > 0 || checkFailure !== null ? 'error.main' : 'warning.main'
  const state = checking ? ' (checking…)' : checkFailure !== null && parts.length > 0 ? ' (check failed)' : ''
  return (
    <Paper
      square elevation={0} data-testid="workflow-findings" data-checking={checking}
      sx={{ flexShrink: 0, borderTop: 2, borderColor: color, overflow: 'hidden' }}
    >
      <ButtonBase
        onClick={onToggle}
        aria-expanded={open}
        aria-controls="workflow-findings-body"
        data-testid="workflow-findings-toggle"
        sx={{ width: '100%', justifyContent: 'flex-start', gap: 1, px: 1.5, py: 1, color }}
      >
        <ErrorOutlinedIcon fontSize="small" />
        <Typography variant="subtitle2" component="span" role="status" sx={{ flexGrow: 1, textAlign: 'left', opacity: checking ? 0.7 : 1 }}>
          {parts.length > 0 ? parts.join(', ') : 'The server could not check this draft'}
          {state}
        </Typography>
        <ExpandMoreIcon fontSize="small" sx={{ transform: open ? 'none' : 'rotate(180deg)' }} />
      </ButtonBase>
      <Collapse in={open} unmountOnExit>
        <Box id="workflow-findings-body" sx={{ maxHeight: 'min(40vh, 320px)', overflowY: 'auto', opacity: checking ? 0.7 : 1 }}>
          {checkFailure !== null && (
            <Typography variant="body2" sx={{ px: 1.5, py: 1 }} data-testid="workflow-compile-check-failure">
              The server's check of this draft failed, so the problems below may be out of date: {checkFailure}
            </Typography>
          )}
          <Section
            testId="workflow-live-problems" title="To fix before this workflow can run"
            rows={[...rowsOfGroups(summary.groupedByNode, wordProblem), ...rowsOfProblems(compile, labelProblem, wordProblem)]} onFocus={onFocus}
          />
          <Section testId="workflow-compile-markers" title="From the last save" rows={rowsOfProblems(saved, labelProblem, wordProblem)} onFocus={onFocus} />
          {modelFindings}
          <Section
            testId="workflow-warnings" title="Warnings: saving is still allowed"
            rows={rowsOfGroups(summary.groupedWarningsByNode, wordProblem)} onFocus={onFocus}
          />
        </Box>
      </Collapse>
    </Paper>
  )
}
