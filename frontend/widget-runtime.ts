import { resolve } from 'node:path'
import { build, type Plugin } from 'vite'

const FILE_NAME = 'widget-sdk.js'

export async function bundleWidgetRuntime(root: string): Promise<string> {
  const result = await build({
    configFile: false,
    root,
    logLevel: 'warn',
    publicDir: false,
    build: {
      write: false,
      lib: {
        entry: resolve(root, 'src/features/widget-sdk/runtime/index.ts'),
        formats: ['iife'],
        name: 'reeveWidgetRuntime',
        fileName: () => FILE_NAME,
      },
    },
  })
  const outputs = [result].flat().flatMap((output) => ('output' in output ? output.output : []))
  const [chunk, ...others] = outputs
  if (chunk?.type !== 'chunk' || others.length > 0) {
    throw new Error(`The widget runtime must build into the one script ${FILE_NAME}`)
  }
  return chunk.code
}

export function widgetRuntime(): Plugin {
  let root = process.cwd()
  return {
    name: 'reeve-widget-runtime',
    configResolved(config) {
      root = config.root
    },
    async generateBundle() {
      this.emitFile({ type: 'asset', fileName: FILE_NAME, source: await bundleWidgetRuntime(root) })
    },
    configureServer(server) {
      server.middlewares.use(`/${FILE_NAME}`, (_request, response, next) => {
        bundleWidgetRuntime(root).then((code) => {
          response.setHeader('Content-Type', 'text/javascript; charset=utf-8')
          response.setHeader('Cache-Control', 'no-cache')
          response.end(code)
        }, next)
      })
    },
  }
}
