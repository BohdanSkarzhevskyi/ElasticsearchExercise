import type { AddressHit } from '../api'
import { formatPostcode } from '../format'
import { Highlighted } from './Highlighted'

interface Props {
  hits: AddressHit[]
  selectedId?: string
  showScore: boolean
  onSelect: (hit: AddressHit) => void
}

export function ResultsList({ hits, selectedId, showScore, onSelect }: Props) {
  if (hits.length === 0)
    return (
      <div className="empty">
        <p>No addresses found.</p>
        <p className="muted">Try a street and number (“Damrak 1”), a postcode (“3511 KZ”) or a city.</p>
      </div>
    )
  return (
    <ol className="results">
      {hits.map((h, i) => {
        const a = h.address
        const isSelected = a.id === selectedId
        return (
          <li key={a.id}>
            <button
              type="button"
              className={isSelected ? 'result selected' : 'result'}
              aria-current={isSelected || undefined}
              onClick={() => onSelect(h)}
            >
              <span className="rank" aria-hidden="true">
                {i + 1}
              </span>
              <span className="result-body">
                <span className="name">
                  <Highlighted text={h.highlightedDisplayName} fallback={a.displayName} />
                </span>
                <span className="meta">
                  {a.city}
                  {a.municipality !== a.city && ` · ${a.municipality}`} · {a.province}
                </span>
              </span>
              <span className="result-side">
                <span className="postcode">{formatPostcode(a.postalCode)}</span>
                {h.distanceMeters != null && <span className="badge">{Math.round(h.distanceMeters)} m</span>}
                {showScore && h.score != null && <span className="badge score">{h.score.toFixed(2)}</span>}
              </span>
            </button>
          </li>
        )
      })}
    </ol>
  )
}
