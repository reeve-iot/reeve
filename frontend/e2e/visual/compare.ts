import fs from 'node:fs'
import path from 'node:path'
import { parseArgs } from 'node:util'
import pixelmatch from 'pixelmatch'
import pngjs from 'pngjs'

const { PNG } = pngjs

const { values, positionals } = parseArgs({ options: { out: { type: 'string' } }, allowPositionals: true })
if (positionals.length !== 2 || !values.out) {
  console.error('usage: npm run visual:compare -- <before-dir> <after-dir> --out <dir>')
  process.exit(2)
}
const [beforeDir, afterDir] = positionals.map((p) => path.resolve(p))
const outDir = path.resolve(values.out)

const stampOf = (dir: string): { seed: { id: string; seededAt: string; pluginVersion: string } } | null => {
  const file = path.join(dir, 'stamp.json')
  return fs.existsSync(file) ? JSON.parse(fs.readFileSync(file, 'utf8')) : null
}
const stamps = [beforeDir, afterDir].map(stampOf)
const describe = (stamp: ReturnType<typeof stampOf>) => (stamp ? `seed ${stamp.seed.id} of ${stamp.seed.seededAt}, virtual-devices ${stamp.seed.pluginVersion}` : 'no stamp')
const sameSeed = stamps[0] !== null && stamps[1] !== null && stamps[0].seed.id === stamps[1].seed.id && stamps[0].seed.seededAt === stamps[1].seed.seededAt
const seedWarning = sameSeed ? '' : 'The two sets were not taken from one seeding of the stack: every difference below may come from the data, not from the screens.'
if (seedWarning) console.warn(`WARNING: ${seedWarning}`)

const pngNames = (dir: string): string[] =>
  fs.readdirSync(dir).filter((name) => name.endsWith('.png')).sort()
const beforeNames = new Set(pngNames(beforeDir))
const afterNames = new Set(pngNames(afterDir))
const names = [...new Set([...beforeNames, ...afterNames])].sort()

type Verdict = 'changed' | 'unchanged' | 'added' | 'removed'
interface Row {
  name: string
  verdict: Verdict
  changedShare: number
  sizes: string
  hasDiff: boolean
}

for (const sub of ['before', 'after', 'diff']) fs.mkdirSync(path.join(outDir, sub), { recursive: true })

const rows: Row[] = names.map((name) => {
  if (!afterNames.has(name)) {
    fs.copyFileSync(path.join(beforeDir, name), path.join(outDir, 'before', name))
    return { name, verdict: 'removed', changedShare: 0, sizes: '', hasDiff: false }
  }
  if (!beforeNames.has(name)) {
    fs.copyFileSync(path.join(afterDir, name), path.join(outDir, 'after', name))
    return { name, verdict: 'added', changedShare: 0, sizes: '', hasDiff: false }
  }
  const before = PNG.sync.read(fs.readFileSync(path.join(beforeDir, name)))
  const after = PNG.sync.read(fs.readFileSync(path.join(afterDir, name)))
  fs.copyFileSync(path.join(beforeDir, name), path.join(outDir, 'before', name))
  fs.copyFileSync(path.join(afterDir, name), path.join(outDir, 'after', name))
  const sizes = `${before.width}×${before.height} → ${after.width}×${after.height}`
  if (before.width !== after.width || before.height !== after.height) {
    return { name, verdict: 'changed', changedShare: 1, sizes, hasDiff: false }
  }
  const diff = new PNG({ width: before.width, height: before.height })
  const changed = pixelmatch(before.data, after.data, diff.data, before.width, before.height, { threshold: 0.05 })
  if (changed === 0) return { name, verdict: 'unchanged', changedShare: 0, sizes, hasDiff: false }
  fs.writeFileSync(path.join(outDir, 'diff', name), PNG.sync.write(diff))
  return { name, verdict: 'changed', changedShare: changed / (before.width * before.height), sizes, hasDiff: true }
})

const order: Record<Verdict, number> = { changed: 0, added: 1, removed: 2, unchanged: 3 }
rows.sort((a, b) => order[a.verdict] - order[b.verdict] || b.changedShare - a.changedShare || a.name.localeCompare(b.name))

const esc = (text: string) => text.replace(/[&<>"]/g, (c) => ({ '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;' })[c] ?? c)
const figure = (label: string, sub: string, name: string) =>
  `<figure><figcaption>${label}</figcaption><a href="${sub}/${encodeURIComponent(name)}"><img loading="lazy" src="${sub}/${encodeURIComponent(name)}" alt="${esc(label)} ${esc(name)}"></a></figure>`
const missing = (label: string) => `<figure><figcaption>${label}</figcaption><p class="none">Not captured</p></figure>`

function section(row: Row): string {
  const sizeNote = row.sizes ? ` · ${row.sizes}` : ''
  const note =
    row.verdict === 'changed'
      ? `${(row.changedShare * 100).toFixed(2)} % of pixels differ${sizeNote}`
      : row.verdict === 'unchanged' ? 'identical' : row.verdict === 'added' ? 'only in after' : 'only in before'
  const cells = [
    row.verdict === 'added' ? missing('Before') : figure('Before', 'before', row.name),
    row.verdict === 'removed' ? missing('After') : figure('After', 'after', row.name),
    row.hasDiff ? figure('Diff', 'diff', row.name) : '',
  ].join('')
  return `<section class="${row.verdict}" id="${esc(row.name)}"><h2>${esc(row.name.replace(/\.png$/, ''))} <small>${esc(note)}</small></h2><div class="cells">${cells}</div></section>`
}

const count = (v: Verdict) => rows.filter((r) => r.verdict === v).length
const summary = `${rows.length} screens: ${count('changed')} changed, ${count('added')} added, ${count('removed')} removed, ${count('unchanged')} unchanged`
const shown = rows.filter((r) => r.verdict !== 'unchanged')
const quiet = rows.filter((r) => r.verdict === 'unchanged')

fs.writeFileSync(
  path.join(outDir, 'compare.html'),
  `<!doctype html><html lang="en"><head><meta charset="utf-8"><meta name="viewport" content="width=device-width, initial-scale=1">
<title>Visual compare</title>
<style>
:root{color-scheme:light dark;font-family:Inter,system-ui,sans-serif}
body{margin:0 auto;padding:16px;max-width:2000px;background:Canvas;color:CanvasText}
h1{font-size:20px} h2{font-size:15px;margin:24px 0 8px} small{font-weight:400;opacity:.7;margin-left:8px}
.cells{display:flex;gap:12px;align-items:flex-start;overflow-x:auto}
figure{margin:0;flex:1 1 0;min-width:240px} figcaption{font-size:12px;opacity:.7;margin-bottom:4px}
img{width:100%;height:auto;border:1px solid #8884;display:block}
.none{padding:24px;border:1px dashed #8886;opacity:.6}
section.changed h2,.warn{color:#b3261e} details{margin-top:24px} summary{cursor:pointer}
</style></head><body>
<h1>Visual compare</h1>
<p>${esc(summary)}.<br>Before: ${esc(beforeDir)} (${esc(describe(stamps[0]))})<br>After: ${esc(afterDir)} (${esc(describe(stamps[1]))})</p>
${seedWarning ? `<p class="warn">${esc(seedWarning)}</p>` : ''}
${shown.map(section).join('\n')}
${quiet.length ? `<details><summary>${quiet.length} unchanged</summary>${quiet.map(section).join('\n')}</details>` : ''}
</body></html>
`,
)
console.log(`${summary}. Wrote ${path.join(outDir, 'compare.html')}`)
