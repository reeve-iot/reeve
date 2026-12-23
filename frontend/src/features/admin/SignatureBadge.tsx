import Chip from '@mui/material/Chip'
import Tooltip from '@mui/material/Tooltip'
import { PluginSignatureStatus } from '../../contracts/generated/plugins'

interface SignatureBadgeProps {
  status: PluginSignatureStatus
  signedBy?: string | null
  rejectionReason?: string | null
}

export function SignatureBadge({ status, signedBy, rejectionReason }: SignatureBadgeProps) {
  if (status === PluginSignatureStatus.Verified) {
    const tooltipText = signedBy
      ? `Verified by ${signedBy}`
      : 'Signature verified — the plugin files are unchanged since they were signed.'
    return (
      <Tooltip title={tooltipText} placement="top">
        <Chip
          label="Verified"
          color="success"
          size="small"
          variant="outlined"
          data-testid="signature-badge-verified"
        />
      </Tooltip>
    )
  }

  if (status === PluginSignatureStatus.Unsigned) {
    return (
      <Tooltip title="No signature — install at your own risk." placement="top">
        <Chip
          label="Unsigned"
          color="default"
          size="small"
          variant="outlined"
          data-testid="signature-badge-unsigned"
        />
      </Tooltip>
    )
  }

  if (status === PluginSignatureStatus.VerificationFailed) {
    const tooltipText = rejectionReason
      ? `Verification failed: ${rejectionReason}`
      : 'Signature verification failed — the plugin files may have been tampered with.'
    return (
      <Tooltip title={tooltipText} placement="top">
        <Chip
          label="Verification failed"
          color="error"
          size="small"
          variant="outlined"
          data-testid="signature-badge-failed"
        />
      </Tooltip>
    )
  }

  return (
    <Tooltip title="Signature status unknown — plugin may have been installed before signing was enabled." placement="top">
      <Chip
        label="Unknown"
        color="default"
        size="small"
        variant="outlined"
        data-testid="signature-badge-unknown"
      />
    </Tooltip>
  )
}
