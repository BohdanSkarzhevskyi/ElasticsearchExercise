import { useCallback, useEffect, useState } from 'react'
import { api, type AddressHit, type AppInfo, type SearchResult, type Suggestion } from './api'
import { AddressMap } from './components/AddressMap'
import { Facets } from './components/Facets'
import { ResultsList } from './components/ResultsList'
import { SearchBox } from './components/SearchBox'
import { StatsPanel } from './components/StatsPanel'
import { useDebounce } from './useDebounce'

type Filters = { province?: string; municipality?: string; city?: string }
const PAGE_SIZE = 20

export default function App() {
  const [info, setInfo] = useState<AppInfo>()
  const [text, setText] = useState('')
  const [filters, setFilters] = useState<Filters>({})
  const [page, setPage] = useState(1)
  const [result, setResult] = useState<SearchResult>()
  const [nearby, setNearby] = useState<{ lat: number; lon: number }>()
  const [selectedId, setSelectedId] = useState<string>()
  const [error, setError] = useState<string>()
  const [loading, setLoading] = useState(false)
  const query = useDebounce(text, 250)

  useEffect(() => {
    api.info().then(setInfo).catch(() => {})
  }, [])

  useEffect(() => {
    const ctrl = new AbortController()
    setLoading(true)
    setError(undefined)
    const request = nearby
      ? api.nearby(nearby.lat, nearby.lon, 300, ctrl.signal)
      : api.search({ q: query, ...filters, page, pageSize: PAGE_SIZE }, ctrl.signal)
    request
      .then(setResult)
      .catch((e: Error) => e.name !== 'AbortError' && setError(e.message))
      .finally(() => !ctrl.signal.aborted && setLoading(false))
    return () => ctrl.abort()
  }, [query, filters, page, nearby])

  const onTextChange = (value: string) => {
    setText(value)
    setPage(1)
    setNearby(undefined)
  }

  const onPick = useCallback((s: Suggestion) => {
    setText(s.text)
    setSelectedId(s.id)
    setNearby(undefined)
    setPage(1)
  }, [])

  const onSelect = (hit: AddressHit) => setSelectedId(hit.address.id)

  const totalPages = result ? Math.min(Math.ceil(result.total / PAGE_SIZE), 10_000 / PAGE_SIZE) : 0
  const isFeatureEnv = info?.branch && info.branch !== 'main'

  return (
    <div className="app">
      <header>
        <div>
          <h1>NL Address Search</h1>
          <p className="tagline">BAG addresses from PDOK · Azure SQL · {info?.searchProvider ?? '…'}</p>
        </div>
        {info && (
          <div className={`env ${isFeatureEnv ? 'feature' : ''}`} title={`Config label: ${info.configLabel ?? '(none)'}`}>
            <strong>{info.environment}</strong>
            {info.branch && <span>branch: {info.branch}</span>}
            {info.version && <span>build: {info.version}</span>}
          </div>
        )}
      </header>
      {info?.banner && <div className="banner">{info.banner}</div>}

      <SearchBox value={text} onChange={onTextChange} onPick={onPick} />

      <div className="status-line" aria-live="polite">
        {error ? (
          <span className="error">Search failed: {error}</span>
        ) : result ? (
          <span>
            {nearby ? 'Nearby: ' : ''}
            {result.total.toLocaleString()} results · {result.tookMs} ms · {result.provider}
            {loading && ' · updating…'}
          </span>
        ) : (
          <span>Loading…</span>
        )}
        {nearby && (
          <button type="button" className="link" onClick={() => setNearby(undefined)}>
            back to text search
          </button>
        )}
      </div>

      <main>
        {!nearby && (
          <Facets
            facets={result?.facets ?? {}}
            selected={filters}
            onToggle={(facet, value) => {
              setFilters((f) => ({ ...f, [facet]: value }))
              setPage(1)
            }}
          />
        )}
        <section className="results-col">
          <ResultsList
            hits={result?.hits ?? []}
            selectedId={selectedId}
            showScore={info?.features.ShowRelevanceScore ?? false}
            onSelect={onSelect}
          />
          {!nearby && totalPages > 1 && (
            <nav className="pager" aria-label="Pagination">
              <button type="button" disabled={page <= 1} onClick={() => setPage((p) => p - 1)}>
                ← Prev
              </button>
              <span>
                Page {page} of {totalPages}
              </span>
              <button type="button" disabled={page >= totalPages} onClick={() => setPage((p) => p + 1)}>
                Next →
              </button>
            </nav>
          )}
        </section>
        <AddressMap
          hits={result?.hits ?? []}
          selectedId={selectedId}
          nearbyEnabled={info?.features.NearbySearch ?? false}
          onSelect={onSelect}
          onMapClick={(lat, lon) => {
            setNearby({ lat, lon })
            setSelectedId(undefined)
          }}
        />
      </main>

      <footer>
        <StatsPanel />
        <p className="muted">
          Data: Basisregistratie Adressen en Gebouwen (BAG) via PDOK Locatieserver · Map © OpenStreetMap contributors
        </p>
      </footer>
    </div>
  )
}
