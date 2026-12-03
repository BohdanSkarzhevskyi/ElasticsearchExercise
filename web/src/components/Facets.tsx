import type { FacetBucket } from '../api'

export type Filters = { province?: string; municipality?: string; city?: string }
type FacetKey = keyof Filters

const FACETS: { key: FacetKey; label: string; all: string }[] = [
  { key: 'province', label: 'Province', all: 'All provinces' },
  { key: 'municipality', label: 'Municipality', all: 'All municipalities' },
  { key: 'city', label: 'City', all: 'All cities' },
]

interface Props {
  facets: Record<string, FacetBucket[]>
  selected: Filters
  onChange: (facet: FacetKey, value: string | undefined) => void
}

/** Terms-aggregation facets rendered as compact dropdowns, plus removable chips for active filters. */
export function Facets({ facets, selected, onChange }: Props) {
  const active = FACETS.filter((f) => selected[f.key])
  return (
    <div className="facets">
      <div className="facet-selects">
        {FACETS.map(({ key, label, all }) => {
          const buckets = facets[key] ?? []
          const value = selected[key]
          // Keep the active value selectable even if the current result has no bucket for it.
          const options = value && !buckets.some((b) => b.value === value) ? [{ value, count: 0 }, ...buckets] : buckets
          return (
            <label key={key} className="facet-select">
              <span className="sr-only">{label}</span>
              <select
                value={value ?? ''}
                disabled={options.length === 0}
                onChange={(e) => onChange(key, e.target.value || undefined)}
              >
                <option value="">{all}</option>
                {options.map((b) => (
                  <option key={b.value} value={b.value}>
                    {b.value} ({b.count.toLocaleString()})
                  </option>
                ))}
              </select>
            </label>
          )
        })}
      </div>
      {active.length > 0 && (
        <ul className="chips" aria-label="Active filters">
          {active.map(({ key, label }) => (
            <li key={key}>
              <button type="button" className="chip" onClick={() => onChange(key, undefined)}>
                <span className="chip-label">{label}:</span> {selected[key]}
                <span aria-hidden="true" className="chip-x">
                  ×
                </span>
                <span className="sr-only">remove filter</span>
              </button>
            </li>
          ))}
        </ul>
      )}
    </div>
  )
}
