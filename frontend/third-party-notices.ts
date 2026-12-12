import { createHash } from 'node:crypto'
import { existsSync, readFileSync, readdirSync } from 'node:fs'
import { basename, join } from 'node:path'
import type { Plugin } from 'vite'

const NOTICE_FILE = /^(licen[cs]e|copying|notice|third-?party-?notices?)([.-][a-z0-9.-]*)?$/i
const LICENCE_FILE = /^(licen[cs]e|copying)/i
const NODE_MODULES = '/node_modules/'

interface ShippedPackage {
  name: string
  version: string
  licence: string
  source: string
  directory: string
}

interface LicenceText {
  title: string
  content: string
  users: Set<string>
}

type BundleOutputs = Record<string, { type: 'asset'; originalFileNames: string[] } | { type: 'chunk' }>

interface PackageJson {
  name?: string
  version?: string
  license?: string | { type?: string }
  licenses?: { type?: string }[]
  homepage?: string
  repository?: string | { url?: string }
}

export interface ThirdPartyNoticesOptions {
  fileName: string
  artefact: string
  excludedScopes: string[]
  supplementaryLicences: Record<string, string>
}

function packageDirectoryOf(moduleId: string): string | null {
  const path = moduleId.replace(/^\0/, '').split('?')[0].replaceAll('\\', '/')
  const at = path.lastIndexOf(NODE_MODULES)
  if (at < 0) return null
  const rest = path.slice(at + NODE_MODULES.length).split('/')
  const segments = rest[0].startsWith('@') ? 2 : 1
  if (rest.length <= segments) return null
  return path.slice(0, at + NODE_MODULES.length) + rest.slice(0, segments).join('/')
}

function byCodePoint(a: string, b: string): number {
  return a < b ? -1 : a > b ? 1 : 0
}

function licenceOf(pkg: PackageJson): string {
  if (typeof pkg.license === 'string') return pkg.license
  if (pkg.license?.type) return pkg.license.type
  const types = pkg.licenses?.map((l) => l.type).filter((t): t is string => Boolean(t)) ?? []
  return types.join(' OR ')
}

function sourceOf(pkg: PackageJson): string {
  const repository = typeof pkg.repository === 'string' ? pkg.repository : pkg.repository?.url
  return (pkg.homepage ?? repository ?? '').replace(/^git\+/, '').replace(/\.git$/, '')
}

function describe(directory: string): ShippedPackage {
  const pkg = JSON.parse(readFileSync(join(directory, 'package.json'), 'utf8')) as PackageJson
  const name = pkg.name ?? directory.slice(directory.lastIndexOf(NODE_MODULES) + NODE_MODULES.length)
  return { name, version: pkg.version ?? '', licence: licenceOf(pkg), source: sourceOf(pkg), directory }
}

function noticeFilesOf(directory: string): string[] {
  const top = readdirSync(directory).filter((f) => NOTICE_FILE.test(f)).sort()
  if (top.some((f) => LICENCE_FILE.test(f))) return top
  const nested = readdirSync(directory, { recursive: true, encoding: 'utf8' })
    .map((f) => f.replaceAll('\\', '/'))
    .filter((f) => f.includes('/') && !f.split('/').includes('node_modules') && NOTICE_FILE.test(basename(f)))
    .sort()
  return [...top, ...nested]
}

function normalise(content: string): string {
  return content.replace(/^\uFEFF/, '').replace(/\r\n?/g, '\n').trim()
}

function renderNotices(artefact: string, packages: ShippedPackage[], texts: LicenceText[]): string {
  const width = (pick: (p: ShippedPackage) => string, title: string) =>
    Math.max(title.length, ...packages.map((p) => pick(p).length))
  const nameWidth = width((p) => p.name, 'Package')
  const versionWidth = width((p) => p.version, 'Version')
  const licenceWidth = width((p) => p.licence, 'Licence')
  const row = (name: string, version: string, licence: string, source: string) =>
    `${name.padEnd(nameWidth)}  ${version.padEnd(versionWidth)}  ${licence.padEnd(licenceWidth)}  ${source}`.trimEnd()
  const lines = [
    `Third-party notices: ${artefact}`,
    '',
    `The build generates this file from the npm packages whose code or assets ${artefact} contains.`,
    'Each package is listed with its licence, and every distinct licence or notice text those',
    'packages carry is reproduced once below, with the packages it applies to.',
    'Reeve itself is under the MIT licence.',
    '',
    row('Package', 'Version', 'Licence', 'Source'),
    ...packages.map((p) => row(p.name, p.version, p.licence, p.source)),
  ]
  for (const text of texts) {
    lines.push('', '='.repeat(78), text.title, `Applies to: ${[...text.users].sort(byCodePoint).join(', ')}`, '='.repeat(78), '', text.content)
  }
  return `${lines.join('\n')}\n`
}

function shippedDirectories(moduleIds: Iterable<string>, bundle: BundleOutputs): Set<string> {
  const directories = new Set<string>()
  const record = (id: string) => {
    const directory = packageDirectoryOf(id)
    if (directory !== null) directories.add(directory)
  }
  for (const id of moduleIds) record(id)
  for (const output of Object.values(bundle)) {
    if (output.type === 'asset') output.originalFileNames.forEach(record)
  }
  return directories
}

function shippedPackages(
  directories: Set<string>,
  excludedScopes: string[],
  fail: (message: string) => never,
): ShippedPackage[] {
  const packages = new Map<string, ShippedPackage>()
  for (const directory of directories) {
    if (!existsSync(join(directory, 'package.json'))) {
      fail(`Third-party notices: the bundle contains ${directory}, which has no package.json to name its licence.`)
    }
    const pkg = describe(directory)
    if (excludedScopes.some((scope) => pkg.name.startsWith(`${scope}/`))) continue
    packages.set(`${pkg.name}@${pkg.version}`, pkg)
  }
  return [...packages.values()].sort((a, b) => byCodePoint(a.name, b.name) || byCodePoint(a.version, b.version))
}

function collectLicenceTexts(
  shipped: ShippedPackage[],
  supplementaryLicences: Record<string, string>,
  root: string,
): { texts: Map<string, LicenceText>; missing: string[] } {
  const texts = new Map<string, LicenceText>()
  const missing: string[] = []
  for (const pkg of shipped) {
    const label = `${pkg.name} ${pkg.version}`
    const files = noticeFilesOf(pkg.directory).map((f) => join(pkg.directory, f))
    const supplement = supplementaryLicences[pkg.name]
    if (supplement !== undefined) files.push(join(root, supplement))
    if (supplement === undefined && !files.some((f) => LICENCE_FILE.test(basename(f)))) {
      missing.push(`${label} (${pkg.licence || 'no licence field'})`)
    }
    for (const file of files) {
      const content = normalise(readFileSync(file, 'utf8'))
      const key = createHash('sha256').update(content).digest('hex')
      const name = file.startsWith(pkg.directory) ? file.slice(pkg.directory.length + 1) : basename(file)
      const text = texts.get(key) ?? { title: `${label}: ${name}`, content, users: new Set<string>() }
      text.users.add(label)
      texts.set(key, text)
    }
  }
  return { texts, missing }
}

export function thirdPartyNotices(options: ThirdPartyNoticesOptions): Plugin {
  let root = process.cwd()
  return {
    name: 'reeve-third-party-notices',
    apply: 'build',
    configResolved(config) {
      root = config.root
    },
    generateBundle(_, bundle) {
      const directories = shippedDirectories(this.getModuleIds(), bundle)
      const shipped = shippedPackages(directories, options.excludedScopes, (message) => this.error(message))
      const { texts, missing } = collectLicenceTexts(shipped, options.supplementaryLicences, root)
      if (missing.length > 0) {
        this.error(
          `Third-party notices: these bundled packages carry no licence file, so ${options.fileName} cannot reproduce their licence: ${missing.join(', ')}. Give each one an entry in supplementaryLicences.`,
        )
      }

      this.emitFile({
        type: 'asset',
        fileName: options.fileName,
        source: renderNotices(
          options.artefact,
          shipped,
          [...texts.values()].sort((a, b) => byCodePoint(a.title, b.title)),
        ),
      })
    },
  }
}
