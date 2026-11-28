import type { SxProps, Theme } from '@mui/material/styles'

export const BELOW_OVERLAYS_TOAST_SX: SxProps<Theme> = { zIndex: (theme) => theme.zIndex.drawer - 1 }
