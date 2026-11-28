import type { ReactNode } from 'react'
import Dialog from '@mui/material/Dialog'
import Box from '@mui/material/Box'
import Typography from '@mui/material/Typography'
import IconButton from '@mui/material/IconButton'
import CloseIcon from '@mui/icons-material/Close'

interface CameraFullscreenOverlayProps {
  open: boolean
  label: string
  onClose: () => void
  children: ReactNode
}

export function CameraFullscreenOverlay({ open, label, onClose, children }: CameraFullscreenOverlayProps) {
  return (
    <Dialog open={open} onClose={onClose} fullScreen>
      <Box sx={{ display: 'flex', flexDirection: 'column', height: '100%', bgcolor: 'black' }}>
        <Box
          sx={{
            display: 'flex',
            alignItems: 'center',
            px: 2,
            py: 1,
            bgcolor: 'rgba(0,0,0,0.7)',
            flexShrink: 0,
          }}
        >
          {/* eslint-disable-next-line no-restricted-syntax -- ink over a picture or its dark scrim, white in both schemes */}
          <Typography variant="subtitle1" sx={{ color: 'white', flex: 1 }}>
            {label}
          </Typography>
          {/* eslint-disable-next-line no-restricted-syntax -- ink over a picture or its dark scrim, white in both schemes */}
          <IconButton onClick={onClose} size="small" sx={{ color: 'white' }} aria-label="close fullscreen">
            <CloseIcon />
          </IconButton>
        </Box>
        <Box sx={{ flex: 1, overflow: 'hidden' }}>{children}</Box>
      </Box>
    </Dialog>
  )
}
