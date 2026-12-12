import fs from 'node:fs'
import path from 'node:path'
import { pathToFileURL } from 'node:url'
import { expect, test, type BrowserContext, type Page } from '@playwright/test'
import { NOW } from './stack/household.ts'
import { USERS, type StackWorld } from './stack/world.ts'
import { SCREENS, VIEWPORTS, screenKey, type Screen, type ViewMode, type ViewportId } from './screens.ts'

const out = path.resolve(process.env.VISUAL_OUT ?? 'e2e/__artifacts__/visual/latest')
const theme = process.env.VISUAL_THEME === 'dark' ? 'dark' : 'light'
const only = (process.env.VISUAL_ONLY ?? '').split(',').map((s) => s.trim()).filter(Boolean)
const onlyViewports = (process.env.VISUAL_VIEWPORTS ?? '').split(',').map((s) => s.trim()).filter(Boolean)
const world = JSON.parse(process.env.VISUAL_WORLD ?? 'null') as StackWorld | null
if (!world) throw new Error('No world: run through `npm run visual:capture`.')
const stackWorld: StackWorld = world
const mockups = path.resolve('e2e', 'visual', 'mockups')
const interFont = path.resolve('node_modules', '@fontsource-variable', 'inter', 'files', 'inter-latin-wght-normal.woff2')

const wanted = (screen: Screen, mode: ViewMode) =>
  only.length === 0 ? screen.restore === undefined : only.includes(screen.id) || only.includes(screenKey(screen, mode))
const planned = SCREENS.flatMap((screen) =>
  screen.modes.filter((mode) => wanted(screen, mode)).map((mode) => ({ screen, mode })))
if (planned.length === 0) throw new Error(`No screen matches --only ${only.join(',')}`)

async function installMockupFonts(page: Page): Promise<void> {
  await page.route((url) => url.protocol.startsWith('http'), (route) => {
    const url = new URL(route.request().url())
    if (url.hostname !== 'fonts.googleapis.com') return route.abort()
    const face = `@font-face{font-family:Inter;font-style:normal;font-weight:100 900;font-display:block;src:url(${pathToFileURL(interFont).href}) format('woff2')}`
    return route.fulfill({ status: 200, contentType: 'text/css', body: face })
  })
}

const UUID = /[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}/gi
async function maskIds(page: Page): Promise<void> {
  await page.evaluate((source) => {
    const pattern = new RegExp(source, 'gi')
    const walker = document.createTreeWalker(document.body, NodeFilter.SHOW_TEXT)
    for (let node = walker.nextNode(); node; node = walker.nextNode()) {
      if (pattern.test(node.nodeValue ?? '')) node.nodeValue = (node.nodeValue ?? '').replace(pattern, '00000000-0000-0000-0000-000000000000')
      pattern.lastIndex = 0
    }
  }, UUID.source)
}

const MAX_CONTENT_HEIGHT = 8000
const measure = (page: Page, selector: string) => page.locator(selector).first().evaluate((el) => ({ scroll: el.scrollHeight, client: el.clientHeight }))

async function heldHeight(page: Page, selector: string): Promise<{ scroll: number; client: number }> {
  let last = await measure(page, selector)
  let held = 0
  for (let attempt = 0; attempt < 80 && held < 8; attempt++) {
    await page.waitForTimeout(250)
    const now = await measure(page, selector)
    held = now.scroll === last.scroll && now.client === last.client ? held + 1 : 0
    last = now
  }
  if (held < 8) throw new Error(`the height of ${selector} never settled`)
  return last
}

async function growToContent(page: Page, selector: string): Promise<void> {
  for (let attempt = 0; attempt < 5; attempt++) {
    const { scroll, client } = await heldHeight(page, selector)
    if (scroll <= client) return
    const size = page.viewportSize()!
    await page.setViewportSize({ width: size.width, height: Math.min(size.height + (scroll - client), MAX_CONTENT_HEIGHT) })
  }
  const { scroll, client } = await measure(page, selector)
  if (scroll > client) throw new Error(`the content of ${selector} still scrolls (${scroll} > ${client})`)
}

async function settled(page: Page, file: string, fullPage: boolean): Promise<void> {
  await page.evaluate(() => document.fonts.ready.then(() => undefined))
  await page.waitForTimeout(600)
  const size = page.viewportSize()!
  await page.setViewportSize({ width: size.width, height: size.height + 1 })
  await page.setViewportSize(size)
  await page.waitForTimeout(600)
  let previous: Buffer | null = null
  let equal = 0
  for (let attempt = 0; attempt < 40; attempt++) {
    await maskIds(page)
    const shot = await page.screenshot({ fullPage, animations: 'disabled', caret: 'hide', style: '*{will-change:auto!important;transition:none!important}' })
    equal = previous?.equals(shot) ? equal + 1 : 0
    if (equal >= 3) {
      fs.mkdirSync(path.dirname(file), { recursive: true })
      fs.writeFileSync(file, shot)
      return
    }
    if (attempt >= 38 && previous) {
      fs.mkdirSync(path.join(out, '.unstable'), { recursive: true })
      fs.writeFileSync(path.join(out, '.unstable', `${path.basename(file, '.png')}-${attempt}.png`), shot)
    }
    previous = shot
    await page.waitForTimeout(400)
  }
  throw new Error('The page never stopped changing')
}

async function pageProblem(page: Page): Promise<string | null> {
  const text = await page.evaluate(() => (document.body.innerText ?? '').trim())
  if (text.length < 12) return 'the page is blank'
  return /\b(page|device|helper|scene|user|resource|source|repository|plan) not found\b/i.test(text) ? `the page reports a missing resource: ${text.slice(0, 80)}` : null
}

function viewportSizeOf(screen: Screen, viewportId: ViewportId): { width: number; height: number } {
  const preset = viewportId === 'own' ? { width: screen.mockup?.width ?? 1440, height: 900 } : VIEWPORTS[viewportId]
  const height = screen.heights?.[viewportId]
  return typeof height === 'number' ? { ...preset, height } : preset
}

function listenForProblems(page: Page, screen: Screen, problems: string[]): void {
  page.on('pageerror', (error) => problems.push(`page error: ${error.message}`))
  page.on('response', (response) => {
    const status = response.status()
    if (response.url().includes('/api/') && status >= 400 && !(screen.anonymous && status === 401)) problems.push(`${status} ${response.url()}`)
  })
  page.on('console', (message) => {
    if (message.type() === 'error' && message.text().includes('ErrorBoundary caught')) problems.push(message.text())
  })
}

async function openScreen(page: Page, context: BrowserContext, screen: Screen, mode: ViewMode, problems: string[]): Promise<void> {
  if (screen.mockup) {
    await installMockupFonts(page)
    await page.goto(pathToFileURL(path.join(mockups, `${screen.mockup.file}.html`)).href)
    return
  }
  if (screen.anonymous !== true) {
    const user = USERS[mode]
    const login = await context.request.post('/api/auth/login', { data: user })
    if (!login.ok()) problems.push(`sign-in as ${user.userName} failed: ${login.status()}`)
  }
  if (screen.cleanup) await screen.cleanup(context.request)
  await page.goto(screen.route(stackWorld, mode))
  await page.waitForLoadState('networkidle')
  if (screen.waitForText) await page.getByText(screen.waitForText).first().waitFor()
  if (screen.open) await screen.open(page, stackWorld, mode)
  await page.waitForLoadState('networkidle')
}

function register({ screen, mode }: (typeof planned)[number]): void {
  const key = screenKey(screen, mode)
  const viewports: ViewportId[] = (screen.viewports ?? ['desktop', 'wide', 'phone']).filter((id) => onlyViewports.length === 0 || id === 'own' || onlyViewports.includes(id))
  for (const viewportId of viewports) {
    test(`${key}@${viewportId}`, async ({ browser }) => {
      const size = viewportSizeOf(screen, viewportId)
      const context = await browser.newContext({
        viewport: size,
        locale: 'pl-PL',
        timezoneId: 'Europe/Warsaw',
        colorScheme: theme,
        reducedMotion: 'reduce',
        deviceScaleFactor: 1,
        serviceWorkers: 'block',
      })
      const problems: string[] = []
      try {
        await context.clock.setFixedTime(new Date(NOW.getTime() + (screen.nowOffsetMs ?? 0)))
        await context.addInitScript(
          ({ scheme }) => window.localStorage.setItem('mui-mode', scheme),
          { scheme: theme },
        )
        const page = await context.newPage()
        listenForProblems(page, screen, problems)
        await openScreen(page, context, screen, mode, problems)
        if (screen.fitContent) await growToContent(page, screen.fitContent)
        if (screen.heights?.[viewportId] === 'content') {
          await page.setViewportSize({ width: size.width, height: await page.evaluate(() => document.documentElement.scrollHeight) })
          await page.waitForLoadState('networkidle')
        }
        const broken = await pageProblem(page)
        if (broken) problems.push(broken)
        expect(problems, `${key}@${viewportId}`).toEqual([])
        await settled(page, path.join(out, `${key}@${viewportId}.png`), screen.fullPage !== false)
        fs.mkdirSync(path.join(out, 'text'), { recursive: true })
        fs.writeFileSync(path.join(out, 'text', `${key}@${viewportId}.txt`), await page.evaluate(() => document.body.innerText))
      } finally {
        if (screen.cleanup) await screen.cleanup(context.request).catch((error: Error) => problems.push(`cleanup: ${error.message}`))
        await context.close()
        await screen.restore?.(stackWorld)
      }
      expect(problems, `${key}@${viewportId}`).toEqual([])
    })
  }
}

for (const group of new Set(planned.map(({ screen }) => screen.group))) {
  const members = planned.filter(({ screen }) => screen.group === group)
  if (group === undefined) members.forEach(register)
  else test.describe.serial(group, () => members.forEach(register))
}
