import { useEffect, useId, useRef, useState } from 'react'
import { api, type Suggestion } from '../api'
import { useDebounce } from '../useDebounce'
import { Highlighted } from './Highlighted'

interface Props {
  value: string
  onChange: (value: string) => void
  onPick: (suggestion: Suggestion) => void
}

/** Search-as-you-type input backed by /api/addresses/suggest, with keyboard navigation (ARIA combobox). */
export function SearchBox({ value, onChange, onPick }: Props) {
  const [suggestions, setSuggestions] = useState<Suggestion[]>([])
  const [open, setOpen] = useState(false)
  const [active, setActive] = useState(-1)
  const debounced = useDebounce(value, 150)
  const listId = useId()
  const inputRef = useRef<HTMLInputElement>(null)

  // "/" focuses the search box from anywhere on the page (unless the user is already typing somewhere).
  useEffect(() => {
    const onKey = (e: KeyboardEvent) => {
      const target = e.target as HTMLElement | null
      if (e.key !== '/' || target?.closest('input, textarea, select, [contenteditable]')) return
      e.preventDefault()
      inputRef.current?.focus()
    }
    window.addEventListener('keydown', onKey)
    return () => window.removeEventListener('keydown', onKey)
  }, [])

  const enabled = debounced.trim().length >= 2
  const visible = enabled ? suggestions : []

  useEffect(() => {
    if (!enabled) return
    const ctrl = new AbortController()
    api
      .suggest(debounced, ctrl.signal)
      .then((s) => {
        setSuggestions(s)
        setActive(-1)
      })
      .catch(() => {})
    return () => ctrl.abort()
  }, [debounced, enabled])

  const pick = (s: Suggestion) => {
    setOpen(false)
    onPick(s)
  }

  return (
    <div className="searchbox">
      <svg className="search-icon" viewBox="0 0 24 24" aria-hidden="true">
        <circle cx="11" cy="11" r="7" />
        <path d="m20 20-3.5-3.5" />
      </svg>
      <input
        ref={inputRef}
        type="search"
        role="combobox"
        aria-expanded={open && visible.length > 0}
        aria-controls={listId}
        aria-autocomplete="list"
        aria-label="Search Dutch addresses"
        placeholder="Search “Damrak 1”, “3511 KZ” or a city"
        value={value}
        autoFocus
        onChange={(e) => {
          onChange(e.target.value)
          setOpen(true)
        }}
        onFocus={() => setOpen(true)}
        onBlur={() => setTimeout(() => setOpen(false), 120)}
        onKeyDown={(e) => {
          if (!open || visible.length === 0) return
          if (e.key === 'ArrowDown') {
            e.preventDefault()
            setActive((a) => Math.min(a + 1, visible.length - 1))
          } else if (e.key === 'ArrowUp') {
            e.preventDefault()
            setActive((a) => Math.max(a - 1, -1))
          } else if (e.key === 'Enter' && active >= 0) {
            e.preventDefault()
            pick(visible[active])
          } else if (e.key === 'Escape') {
            setOpen(false)
          }
        }}
      />
      <kbd className="search-kbd" aria-hidden="true">
        /
      </kbd>
      {open && visible.length > 0 && (
        <ul id={listId} role="listbox" className="suggestions">
          {visible.map((s, i) => (
            <li
              key={s.id}
              role="option"
              aria-selected={i === active}
              className={i === active ? 'active' : undefined}
              onMouseDown={(e) => {
                e.preventDefault()
                pick(s)
              }}
            >
              <Highlighted text={s.highlighted} fallback={s.text} />
            </li>
          ))}
        </ul>
      )}
    </div>
  )
}
