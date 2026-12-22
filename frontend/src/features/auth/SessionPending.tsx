import { skipToken, useQuery } from '@tanstack/react-query'
import Link from '@mui/material/Link'
import { Link as RouterLink } from 'react-router-dom'
import type { CurrentUser } from '../../contracts/generated/identity'
import { queryKeys } from '../../lib/queryKeys'
import { FullPageMessage } from '../ui/States'
import { endSession } from './endSession'

export function SessionPending() {
  const { errorUpdateCount } = useQuery<CurrentUser>({ queryKey: queryKeys.auth.me, queryFn: skipToken })

  if (errorUpdateCount === 0) {
    return <FullPageMessage title="Loading Reeve" description="Preparing your session…" showSpinner />
  }

  return (
    <FullPageMessage
      title="Reeve is not answering."
      description="Trying again."
      showSpinner
      action={
        <Link component={RouterLink} to="/login" onClick={endSession}>
          Go to sign-in
        </Link>
      }
    />
  )
}
