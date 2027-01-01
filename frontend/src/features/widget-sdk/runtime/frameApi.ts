import type { DeviceCommand, HistoryAnswer, Reeve, ReeveWidget } from '../contract/frame'
import type { FrameAction } from '../frame/messages'
import { logLine, type Connection } from './connect'

function asError(reason: string): never {
  throw new Error(reason)
}

function frameSdk<Config>(connection: Connection): ReeveWidget<Config> {
  return {
    config: connection.config as Config,
    watch: (ref, listener) =>
      connection.watch(
        (n) => ({ type: 'watch', n, ref }),
        (answer) => {
          if (answer.type === 'snapshot') listener(answer.snapshot)
          else if (answer.type === 'error') listener({ status: 'failed', message: answer.message })
        },
      ),
    query: (question) =>
      connection
        .ask((n) => ({ type: 'query', n, question }))
        .then((result) => result as HistoryAnswer, asError),
    act: (command: DeviceCommand) => {
      const action: FrameAction = { ...command, form: 'byValue' }
      return connection.ask((n) => ({ type: 'act', n, action })).then(() => undefined, asError)
    },
    log: (level, message) => logLine(connection, level, message),
  }
}

export function frameApi(connection: Promise<Connection>): Reeve {
  return {
    connect: <Config>() =>
      connection.then((opened) =>
        opened.sdk === 2 ? frameSdk<Config>(opened) : asError('Declare "minSdkVersion" in the manifest'),
      ),
  }
}
