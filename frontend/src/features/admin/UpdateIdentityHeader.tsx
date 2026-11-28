import Box from '@mui/material/Box'
import Typography from '@mui/material/Typography'

export function UpdateIdentityHeader({
  instanceName,
  currentVersion,
  targetVersion,
}: {
  instanceName: string | null
  currentVersion: string | null
  targetVersion: string | null
}) {
  return (
    <Box data-testid="update-identity-header">
      <Typography variant="subtitle2" color="textSecondary">Updating instance</Typography>
      <Typography variant="body2" sx={{ fontWeight: 600 }}>{instanceName}</Typography>
      <Typography variant="body2" color="textSecondary">
        {currentVersion ? `v${currentVersion} → v${targetVersion}` : `to v${targetVersion}`}
      </Typography>
    </Box>
  )
}
