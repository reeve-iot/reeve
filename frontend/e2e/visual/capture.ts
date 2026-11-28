import { spawnSync } from 'node:child_process'
import path from 'node:path'
import { parseArgs } from 'node:util'
import { SCREENS } from './screens.ts'

const { values } = parseArgs({
  options: {
    out: { type: 'string' },
    only: { type: 'string' },
    theme: { type: 'string', default: 'light' },
    viewports: { type: 'string' },
    workers: { type: 'string', default: '3' },
  },
})

if (!values.out || (values.theme !== 'light' && values.theme !== 'dark')) {
  console.error('usage: npm run visual:capture -- --out <dir> [--only <id,...>] [--theme light|dark] [--viewports desktop,wide,phone] [--workers n]')
  process.exit(2)
}

const named = (values.only ?? '').split(',').map((id) => id.trim()).filter(Boolean)
const writes = SCREENS.some((screen) => screen.restore && named.some((id) => id === screen.id || id.startsWith(`${screen.id}.`)))
if (writes && values.workers !== '1') console.error('A screen that writes was named: capturing with one worker.')

const result = spawnSync('npx', ['playwright', 'test', '--config', 'e2e/visual/playwright.config.ts'], {
  stdio: 'inherit',
  env: {
    ...process.env,
    VISUAL_OUT: path.resolve(values.out),
    VISUAL_ONLY: values.only ?? '',
    VISUAL_THEME: values.theme,
    VISUAL_VIEWPORTS: values.viewports ?? '',
    VISUAL_WORKERS: writes ? '1' : values.workers,
  },
})
process.exit(result.status ?? 1)
