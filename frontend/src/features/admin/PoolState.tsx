import Typography from '@mui/material/Typography'
import { Timestamp } from '../../lib/Timestamp'
import type { PluginPoolResponse } from '../../contracts/generated/plugins'

export function PoolState({ pool }: { pool: PluginPoolResponse }) {
  return (
    <>
      {pool.connected ? (
        <Typography variant="body2" color="textSecondary">
          Connected since <Timestamp value={pool.since} />
          {pool.build ? <>. Build {pool.build}.</> : null}
        </Typography>
      ) : pool.since ? (
        <Typography variant="body2" color="textSecondary">
          Not connected since <Timestamp value={pool.since} />
        </Typography>
      ) : (
        <Typography variant="body2" color="textSecondary">
          This backend replica holds no client for this pool
        </Typography>
      )}
      {pool.python && <Typography variant="body2" color="textSecondary">{pool.python}</Typography>}
    </>
  )
}
