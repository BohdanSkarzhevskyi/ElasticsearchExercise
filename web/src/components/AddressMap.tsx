import 'leaflet/dist/leaflet.css'
import L from 'leaflet'
import { useEffect } from 'react'
import { Circle, CircleMarker, MapContainer, TileLayer, Tooltip, useMap, useMapEvents } from 'react-leaflet'
import { NEARBY_RADIUS_M, type AddressHit } from '../api'

const NL_CENTER: L.LatLngTuple = [52.2, 5.3]
const PANEL_BREAKPOINT = 900
const PANEL_WIDTH = 420

interface Props {
  hits: AddressHit[]
  selectedId?: string
  nearby?: { lat: number; lon: number }
  nearbyEnabled: boolean
  onMapClick: (lat: number, lon: number) => void
  onSelect: (hit: AddressHit) => void
}

/** The search panel floats over the left of the map on wide screens: keep markers out from under it. */
function panelPadding(): L.PointTuple {
  return window.innerWidth >= PANEL_BREAKPOINT ? [PANEL_WIDTH + 40, 40] : [30, 30]
}

function FitToHits({ hits, selectedId }: { hits: AddressHit[]; selectedId?: string }) {
  const map = useMap()
  useEffect(() => {
    const selected = hits.find((h) => h.address.id === selectedId)
    if (selected?.address.latitude && selected.address.longitude) {
      const zoom = Math.max(map.getZoom(), 17)
      const target = map.project([selected.address.latitude, selected.address.longitude], zoom)
      // Shift the centre so the selected marker lands in the visible part of the map, not under the panel.
      const offset = window.innerWidth >= PANEL_BREAKPOINT ? (PANEL_WIDTH + 24) / 2 : 0
      map.setView(map.unproject(target.subtract([offset, 0]), zoom), zoom)
      return
    }
    const points = hits
      .filter((h) => h.address.latitude && h.address.longitude)
      .map((h) => [h.address.latitude!, h.address.longitude!] as L.LatLngTuple)
    if (points.length > 0)
      map.fitBounds(L.latLngBounds(points), { paddingTopLeft: panelPadding(), paddingBottomRight: [40, 40], maxZoom: 17 })
  }, [hits, selectedId, map])
  return null
}

function ClickHandler({ onClick }: { onClick: (lat: number, lon: number) => void }) {
  useMapEvents({ click: (e) => onClick(e.latlng.lat, e.latlng.lng) })
  return null
}

export function AddressMap({ hits, selectedId, nearby, nearbyEnabled, onMapClick, onSelect }: Props) {
  return (
    <div className={`map-wrap ${nearbyEnabled ? 'clickable' : ''}`}>
      <MapContainer center={NL_CENTER} zoom={7} scrollWheelZoom zoomControl={false} className="map">
        <TileLayer
          attribution='&copy; <a href="https://www.openstreetmap.org/copyright">OpenStreetMap</a> contributors · BAG via PDOK'
          url="https://{s}.tile.openstreetmap.org/{z}/{x}/{y}.png"
        />
        <ZoomControlRight />
        {nearby && (
          <Circle
            center={[nearby.lat, nearby.lon]}
            radius={NEARBY_RADIUS_M}
            pathOptions={{ className: 'nearby-radius', weight: 1.5, dashArray: '4 4' }}
            interactive={false}
          />
        )}
        {hits
          .filter((h) => h.address.latitude && h.address.longitude)
          // Draw the selected marker last so it sits on top of its neighbours.
          .sort((a, b) => Number(a.address.id === selectedId) - Number(b.address.id === selectedId))
          .map((h) => {
            const isSelected = h.address.id === selectedId
            return (
              <CircleMarker
                // react-leaflet only applies pathOptions.className on creation: remount when selection changes.
                key={`${h.address.id}:${isSelected}`}
                center={[h.address.latitude!, h.address.longitude!]}
                radius={isSelected ? 10 : 6}
                pathOptions={{ className: isSelected ? 'marker selected' : 'marker', weight: 2, fillOpacity: 0.85 }}
                eventHandlers={{ click: () => onSelect(h) }}
                bubblingMouseEvents={false}
              >
                <Tooltip direction="top" offset={[0, -6]}>
                  {h.address.displayName}
                </Tooltip>
              </CircleMarker>
            )
          })}
        <FitToHits hits={hits} selectedId={selectedId} />
        {nearbyEnabled && <ClickHandler onClick={onMapClick} />}
      </MapContainer>
      {nearbyEnabled && <p className="map-hint">Click anywhere on the map to search within {NEARBY_RADIUS_M} m</p>}
    </div>
  )
}

function ZoomControlRight() {
  const map = useMap()
  useEffect(() => {
    const control = L.control.zoom({ position: 'bottomright' }).addTo(map)
    return () => {
      control.remove()
    }
  }, [map])
  return null
}
