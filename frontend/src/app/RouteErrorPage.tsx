import Button from '@mui/material/Button'
import { FullPageMessage } from '../features/ui/States'

export type RouteErrorScope = 'page' | 'screen'

const DESCRIPTIONS: Record<RouteErrorScope, string> = {
  page: 'This page stopped working. Reload to try again; the rest of the app is not affected.',
  screen: 'This screen stopped working. Reload to try again.',
}

export function RouteErrorPage({ scope }: { scope: RouteErrorScope }) {
  return (
    <FullPageMessage
      title="Something went wrong"
      description={DESCRIPTIONS[scope]}
      action={
        <Button variant="contained" onClick={() => window.location.reload()}>
          Reload
        </Button>
      }
    />
  )
}
