import { render } from '@testing-library/react'
import { describe, expect, it } from 'vitest'
import { buildQuery } from '../api'
import { Highlighted } from './Highlighted'

describe('Highlighted', () => {
  it('renders <mark> fragments as elements', () => {
    const { container } = render(<Highlighted text="Lange <mark>Elisa</mark>bethstraat 10" fallback="x" />)
    expect(container.querySelectorAll('mark')).toHaveLength(1)
    expect(container.querySelector('mark')).toHaveTextContent('Elisa')
    expect(container).toHaveTextContent('Lange Elisabethstraat 10')
  })

  it('does not render other HTML from the payload', () => {
    const { container } = render(<Highlighted text={'<img src=x onerror=alert(1)><mark>a</mark>'} fallback="x" />)
    expect(container.querySelector('img')).toBeNull()
    expect(container).toHaveTextContent('<img src=x onerror=alert(1)>a')
  })

  it('falls back when there is no highlight', () => {
    const { container } = render(<Highlighted text={null} fallback="Damrak 1" />)
    expect(container).toHaveTextContent('Damrak 1')
  })
})

describe('buildQuery', () => {
  it('skips empty values and encodes the rest', () => {
    expect(buildQuery({ q: 'damrak 1', province: undefined, city: '', page: 2 })).toBe('?q=damrak+1&page=2')
    expect(buildQuery({})).toBe('')
  })
})
