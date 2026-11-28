import { useMemo } from 'react'
import { manifestHasDeployment, parseManifest, type PluginInstallDialogProps } from './pluginInstallShared'
import { SingleStageInstallDialog } from './SingleStageInstallDialog'
import { WorkloadInstallWizard } from './WorkloadInstallWizard'

export function PluginInstallDialog(props: PluginInstallDialogProps) {
  const manifest = useMemo(() => parseManifest(props.manifestJson), [props.manifestJson])
  const isDeployment = useMemo(() => manifestHasDeployment(manifest), [manifest])

  if (isDeployment) {
    return <WorkloadInstallWizard {...props} manifest={manifest} />
  }
  return <SingleStageInstallDialog {...props} manifest={manifest} />
}
