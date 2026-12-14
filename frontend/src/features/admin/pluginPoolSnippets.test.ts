import { describe, expect, it } from 'vitest'
import { helmSnippet } from './pluginPoolSnippets'

const TOKEN = 'rpt_ExampleToken0123456789-_AbCdEfGhIjKlMnOpQrSt'

function liveLines(snippet: string): string[] {
  return snippet.split('\n').filter((line) => line.trim() !== '' && !line.trimStart().startsWith('#'))
}

describe('helmSnippet', () => {
  const snippet = helmSnippet({ poolId: 'shed', token: TOKEN, url: 'https://reeve.example' })

  it('is one pools entry with the id and the token the panel showed', () => {
    expect(liveLines(snippet)).toEqual(['pools:', '  - id: "shed"', `    token: "${TOKEN}"`])
  })

  it('offers extraEnv as a commented option and never as a live setting', () => {
    expect(snippet).toContain('    # extraEnv:\n    #   - name: DOTNET_gcServer\n    #     value: "0"')
    expect(liveLines(snippet).some((line) => line.includes('extraEnv'))).toBe(false)
  })

  it('has no default pool case', () => {
    expect(snippet).not.toContain('defaultPool')
    expect(snippet).not.toMatch(/default:/)
  })

  it('treats the id default as an ordinary entry', () => {
    const other = helmSnippet({ poolId: 'default', token: TOKEN, url: 'https://reeve.example' })
    expect(liveLines(other)).toEqual(['pools:', '  - id: "default"', `    token: "${TOKEN}"`])
  })
})
