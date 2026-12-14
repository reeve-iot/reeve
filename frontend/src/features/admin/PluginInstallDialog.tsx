import { useMemo, useState } from 'react'
import {
  manifestHasDeployment,
  parseManifest,
  type InstallTarget,
  type PluginInstallDialogProps,
} from './pluginInstallShared'
import { SingleStageInstallDialog } from './SingleStageInstallDialog'
import { WorkloadInstallWizard } from './WorkloadInstallWizard'

interface LatchedSession {
  seedKey: string | null
  target: InstallTarget
  title: string | undefined
  sourceSwitchFrom: string | null | undefined
  currentVersion: string | null | undefined
}

export function PluginInstallDialog(props: PluginInstallDialogProps) {
  const manifest = useMemo(() => parseManifest(props.manifestJson), [props.manifestJson])
  const isDeployment = useMemo(() => manifestHasDeployment(manifest), [manifest])
  const [latched, setLatched] = useState<LatchedSession | null>(null)

  if (props.open && (latched === null || latched.seedKey !== props.seedKey)) {
    setLatched({
      seedKey: props.seedKey,
      target: props.target,
      title: props.title,
      sourceSwitchFrom: props.sourceSwitchFrom,
      currentVersion: props.currentVersion,
    })
  } else if (!props.open && latched !== null) {
    setLatched(null)
  }

  const session =
    props.open && latched !== null && latched.seedKey === props.seedKey
      ? {
          target: latched.target,
          title: latched.title,
          sourceSwitchFrom: latched.sourceSwitchFrom,
          currentVersion: latched.currentVersion,
        }
      : {
          target: props.target,
          title: props.title,
          sourceSwitchFrom: props.sourceSwitchFrom,
          currentVersion: props.currentVersion,
        }

  if (isDeployment) {
    return <WorkloadInstallWizard {...props} {...session} manifest={manifest} />
  }
  return <SingleStageInstallDialog {...props} {...session} manifest={manifest} />
}
