const NAMES: Record<string, string> = {
  'audit-retention': 'Delete old audit entries',
  'blocked-egress-retention': 'Delete old blocked requests',
  'blueprint-validation': 'Check the installed blueprints',
  catalogue: 'Sync the repositories',
  'command-clean-up': 'Delete old device commands',
  'device-follow-ups': 'Follow up on changed devices',
  'device-history-orphans': 'Delete the history of removed devices',
  'device-model-jobs': 'Apply changes of device models',
  'device-model-retention': 'Delete retired devices',
  'device-redescribe': 'Read devices again on request',
  'discovery-clean-up': 'Delete old hardware records',
  'discovery-scan': 'Scan the network for devices',
  'idle-sign-ins': 'Keep unused plugin sign-ins alive',
  'media-paths': 'Remove unused camera streams',
  'meter-hours': 'Add up meter consumption',
  'onboarding-purge': 'Delete old device setups',
  'onboarding-sessions': 'Close expired device setups',
  'secret-references': 'Check the secrets for changes',
  'storage-class-seed': 'Set the storage class of workloads',
  'storage-switch': 'Switch the file store',
  'workload-orphans': 'Remove workloads without a plugin',
  'workload-token-retention': 'Delete old workload tokens',
}

export function backgroundWorkName(step: string) {
  return NAMES[step] ?? step
}
