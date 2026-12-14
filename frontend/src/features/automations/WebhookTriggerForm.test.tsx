import { screen } from '@testing-library/react'
import { describe, expect, it, vi } from 'vitest'
import { render } from '../../test/render'
import { WebhookTriggerForm } from './WebhookTriggerForm'

const refusal = 'A webhook identifier cannot start or end with whitespace.'

function renderForm(webhookId: string) {
  render(
    <WebhookTriggerForm
      configurationJson={JSON.stringify({ webhookId })}
      onChange={vi.fn()}
      disabled={false}
    />,
  )
}

describe('WebhookTriggerForm', () => {
  it('flags a webhook id with surrounding whitespace', () => {
    renderForm(' door ')

    expect(screen.getByText(refusal)).toBeInTheDocument()
  })

  it('accepts a webhook id without surrounding whitespace', () => {
    renderForm('door')

    expect(screen.queryByText(refusal)).not.toBeInTheDocument()
  })
})
