import type { FacetBucket } from '../api'

const LABELS: Record<string, string> = { province: 'Province', municipality: 'Municipality', city: 'City' }

interface Props {
  facets: Record<string, FacetBucket[]>
  selected: Record<string, string | undefined>
  onToggle: (facet: string, value: string | undefined) => void
}

export function Facets({ facets, selected, onToggle }: Props) {
  return (
    <aside className="facets" aria-label="Filters">
      {Object.entries(LABELS).map(([key, label]) => {
        const buckets = facets[key] ?? []
        if (buckets.length === 0) return null
        return (
          <section key={key}>
            <h3>{label}</h3>
            <ul>
              {buckets.map((b) => {
                const isOn = selected[key] === b.value
                return (
                  <li key={b.value}>
                    <label>
                      <input type="checkbox" checked={isOn} onChange={() => onToggle(key, isOn ? undefined : b.value)} />
                      <span className="facet-value">{b.value}</span>
                      <span className="count">{b.count.toLocaleString()}</span>
                    </label>
                  </li>
                )
              })}
            </ul>
          </section>
        )
      })}
    </aside>
  )
}
