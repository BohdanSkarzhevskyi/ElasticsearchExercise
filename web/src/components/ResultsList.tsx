import type { AddressHit } from '../api'
import { Highlighted } from './Highlighted'

interface Props {
  hits: AddressHit[]
  selectedId?: string
  showScore: boolean
  onSelect: (hit: AddressHit) => void
}

export function ResultsList({ hits, selectedId, showScore, onSelect }: Props) {
  if (hits.length === 0) return <p className="empty">No addresses found.</p>
  return (
    <ol className="results">
      {hits.map((h) => (
        <li key={h.address.id} className={h.address.id === selectedId ? 'selected' : undefined}>
          <button type="button" onClick={() => onSelect(h)}>
            <span className="name">
              <Highlighted text={h.highlightedDisplayName} fallback={h.address.displayName} />
            </span>
            <span className="meta">
              {h.address.municipality} · {h.address.province}
              {h.address.neighbourhood ? ` · ${h.address.neighbourhood}` : ''}
              {h.distanceMeters != null && <> · {Math.round(h.distanceMeters)} m</>}
              {showScore && h.score != null && <> · score {h.score.toFixed(2)}</>}
            </span>
          </button>
        </li>
      ))}
    </ol>
  )
}
