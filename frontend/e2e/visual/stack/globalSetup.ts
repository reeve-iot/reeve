import fs from 'node:fs'
import path from 'node:path'
import './env.ts'
import { DEVICES } from './household.ts'
import { prepareStack } from './prepare.ts'
import { resolveWorld } from './world.ts'

export default async function globalSetup(): Promise<void> {
  if (process.env.VISUAL_MODE === 'seed') {
    await prepareStack()
    return
  }
  const world = await resolveWorld(DEVICES.map((d) => d.id))
  process.env.VISUAL_WORLD = JSON.stringify(world)
  const out = path.resolve(process.env.VISUAL_OUT!)
  const file = path.join(out, 'stamp.json')
  fs.mkdirSync(out, { recursive: true })
  if (fs.existsSync(file) && (JSON.parse(fs.readFileSync(file, 'utf8')) as { seed: { id: string; seededAt: string } }).seed.seededAt !== world.seed.seededAt) {
    throw new Error(`${out} holds captures of another seeding of the stack: capture into an empty directory.`)
  }
  fs.writeFileSync(file, JSON.stringify({ seed: world.seed, theme: process.env.VISUAL_THEME }, null, 2))
}
