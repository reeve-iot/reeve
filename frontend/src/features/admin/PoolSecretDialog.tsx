import { useState } from 'react'
import Alert from '@mui/material/Alert'
import Button from '@mui/material/Button'
import Checkbox from '@mui/material/Checkbox'
import Dialog from '@mui/material/Dialog'
import DialogActions from '@mui/material/DialogActions'
import DialogContent from '@mui/material/DialogContent'
import DialogTitle from '@mui/material/DialogTitle'
import Divider from '@mui/material/Divider'
import FormControlLabel from '@mui/material/FormControlLabel'
import Paper from '@mui/material/Paper'
import Stack from '@mui/material/Stack'
import TextField from '@mui/material/TextField'
import Typography from '@mui/material/Typography'
import { copyToClipboard } from '../../lib/clipboard'
import {
  composeSnippet,
  composeTokenFile,
  helmSnippet,
  overlayEnvLines,
  POOL_IMAGE_NOTE,
  POOL_OVERLAY_FILE,
  POOL_OVERLAY_TOKEN_FILE,
  POOL_URL_HINT,
  POOL_URL_PLACEHOLDER,
} from './pluginPoolSnippets'

interface PoolSecretDialogProps {
  poolId: string
  token: string
  rotated: boolean
  onDone: () => void
}

type CopyOutcome = { what: string; ok: boolean } | null

export function PoolSecretDialog({ poolId, token, rotated, onDone }: PoolSecretDialogProps) {
  const [url, setUrl] = useState(() => window.location.origin)
  const [acknowledged, setAcknowledged] = useState(false)
  const [copyOutcome, setCopyOutcome] = useState<CopyOutcome>(null)

  const input = { poolId, token, url: url.trim() === '' ? POOL_URL_PLACEHOLDER : url.trim() }
  const overlayEnv = overlayEnvLines(input)
  const compose = composeSnippet(input)
  const composeTokenPath = composeTokenFile(poolId)
  const helm = helmSnippet(input)

  const copy = (what: string, text: string) => {
    void copyToClipboard(text).then((ok) => setCopyOutcome({ what, ok }))
  }

  return (
    <Dialog open maxWidth="md" fullWidth aria-labelledby="pool-secret-title">
      <DialogTitle id="pool-secret-title">
        {rotated ? `New token for pool ${poolId}` : `Pool ${poolId} created`}
      </DialogTitle>
      <DialogContent>
        <Stack spacing={2} sx={{ mt: 1 }}>
          <Alert severity="warning">
            This is the only time the token is shown. Copy it now: it cannot be read again, only replaced
            by a new one.
          </Alert>
          <TextField
            label="Token"
            size="small"
            fullWidth
            value={token}
            slotProps={{
              htmlInput: { readOnly: true, 'data-testid': 'pool-token', style: { fontFamily: 'monospace' } },
            }}
          />
          <Button variant="outlined" size="small" sx={{ alignSelf: 'flex-start' }} onClick={() => copy('Token', token)}>
            Copy token
          </Button>
          <Typography variant="subtitle2">Beside the backend’s own Compose stack</Typography>
          <Typography variant="body2" color="textSecondary">
            Run the overlay {POOL_OVERLAY_FILE} with this line in the .env file beside the stack.
          </Typography>
          <Paper variant="outlined" sx={{ p: 1.5, overflowX: 'auto' }}>
            <pre data-testid="pool-overlay-env" style={{ margin: 0, fontSize: 12 }}>{overlayEnv}</pre>
          </Paper>
          <Button variant="outlined" size="small" sx={{ alignSelf: 'flex-start' }} onClick={() => copy('Overlay variable', overlayEnv)}>
            Copy overlay variable
          </Button>
          <Typography variant="body2" color="textSecondary">
            Paste the token, alone, into the file{' '}
            <code data-testid="pool-overlay-token-file">{POOL_OVERLAY_TOKEN_FILE}</code>. The overlay reads it as a
            Compose secret; the pool’s user must be able to read it: readable by UID 1654, for example owned by
            1654:1654 with mode 0400.
          </Typography>
          <Typography variant="subtitle2">On another machine of the site</Typography>
          <TextField
            label="URL the pool dials"
            size="small"
            fullWidth
            value={url}
            onChange={(e) => setUrl(e.target.value)}
            helperText={POOL_URL_HINT}
          />
          <Typography variant="body2" color="textSecondary">{POOL_IMAGE_NOTE}</Typography>
          <Typography variant="subtitle2">Docker Compose</Typography>
          <Paper variant="outlined" sx={{ p: 1.5, overflowX: 'auto' }}>
            <pre data-testid="pool-compose-snippet" style={{ margin: 0, fontSize: 12 }}>{compose}</pre>
          </Paper>
          <Button variant="outlined" size="small" sx={{ alignSelf: 'flex-start' }} onClick={() => copy('Compose snippet', compose)}>
            Copy Compose snippet
          </Button>
          <Typography variant="body2" color="textSecondary">
            Paste the token, alone, into the file{' '}
            <code data-testid="pool-compose-token-file">{composeTokenPath}</code> beside the Compose file. The pool’s
            user must be able to read it: readable by UID 1654, for example owned by 1654:1654 with mode 0400.
          </Typography>
          <Divider />
          <Typography variant="subtitle2">Helm values</Typography>
          <Paper variant="outlined" sx={{ p: 1.5, overflowX: 'auto' }}>
            <pre data-testid="pool-helm-snippet" style={{ margin: 0, fontSize: 12 }}>{helm}</pre>
          </Paper>
          <Button variant="outlined" size="small" sx={{ alignSelf: 'flex-start' }} onClick={() => copy('Helm values', helm)}>
            Copy Helm values
          </Button>
          {copyOutcome?.ok === true && <Alert severity="success">{copyOutcome.what} copied to the clipboard.</Alert>}
          {copyOutcome?.ok === false && (
            <Alert severity="warning">
              The copy failed: this browser would not let the page use the clipboard, which is normal on a
              server reached over plain http. Select the text above and copy it by hand before you continue.
            </Alert>
          )}
          <FormControlLabel
            control={<Checkbox checked={acknowledged} onChange={(e) => setAcknowledged(e.target.checked)} />}
            label="I have saved the token"
          />
        </Stack>
      </DialogContent>
      <DialogActions>
        <Button variant="contained" disabled={!acknowledged} onClick={onDone}>
          Done
        </Button>
      </DialogActions>
    </Dialog>
  )
}
