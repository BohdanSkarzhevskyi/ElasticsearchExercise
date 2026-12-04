import { useEffect, useState } from 'react'
import { api, type Stats } from '../api'

interface Props {
  open: boolean
  onClose: () => void
}

/** Slide-over drawer with dataset size and the latest PDOK import runs. Loaded lazily on first open. */
export function StatsPanel({ open, onClose }: Props) {
  const [stats, setStats] = useState<Stats>()
  const [error, setError] = useState<string>()
  const [requested, setRequested] = useState(false)

  if (open && !requested) setRequested(true)

  useEffect(() => {
    if (!requested) return
    const ctrl = new AbortController()
    api.stats(ctrl.signal).then(setStats).catch((e: Error) => e.name !== 'AbortError' && setError(e.message))
    return () => ctrl.abort()
  }, [requested])

  useEffect(() => {
    if (!open) return
    const onKey = (e: KeyboardEvent) => e.key === 'Escape' && onClose()
    window.addEventListener('keydown', onKey)
    return () => window.removeEventListener('keydown', onKey)
  }, [open, onClose])

  return (
    <>
      <div className={`scrim ${open ? 'open' : ''}`} onClick={onClose} aria-hidden="true" />
      <aside className={`drawer ${open ? 'open' : ''}`} aria-label="Data and imports" aria-hidden={!open} inert={!open}>
        <div className="drawer-head">
          <h2>Data &amp; imports</h2>
          <button type="button" className="detail-close" onClick={onClose} aria-label="Close">
            ×
          </button>
        </div>

        {error ? (
          <p className="error">Stats unavailable: {error}</p>
        ) : !stats ? (
          <p className="muted">Loading statistics…</p>
        ) : (
          <>
            <div className="kpis">
              <div className="kpi">
                <span className="kpi-value">{stats.totalAddresses.toLocaleString()}</span>
                <span className="kpi-label">addresses in Azure SQL</span>
              </div>
              <div className="kpi">
                <span className="kpi-value">{stats.areas.length.toLocaleString()}</span>
                <span className="kpi-label">municipalities</span>
              </div>
            </div>

            <h3>Recent imports</h3>
            {stats.recentImports.length === 0 ? (
              <p className="muted">No imports yet.</p>
            ) : (
              <ul className="imports">
                {stats.recentImports.map((r) => (
                  <li key={r.id}>
                    <div className="import-head">
                      <span className="import-area">{r.postcodeArea}</span>
                      <span className={`status ${r.status.toLowerCase()}`}>{r.status}</span>
                      <time dateTime={r.startedAt}>
                        {new Date(r.startedAt).toISOString().slice(0, 16).replace('T', ' ')} UTC
                      </time>
                    </div>
                    <dl className="import-counts">
                      <div>
                        <dt>Fetched</dt>
                        <dd>{r.fetched}</dd>
                      </div>
                      <div>
                        <dt>New</dt>
                        <dd>{r.inserted}</dd>
                      </div>
                      <div>
                        <dt>Updated</dt>
                        <dd>{r.updated}</dd>
                      </div>
                      <div>
                        <dt>Same</dt>
                        <dd>{r.unchanged}</dd>
                      </div>
                      <div>
                        <dt>Indexed</dt>
                        <dd>{r.indexed}</dd>
                      </div>
                    </dl>
                  </li>
                ))}
              </ul>
            )}
          </>
        )}

        <p className="muted attribution">
          Data: Basisregistratie Adressen en Gebouwen (BAG) via PDOK Locatieserver · Map © OpenStreetMap contributors
        </p>
      </aside>
    </>
  )
}
