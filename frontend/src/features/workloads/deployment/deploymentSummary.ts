import type { WorkloadDeploymentSummary } from '../../../contracts/generated/plugins'

export function deploymentFlags(deployment: WorkloadDeploymentSummary): string[] {
  const flags: string[] = []
  if (deployment.hasUnsupportedPodPatch) flags.push('Uses raw pod-spec overrides')
  if (deployment.crossRegistry === true) flags.push('Image is outside the plugin registry')
  return flags
}

export const DEPLOYMENT_PRIVILEGE_TOKENS = [
  'hostNetwork',
  'mdns',
  'ipv6Required',
  'networkAttachment',
  'privileged',
  'runAsRoot',
  'hostDbus',
  'tunDevice',
  'callsBackendRest',
  'nodeLocalState',
  'devicePath',
  'deviceGroup',
  'fsGroup',
  'hostPath',
] as const

export type DeploymentPrivilegeToken = (typeof DEPLOYMENT_PRIVILEGE_TOKENS)[number]

const PRIVILEGE_LABELS: Record<DeploymentPrivilegeToken, string> = {
  hostNetwork: 'host network',
  mdns: 'mDNS multicast',
  ipv6Required: 'requires IPv6',
  networkAttachment: 'operator-supplied network',
  privileged: 'privileged container',
  runAsRoot: 'runs as root',
  hostDbus: 'host D-Bus',
  tunDevice: 'TUN device',
  callsBackendRest: 'calls the Reeve backend API',
  nodeLocalState: 'node-local state',
  devicePath: 'host device',
  deviceGroup: 'device group access',
  fsGroup: 'shared file group for its volumes (fsGroup)',
  hostPath: 'host path (read-only mount; sockets in it stay usable)',
}

function isPrivilegeToken(token: string): token is DeploymentPrivilegeToken {
  return Object.prototype.hasOwnProperty.call(PRIVILEGE_LABELS, token)
}

export function humanizePrivilege(token: string): string {
  if (token.startsWith('capability:')) return `${token.slice('capability:'.length)} capability`
  if (isPrivilegeToken(token)) return PRIVILEGE_LABELS[token]
  return token
}

export function flagTestId(flag: string): string {
  return flag.toLowerCase().replace(/[^a-z0-9]+/g, '-').replace(/(^-|-$)/g, '')
}
