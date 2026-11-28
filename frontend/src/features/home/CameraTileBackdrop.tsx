import Box from '@mui/material/Box'
import Typography from '@mui/material/Typography'
import VideocamOutlinedIcon from '@mui/icons-material/VideocamOutlined'

interface CameraTileBackdropProps {
  hiddenReason: string | null
}

export function CameraTileBackdrop({ hiddenReason }: CameraTileBackdropProps) {
  return (
    <Box aria-hidden sx={{ position: 'absolute', inset: 0, overflow: 'hidden', bgcolor: 'grey.900' }}>
      <Box
        sx={{
          position: 'absolute',
          inset: 0,
          color: 'grey.400',
          display: 'flex',
          flexDirection: 'column',
          alignItems: 'center',
          justifyContent: 'center',
          gap: 0.5,
        }}
      >
        <VideocamOutlinedIcon sx={{ fontSize: 32 }} />
        <Typography variant="caption">{hiddenReason ?? 'Tap to open'}</Typography>
      </Box>
      <Box
        sx={{
          position: 'absolute',
          inset: 0,
          bgcolor: 'common.black',
          opacity: 0.5,
          maskImage: 'linear-gradient(black, transparent 80%)',
        }}
      />
    </Box>
  )
}
