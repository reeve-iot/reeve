export const APP_BASE_URL = process.env.E2E_APP_BASE_URL ?? 'http://127.0.0.1:5173'
export const API_BASE_URL = process.env.E2E_API_BASE_URL ?? 'http://127.0.0.1:5000'
export const VIRTUAL_DEVICES_BASE_URL = process.env.E2E_VIRTUAL_DEVICES_BASE_URL ?? 'http://127.0.0.1:5179'

export const ADMIN_USERNAME = process.env.E2E_ADMIN_USERNAME ?? 'admin'
export const ADMIN_PASSWORD = process.env.E2E_ADMIN_PASSWORD ?? ''
export const BOOTSTRAP_NEW_PASSWORD = process.env.E2E_BOOTSTRAP_NEW_PASSWORD ?? ''

export const RUN_ID = process.env.E2E_RUN_ID ?? 'local'

export const SESSION_COOKIE_NAME = process.env.E2E_SESSION_COOKIE_NAME ?? 'rv_session'

export const TWO_FA_BINDING_STORAGE_KEY = 'reeve.2fa.binding'

export const KUBERNETES_STACK = process.env.E2E_WORKLOAD_PROVIDER === 'kubernetes'
export const KUBE_NAMESPACE = process.env.E2E_KUBE_NAMESPACE ?? 'reeve'
export const KUBE_MIRROR_REGISTRY = process.env.E2E_KUBE_MIRROR_REGISTRY ?? 'reeve-e2e-mirror:5000'
export const KUBE_LOG_DIR = process.env.E2E_KUBE_LOG_DIR
export const KUBECTL = process.env.E2E_KUBECTL ?? ''
