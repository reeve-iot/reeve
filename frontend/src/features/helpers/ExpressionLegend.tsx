import Box from '@mui/material/Box'
import Typography from '@mui/material/Typography'
import type { ReferenceNames } from './helperReferences'

export function ExpressionLegend({ body, names }: { body: string; names: ReferenceNames }) {
  const reads = names.reads(body)
  if (reads.length === 0) return null
  return (
    <Box component="ul" aria-label="Values this expression reads" data-testid="expression-legend" sx={{ m: 0, mt: 0.5, pl: 2.5 }}>
      {reads.map((entry) => (
        <Typography key={entry} component="li" variant="caption" color="textSecondary">{entry}</Typography>
      ))}
    </Box>
  )
}
