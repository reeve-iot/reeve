import { useState } from 'react'
import Box from '@mui/material/Box'
import Button from '@mui/material/Button'
import Card from '@mui/material/Card'
import CardContent from '@mui/material/CardContent'
import Typography from '@mui/material/Typography'
import { AdoptWorkloadDialog } from './AdoptWorkloadDialog'

export function AdoptWorkloadCard({ canApprove }: { canApprove: boolean }) {
  const [open, setOpen] = useState(false)

  return (
    <Card elevation={1} sx={{ borderRadius: 2 }} data-testid="adopt-workload-card">
      <CardContent sx={{ p: 3 }}>
        <Typography variant="overline" color="primary" sx={{ fontWeight: 600, display: 'block' }}>
          Migration
        </Typography>
        <Typography variant="h6" sx={{ fontWeight: 600 }} gutterBottom>
          Adopt existing workloads
        </Typography>
        <Typography variant="body2" color="textSecondary" sx={{ mb: 2 }}>
          Take over cluster resources that carry a Reeve instance label but that this installation does not
          manage: what another installation left behind, whose volumes a new install can then restore, or a workload
          you deployed yourself. Ownership evidence is verified before anything changes.
        </Typography>
        <Box>
          <Button variant="outlined" onClick={() => setOpen(true)} data-testid="open-adopt-dialog">
            Detect adoptable workloads
          </Button>
        </Box>
      </CardContent>

      <AdoptWorkloadDialog open={open} onClose={() => setOpen(false)} canApprove={canApprove} />
    </Card>
  )
}
