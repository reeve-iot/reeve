import { ADMIN_PASSWORD, ADMIN_USERNAME, BOOTSTRAP_NEW_PASSWORD, RUN_ID } from './env'

const fallbackBootstrapPassword = `Reeve-E2E!${RUN_ID}`
let effectiveAdminPassword = ADMIN_PASSWORD

export function isBootstrapAdmin(userName: string) {
  return userName.localeCompare(ADMIN_USERNAME, undefined, { sensitivity: 'accent' }) === 0
}

export function resolveLoginPassword(userName: string, explicitPassword?: string) {
  if (explicitPassword) {
    return explicitPassword
  }

  if (isBootstrapAdmin(userName)) {
    return effectiveAdminPassword
  }

  return ''
}

export function resolveNextBootstrapPassword(currentPassword: string) {
  const candidate = BOOTSTRAP_NEW_PASSWORD || fallbackBootstrapPassword
  return candidate === currentPassword ? `${candidate}-rotated` : candidate
}

export function resolveLoginCandidates(userName: string, explicitPassword?: string) {
  const primary = resolveLoginPassword(userName, explicitPassword)
  if (!isBootstrapAdmin(userName) || !primary) {
    return primary ? [primary] : []
  }

  const fallback = resolveNextBootstrapPassword(primary)
  return primary === fallback ? [primary] : [primary, fallback]
}

export function rememberAdminPassword(password: string) {
  if (!password) {
    return
  }

  effectiveAdminPassword = password
}

export function resetRememberedAdminPassword() {
  effectiveAdminPassword = ADMIN_PASSWORD
}
