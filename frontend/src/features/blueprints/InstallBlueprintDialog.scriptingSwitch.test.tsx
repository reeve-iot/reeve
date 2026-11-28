import { screen } from '@testing-library/react'
import { afterEach, describe, expect, it, vi } from 'vitest'
import { queryClient } from '../../lib/queryClient'
import { render } from '../../test/render'
import { buildUser } from '../../test/fixtures'
import type { BlueprintTrustLevel } from '../../contracts/blueprintContracts'
import { useAuthStore } from '../auth/authStore'
import { InstallBlueprintDialog } from './InstallBlueprintDialog'

afterEach(() => {
  queryClient.clear()
})

const props = {
  repoId: 'b1000000-0000-4000-8000-000000000001',
  blueprintId: 'bp-scripted',
  blueprintName: 'Scripted',
  blueprintVersion: '1.0.0',
  trustLevel: 'Verified' as BlueprintTrustLevel,
  inputsSchemaJson: null,
  folders: [],
  onClose: vi.fn(),
  onInstalled: vi.fn(),
}

function signIn(cSharpScripting: boolean | undefined) {
  useAuthStore.setState({
    status: 'authenticated',
    user: buildUser(['workflows.scripting'], ['Administrator'], { matterBridge: true, managedFeatures: [], cSharpScripting }),
  })
}

describe('InstallBlueprintDialog — C# scripting switched off by the deployment', () => {
  it('says why a blueprint with script nodes cannot be installed and disables Install', () => {
    signIn(false)
    render(<InstallBlueprintDialog {...props} hasCSharpScriptNodes holdsCSharpScript />)

    expect(screen.getByText(/deployment turned C# scripting off/i)).toBeInTheDocument()
    expect(screen.getByRole('button', { name: /^install$/i })).toBeDisabled()
  })

  it('does not block a blueprint without script nodes', () => {
    signIn(false)
    render(<InstallBlueprintDialog {...props} hasCSharpScriptNodes={false} holdsCSharpScript={false} />)

    expect(screen.queryByText(/deployment turned C# scripting off/i)).not.toBeInTheDocument()
    expect(screen.getByRole('button', { name: /^install$/i })).toBeEnabled()
  })

  it('does not block a blueprint whose only privileged nodes are plugin blocks', () => {
    signIn(false)
    render(<InstallBlueprintDialog {...props} hasCSharpScriptNodes holdsCSharpScript={false} />)

    expect(screen.queryByText(/deployment turned C# scripting off/i)).not.toBeInTheDocument()
    expect(screen.getByRole('button', { name: /^install$/i })).toBeEnabled()
  })

  it('leaves a blueprint with script nodes installable while the switch is on', () => {
    signIn(true)
    render(<InstallBlueprintDialog {...props} hasCSharpScriptNodes holdsCSharpScript />)

    expect(screen.queryByText(/deployment turned C# scripting off/i)).not.toBeInTheDocument()
  })
})
