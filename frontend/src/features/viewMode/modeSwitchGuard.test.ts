import { describe, it, expect, beforeEach } from 'vitest'

import { registerModeSwitchGuard, runModeSwitchGuards, resetModeSwitchGuards } from './modeSwitchGuard'

describe('modeSwitchGuard', () => {
  beforeEach(() => {
    resetModeSwitchGuards()
  })

  it('allows the switch when nothing is registered', async () => {
    await expect(runModeSwitchGuards('basic')).resolves.toBe(true)
  })

  it('aborts the switch when a guard refuses', async () => {
    registerModeSwitchGuard(async () => false)
    await expect(runModeSwitchGuards('basic')).resolves.toBe(false)
  })

  it('hands the guard the mode being switched TO, so a guard can allow one direction and block the other', async () => {
    const seen: string[] = []
    registerModeSwitchGuard(async (next) => {
      seen.push(next)
      return next !== 'basic'
    })

    await expect(runModeSwitchGuards('advanced')).resolves.toBe(true)
    await expect(runModeSwitchGuards('basic')).resolves.toBe(false)
    expect(seen).toEqual(['advanced', 'basic'])
  })

  it('stops at the FIRST refusal, so an abandoned switch cannot raise a second dialog', async () => {
    const asked: string[] = []
    registerModeSwitchGuard(async () => {
      asked.push('first')
      return false
    })
    registerModeSwitchGuard(async () => {
      asked.push('second')
      return true
    })

    await expect(runModeSwitchGuards('basic')).resolves.toBe(false)
    expect(asked).toEqual(['first'])
  })

  it('unregisters, so a surface that stops holding unsaved work stops being asked', async () => {
    const unregister = registerModeSwitchGuard(async () => false)
    await expect(runModeSwitchGuards('basic')).resolves.toBe(false)

    unregister()
    await expect(runModeSwitchGuards('basic')).resolves.toBe(true)
  })

  it('treats a THROWING guard as "proceed", so a crash cannot wedge the toggle permanently', async () => {
    registerModeSwitchGuard(async () => {
      throw new Error('guard exploded')
    })

    await expect(runModeSwitchGuards('basic')).resolves.toBe(true)
  })

  it('awaits an async answer rather than racing past it', async () => {
    let settle: ((proceed: boolean) => void) | null = null
    registerModeSwitchGuard(() => new Promise<boolean>((resolve) => { settle = resolve }))

    const pending = runModeSwitchGuards('basic')
    let resolved = false
    void pending.then(() => { resolved = true })

    await Promise.resolve()
    expect(resolved, 'the switch must not proceed while the user is still being asked').toBe(false)

    settle!(false)
    await expect(pending).resolves.toBe(false)
  })
})
