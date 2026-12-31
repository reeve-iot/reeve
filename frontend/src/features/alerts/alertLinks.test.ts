import { matchRoutes } from 'react-router-dom'
import { describe, expect, it } from 'vitest'
import { appRoutes } from '../../app/router'
import { alertFixRoutes } from '../../contracts/generated/alertRoutes'
import { fixLink } from './alertLinks'

function pageOf(href: string): string | undefined {
  return matchRoutes(appRoutes, href)?.at(-1)?.route.path
}

describe('alert fix links', () => {
  it.each(Object.entries(alertFixRoutes))('%s opens a page of the application', (_kind, template) => {
    const link = fixLink({ fixRoute: template.replace(/\{\w+\}/g, 'some-id') })

    expect(link).not.toBeNull()
    expect(pageOf(link!.href)).toBeDefined()
    expect(pageOf(link!.href)).not.toBe('*')
  })
})
