import { NEARBY_RADIUS_M, type AddressHit } from '../api'
import { formatPostcode } from '../format'

interface Props {
  hit: AddressHit
  nearbyEnabled: boolean
  onClose: () => void
  onNearby: (lat: number, lon: number) => void
}

export function AddressDetail({ hit, nearbyEnabled, onClose, onNearby }: Props) {
  const a = hit.address
  const number = `${a.houseNumber}${a.houseLetter ?? ''}${a.houseNumberAddition ? `-${a.houseNumberAddition}` : ''}`
  const hasCoords = a.latitude != null && a.longitude != null

  return (
    <section className="detail" aria-label="Selected address">
      <button type="button" className="detail-close" onClick={onClose} aria-label="Close details">
        ×
      </button>
      <p className="detail-kicker">{a.province}</p>
      <h2>
        {a.street} {number}
      </h2>
      <p className="detail-sub">
        <span className="postcode">{formatPostcode(a.postalCode)}</span> {a.city}
      </p>
      <dl>
        <dt>Municipality</dt>
        <dd>{a.municipality}</dd>
        {a.district && (
          <>
            <dt>District</dt>
            <dd>{a.district}</dd>
          </>
        )}
        {hasCoords && (
          <>
            <dt>Coordinates</dt>
            <dd className="mono">
              {a.latitude!.toFixed(6)}, {a.longitude!.toFixed(6)}
            </dd>
          </>
        )}
        <dt>BAG id</dt>
        <dd className="mono">{a.id}</dd>
      </dl>
      {nearbyEnabled && hasCoords && (
        <button type="button" className="primary" onClick={() => onNearby(a.latitude!, a.longitude!)}>
          Addresses within {NEARBY_RADIUS_M} m
        </button>
      )}
    </section>
  )
}
