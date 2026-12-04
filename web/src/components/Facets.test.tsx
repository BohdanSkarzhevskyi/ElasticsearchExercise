import { cleanup, fireEvent, render, screen } from '@testing-library/react'
import { afterEach, describe, expect, it, vi } from 'vitest'
import { formatPostcode } from '../format'
import { Facets } from './Facets'

afterEach(cleanup)

describe('Facets', () => {
  const facets = { province: [{ value: 'Utrecht', count: 1200 }], city: [{ value: 'Utrecht', count: 900 }] }

  it('selects a value from the dropdown', () => {
    const onChange = vi.fn()
    render(<Facets facets={facets} selected={{}} onChange={onChange} />)
    fireEvent.change(screen.getByLabelText('Province'), { target: { value: 'Utrecht' } })
    expect(onChange).toHaveBeenCalledWith('province', 'Utrecht')
  })

  it('shows active filters as removable chips', () => {
    const onChange = vi.fn()
    render(<Facets facets={facets} selected={{ city: 'Utrecht' }} onChange={onChange} />)
    fireEvent.click(screen.getByRole('button', { name: /City: Utrecht/ }))
    expect(onChange).toHaveBeenCalledWith('city', undefined)
  })

  it('keeps an active value selectable when it has no bucket', () => {
    render(<Facets facets={{}} selected={{ municipality: 'Houten' }} onChange={() => {}} />)
    expect(screen.getByRole('combobox', { name: 'Municipality' })).toHaveValue('Houten')
  })
})

describe('formatPostcode', () => {
  it('normalises Dutch postcodes', () => {
    expect(formatPostcode('3511kz')).toBe('3511 KZ')
    expect(formatPostcode('3511 KZ')).toBe('3511 KZ')
    expect(formatPostcode('B-1000')).toBe('B-1000')
  })
})
