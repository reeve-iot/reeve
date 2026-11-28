import Alert from '@mui/material/Alert'
import AlertTitle from '@mui/material/AlertTitle'
import Box from '@mui/material/Box'

export interface PluginRemovalNotice {
  pluginDisplayName: string
  notice: string
}

export function PluginRemovalNotices({ notices }: { notices: readonly PluginRemovalNotice[] }) {
  if (notices.length === 0) return null
  return (
    <Box sx={{ mt: 2, display: 'flex', flexDirection: 'column', gap: 1 }}>
      {notices.map((entry, index) => (
        <Alert key={`${index}:${entry.pluginDisplayName}`} severity="warning" role="note">
          <AlertTitle>{`${entry.pluginDisplayName || 'The plugin'} notes`}</AlertTitle>
          {entry.notice}
        </Alert>
      ))}
    </Box>
  )
}
