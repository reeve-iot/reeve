import { useState } from 'react'
import Box from '@mui/material/Box'
import Stack from '@mui/material/Stack'
import TextField from '@mui/material/TextField'
import Typography from '@mui/material/Typography'
import FormHelperText from '@mui/material/FormHelperText'
import Alert from '@mui/material/Alert'
import FileCopyIcon from '@mui/icons-material/FileCopy'
import IconButton from '@mui/material/IconButton'
import { resolveApiUrl } from '../../lib/env'

interface WebhookTriggerFormProps {
  configurationJson: string
  onChange: (json: string) => void
  disabled: boolean
}

export function WebhookTriggerForm({
  configurationJson,
  onChange,
  disabled,
}: WebhookTriggerFormProps) {
  const [copiedToClipboard, setCopiedToClipboard] = useState(false)

  let webhookId = ''
  let secret = ''

  try {
    const config = JSON.parse(configurationJson)
    webhookId = config.webhookId || ''
    secret = config.secret || ''
  } catch {
  }

  const handleWebhookIdChange = (newId: string) => {
    const config = {
      webhookId: newId,
      secret: secret || undefined,
    }
    const json = JSON.stringify(config)
    onChange(json)
  }

  const handleSecretChange = (newSecret: string) => {
    const config = {
      webhookId,
      secret: newSecret || undefined,
    }
    const json = JSON.stringify(config)
    onChange(json)
  }

  const webhookIdHasEdgeWhitespace = webhookId !== webhookId.trim()

  const webhookUrl = webhookId
    ? resolveApiUrl(`/api/automations/triggers/webhook/${webhookId}`)
    : 'URL will be generated when webhook ID is set'

  const copyWebhookUrl = async () => {
    if (webhookId) {
      try {
        await navigator.clipboard.writeText(webhookUrl)
        setCopiedToClipboard(true)
        setTimeout(() => setCopiedToClipboard(false), 2000)
      } catch {
      }
    }
  }

  return (
    <Stack spacing={2}>
      <TextField
        label="Webhook ID"
        value={webhookId}
        onChange={(e) => handleWebhookIdChange(e.target.value)}
        disabled={disabled}
        size="small"
        error={webhookIdHasEdgeWhitespace}
        helperText={
          webhookIdHasEdgeWhitespace
            ? 'A webhook identifier cannot start or end with whitespace.'
            : 'A unique identifier for this webhook. Use this ID in your webhook URL.'
        }
        fullWidth
      />

      <TextField
        label="Secret (optional)"
        type="password"
        value={secret}
        onChange={(e) => handleSecretChange(e.target.value)}
        disabled={disabled}
        size="small"
        helperText="Optional secret for validating incoming requests via X-Webhook-Secret header."
        fullWidth
      />

      <Box
        sx={{
          p: 2,
          backgroundColor: 'surface.inset',
          borderRadius: 1,
          border: '1px solid',
          borderColor: 'divider',
        }}
      >
        <Typography variant="subtitle2" sx={{ mb: 1 }}>
          Webhook URL
        </Typography>
        <Box
          sx={{
            display: 'flex',
            alignItems: 'center',
            gap: 1,
          }}
        >
          <Typography
            variant="body2"
            sx={{
              fontFamily: 'monospace',
              flex: 1,
              p: 1,
              backgroundColor: 'background.paper',
              borderRadius: 0.5,
              wordBreak: 'break-all',
            }}
          >
            {webhookUrl}
          </Typography>
          <IconButton
            size="small"
            onClick={copyWebhookUrl}
            disabled={!webhookId}
            color={copiedToClipboard ? 'success' : 'default'}
            title="Copy webhook URL to clipboard"
          >
            <FileCopyIcon fontSize="small" />
          </IconButton>
        </Box>
        {copiedToClipboard && (
          <FormHelperText sx={{ color: 'successText.main', mt: 1 }}>
            URL copied to clipboard!
          </FormHelperText>
        )}
      </Box>

      <Alert severity="info">
        Send POST requests to the webhook URL above to trigger this automation. Include the X-Webhook-Secret header if you configured a secret.
      </Alert>
    </Stack>
  )
}
