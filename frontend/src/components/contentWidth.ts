import type { Theme } from '@mui/material/styles'

export const contentWidthSx = (theme: Theme) => ({ width: '100%', maxWidth: theme.reeve.width.content, mx: 'auto' }) as const
