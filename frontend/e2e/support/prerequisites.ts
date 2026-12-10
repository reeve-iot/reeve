import { test } from '@playwright/test'
import { ADMIN_PASSWORD } from './env'

export function skipWithoutAdminPassword(reason: string): void {
  test.skip(!ADMIN_PASSWORD, reason)
}
