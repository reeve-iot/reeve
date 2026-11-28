import type { APIRequestContext } from '@playwright/test'
import { createAutomation, createExecutableScriptWorkflow } from '../../support/api'

const AUTOMATIONS: Array<[string, string]> = [
  ['Hallway light on motion', 'Turns the hallway switch on when the motion sensor fires after dark'],
  ['Lights off when everyone leaves', 'Runs the Away scene when both phones are away'],
  ['Morning heating', 'Raises the thermostats at 06:00 on weekdays'],
  ['Front door opened at night', 'Sends a notification when the front door contact opens after 23:00'],
  ['Washing finished', 'Notifies when the washing machine drops below 5 W'],
]

export async function createAutomationFixture(api: APIRequestContext): Promise<void> {
  for (const [name, description] of AUTOMATIONS) {
    const workflow = await createExecutableScriptWorkflow(api, name)
    await createAutomation(api, name, description, workflow.id, [])
  }
}
