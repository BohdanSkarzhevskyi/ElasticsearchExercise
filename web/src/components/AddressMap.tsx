import 'leaflet/dist/leaflet.css'
import L from 'leaflet'
import { useEffect } from 'react'
import { CircleMarker, MapContainer, TileLayer, Tooltip, useMap, useMapEvents } from 'react-leaflet'
import type { AddressHit } from '../api'

const NL_CENTER: L.LatLngTuple = [52.2, 5.3]

interface Props {
  hits: AddressHit[]
  selectedId?: string
  nearbyEnabled: boolean
  onMapClick: (lat: number, lon: number) => void
  onSelect: (hit: AddressHit) => void
}

function FitToHits({ hits, selectedId }: { hits: AddressHit[]; selectedId?: string }) {
  const map = useMap()
  useEffect(() => {
    const selected = hits.find((h) => h.address.id === selectedId)
    if (selected?.address.latitude && selected.address.longitude) {
      map.setView([selected.address.latitude, selected.address.longitude], Math.max(map.getZoom(), 17))
      return
    }
    const points = hits
      .filter((h) => h.address.latitude && h.address.longitude)
      .map((h) => [h.address.latitude!, h.address.longitude!] as L.LatLngTuple)
    if (points.length > 0) map.fitBounds(L.latLngBounds(points), { padding: [30, 30], maxZoom: 17 })
  }, [hits, selectedId, map])
  return null
}

function ClickHandler({ onClick }: { onClick: (lat: number, lon: number) => void }) {
  useMapEvents({ click: (e) => onClick(e.latlng.lat, e.latlng.lng) })
  return null
}

export function AddressMap({ hits, selectedId, nearbyEnabled, onMapClick, onSelect }: Props) {
  return (
    <div className="map-wrap">
      <MapContainer center={NL_CENTER} zoom={7} scrollWheelZoom className="map">
        <TileLayer
          attribution='&copy; <a href="https://www.openstreetmap.org/copyright">OpenStreetMap</a> contributors'
          url="https://{s}.tile.openstreetmap.org/{z}/{x}/{y}.png"
        />
        {hits
          .filter((h) => h.address.latitude && h.address.longitude)
          .map((h) => (
            <CircleMarker
              key={h.address.id}
              center={[h.address.latitude!, h.address.longitude!]}
              radius={h.address.id === selectedId ? 9 : 6}
              pathOptions={{ color: h.address.id === selectedId ? '#c2410c' : '#1d4ed8', weight: 2, fillOpacity: 0.6 }}
              eventHandlers={{ click: () => onSelect(h) }}
            >
              <Tooltip>{h.address.displayName}</Tooltip>
            </CircleMarker>
          ))}
        <FitToHits hits={hits} selectedId={selectedId} />
        {nearbyEnabled && <ClickHandler onClick={onMapClick} />}
      </MapContainer>
      {nearbyEnabled && <p className="map-hint">Click the map to find addresses within 300 m (geo_distance query).</p>}
    </div>
  )
}
