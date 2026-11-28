import { afterEach, beforeEach } from 'vitest'

export function stubBrowserLocale(locale: string): void {
  const Real = Intl.NumberFormat
  beforeEach(() => {
    Intl.NumberFormat = class extends Real {
      constructor(locales?: string | string[], options?: Intl.NumberFormatOptions) {
        super(locales ?? locale, options)
      }
    } as typeof Intl.NumberFormat
  })
  afterEach(() => {
    Intl.NumberFormat = Real
  })
}
