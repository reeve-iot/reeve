import { useId } from 'react'
import Divider from '@mui/material/Divider'
import Stack from '@mui/material/Stack'
import Typography from '@mui/material/Typography'
import { sectionSlug } from './workloadParameters'

export interface ParameterSectionGroupProps {
  title: string
  divider: boolean
  children: React.ReactNode
}

export function ParameterSectionGroup({ title, divider, children }: ParameterSectionGroupProps) {
  const headingId = useId()
  return (
    <Stack
      spacing={1}
      role="group"
      aria-labelledby={headingId}
      data-testid={`workload-parameter-section-${sectionSlug(title)}`}
    >
      {divider ? <Divider sx={{ pt: 1 }} /> : null}
      <Typography
        id={headingId}
        variant="overline"
        color="textSecondary"
        title={title}
        sx={{
          display: 'block',
          overflow: 'hidden',
          textOverflow: 'ellipsis',
          whiteSpace: 'nowrap',
          lineHeight: 1.6,
        }}
      >
        {title}
      </Typography>
      <Stack spacing={2}>{children}</Stack>
    </Stack>
  )
}
