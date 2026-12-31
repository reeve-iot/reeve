import { useState } from 'react'
import { ConfirmDialog } from './ConfirmDialog'

interface PendingInstall {
  version: string
  run: () => void
}

export function useYankedConfirm() {
  const [pending, setPending] = useState<PendingInstall | null>(null)

  const confirmIfYanked = (release: { yanked: boolean; version: string }, run: () => void) => {
    if (release.yanked) setPending({ version: release.version, run })
    else run()
  }

  const yankedConfirm = (
    <ConfirmDialog
      open={pending !== null}
      title="Yanked version"
      message={pending ? `This version (${pending.version}) has been yanked. Install it anyway?` : ''}
      confirmLabel="Install anyway"
      onConfirm={() => {
        setPending(null)
        pending?.run()
      }}
      onCancel={() => setPending(null)}
    />
  )

  return { confirmIfYanked, yankedConfirm }
}
