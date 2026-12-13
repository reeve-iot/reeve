import { useMemo, useState } from 'react'
import {
  manifestHasDeployment,
  parseManifest,
  type InstallTarget,
  type PluginInstallDialogProps,
} from './pluginInstallShared'
import { SingleStageInstallDialog } from './SingleStageInstallDialog'
import { WorkloadInstallWizard } from './WorkloadInstallWizard'

interface LatchedTarget {
  seedKey: string | null
  target: InstallTarget
}

export function PluginInstallDialog(props: PluginInstallDialogProps) {
  const manifest = useMemo(() => parseManifest(props.manifestJson), [props.manifestJson])
  const isDeployment = useMemo(() => manifestHasDeployment(manifest), [manifest])
  const [latched, setLatched] = useState<LatchedTarget | null>(null)

  if (props.open && (latched === null || latched.seedKey !== props.seedKey)) {
    setLatched({ seedKey: props.seedKey, target: props.target })
  } else if (!props.open && latched !== null) {
    setLatched(null)
  }

  const target = props.open && latched !== null && latched.seedKey === props.seedKey ? latched.target : props.target

  if (isDeployment) {
    return <WorkloadInstallWizard {...props} target={target} manifest={manifest} />
  }
  return <SingleStageInstallDialog {...props} target={target} manifest={manifest} />
}
