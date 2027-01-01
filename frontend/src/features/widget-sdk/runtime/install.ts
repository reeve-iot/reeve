import { connectToHost, type Connection } from './connect'
import { frameApi } from './frameApi'
import { legacyApi } from './legacyApi'

export type RuntimeScope = Window & { ResizeObserver: typeof ResizeObserver }

function reportHeight(scope: RuntimeScope, connection: Promise<Connection>): void {
  const observer = new scope.ResizeObserver((entries) => {
    for (const { contentRect } of entries) {
      void connection.then((opened) => opened.tell({ type: 'height', height: contentRect.height }))
    }
  })
  const observeBody = () => observer.observe(scope.document.body)
  if (scope.document.body) observeBody()
  else scope.addEventListener('DOMContentLoaded', observeBody)
}

export function installRuntime(scope: RuntimeScope): void {
  const connection = connectToHost(scope)
  Object.assign(scope, { ReeveWidgetSDK: legacyApi(connection), reeve: frameApi(connection) })
  reportHeight(scope, connection)
}
