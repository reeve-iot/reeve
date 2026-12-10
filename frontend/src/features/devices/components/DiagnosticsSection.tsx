import { createContext, useCallback, useContext, useMemo, useState, type ReactNode } from 'react'
import Accordion from '@mui/material/Accordion'
import AccordionDetails from '@mui/material/AccordionDetails'
import AccordionSummary from '@mui/material/AccordionSummary'
import Paper from '@mui/material/Paper'
import Typography from '@mui/material/Typography'
import ExpandMoreIcon from '@mui/icons-material/ExpandMore'
import { readExpandedBlocks, writeExpandedBlocks } from './diagnosticsBlocks'
import { useDiagnosticsVisible } from './useDiagnosticsVisible'

interface DiagnosticsState {
  expanded: ReadonlySet<string>
  toggle: (id: string, open: boolean) => void
}

const DiagnosticsContext = createContext<DiagnosticsState | null>(null)

export function DiagnosticsSection({ children }: { children: ReactNode }) {
  const visible = useDiagnosticsVisible()
  const [expanded, setExpanded] = useState<ReadonlySet<string>>(readExpandedBlocks)

  const toggle = useCallback(
    (id: string, open: boolean) => {
      const next = new Set(expanded)
      if (open) next.add(id)
      else next.delete(id)
      writeExpandedBlocks(next)
      setExpanded(next)
    },
    [expanded],
  )

  const state = useMemo(() => ({ expanded, toggle }), [expanded, toggle])

  if (!visible) return null

  return (
    <DiagnosticsContext.Provider value={state}>
      <Paper elevation={1} component="section" aria-label="Diagnostics" sx={{ p: 3 }}>
        {children}
      </Paper>
    </DiagnosticsContext.Provider>
  )
}

export function DiagnosticsBlock({
  id,
  title,
  count,
  children,
}: {
  id: string
  title: string
  count?: number
  children: ReactNode
}) {
  const diagnostics = useContext(DiagnosticsContext)
  if (diagnostics === null) return null
  const label = count === undefined ? title : `${title} · ${count}`

  return (
    <Accordion
      variant="outlined"
      disableGutters
      expanded={diagnostics.expanded.has(id)}
      onChange={(_event, open) => diagnostics.toggle(id, open)}
      slotProps={{ heading: { component: 'h4' }, transition: { unmountOnExit: true } }}
      sx={{ '&:not(:last-of-type)': { borderBottom: 0 }, '&::before': { display: 'none' } }}
    >
      <AccordionSummary expandIcon={<ExpandMoreIcon />}>
        <Typography variant="subtitle2" component="span" sx={{ fontWeight: 600 }}>
          {label}
        </Typography>
      </AccordionSummary>
      <AccordionDetails>{children}</AccordionDetails>
    </Accordion>
  )
}
