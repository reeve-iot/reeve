const required = [
  'E2E_API_BASE_URL', 'E2E_VIRTUAL_DEVICES_BASE_URL', 'E2E_COMPOSE_NETWORK', 'E2E_WORKLOAD_GATEWAY_URL',
  'E2E_MIRROR_REGISTRY', 'E2E_PLUGIN_OCI_REFERENCE', 'E2E_ADMIN_PASSWORD', 'E2E_BOOTSTRAP_NEW_PASSWORD', 'VISUAL_PORT',
]
const missing = required.filter((key) => !process.env[key])
if (missing.length > 0) throw new Error(`Not set: ${missing.join(', ')}. Run through tools/visual.sh, which reads them from tools/visual-stack.sh.`)

export const API = process.env.E2E_API_BASE_URL!
export const SIMULATOR = process.env.E2E_VIRTUAL_DEVICES_BASE_URL!
