import Alert from '@mui/material/Alert'

export function SourceSwitchNotice({ fromSlug, version }: { fromSlug: string; version: string | null }) {
  return (
    <Alert severity="warning" data-testid="source-switch-notice" sx={{ mb: 2 }}>
      This plugin is installed from {fromSlug}. Installing{version ? ` v${version}` : ''} from this repository switches
      its source: the existing instances keep their settings and run this repository&apos;s release, and no new
      instance is created.
    </Alert>
  )
}
