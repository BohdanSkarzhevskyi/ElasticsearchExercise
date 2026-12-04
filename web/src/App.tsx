import { useCallback, useEffect, useState } from 'react'
import { api, NEARBY_RADIUS_M, type AddressHit, type AppInfo, type SearchResult, type Suggestion } from './api'
import { AddressDetail } from './components/AddressDetail'
import { AddressMap } from './components/AddressMap'
import { Facets, type Filters } from './components/Facets'
import { ResultsList } from './components/ResultsList'
import { SearchBox } from './components/SearchBox'
import { StatsPanel } from './components/StatsPanel'
import { TopBar } from './components/TopBar'
import { useDebounce } from './useDebounce'

const PAGE_SIZE = 20

export default function App() {
  const [info, setInfo] = useState<AppInfo>()
  const [text, setText] = useState('')
  const [filters, setFilters] = useState<Filters>({})
  const [page, setPage] = useState(1)
  const [result, setResult] = useState<SearchResult>()
  const [nearby, setNearby] = useState<{ lat: number; lon: number }>()
  const [picked, setPicked] = useState<AddressHit>()
  const [pendingId, setPendingId] = useState<string>()
  const [error, setError] = useState<string>()
  const [loading, setLoading] = useState(false)
  const [statsOpen, setStatsOpen] = useState(false)
  const query = useDebounce(text, 250)

  useEffect(() => {
    api.info().then(setInfo).catch(() => {})
  }, [])

  useEffect(() => {
    const ctrl = new AbortController()
    setLoading(true)
    setError(undefined)
    const request = nearby
      ? api.nearby(nearby.lat, nearby.lon, NEARBY_RADIUS_M, ctrl.signal)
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
    setPicked(undefined)
    setPendingId(s.id)
    setNearby(undefined)
    setPage(1)
  }, [])

  const searchNearby = (lat: number, lon: number) => {
    setNearby({ lat, lon })
    select(undefined)
  }

  const nearbyEnabled = info?.features.NearbySearch ?? false
  const totalPages = result ? Math.min(Math.ceil(result.total / PAGE_SIZE), 10_000 / PAGE_SIZE) : 0
  const hits = result?.hits ?? []
  // A picked suggestion becomes the selection as soon as it appears in the results.
  const selected = picked ?? (pendingId ? hits.find((h) => h.address.id === pendingId) : undefined)
  const select = (hit: AddressHit | undefined) => {
    setPicked(hit)
    setPendingId(undefined)
  }

  return (
    <div className="shell">
      <TopBar info={info} onOpenStats={() => setStatsOpen(true)} />

      <div className="stage">
        <AddressMap
          hits={hits}
          selectedId={selected?.address.id}
          nearby={nearby}
          nearbyEnabled={nearbyEnabled}
          onSelect={select}
          onMapClick={searchNearby}
        />

        <aside className="panel" aria-label="Search">
          {info?.banner && <div className="banner">{info.banner}</div>}
          <SearchBox value={text} onChange={onTextChange} onPick={onPick} />

          {nearby ? (
            <div className="mode-nearby">
              <span>
                Within {NEARBY_RADIUS_M} m of {nearby.lat.toFixed(5)}, {nearby.lon.toFixed(5)}
              </span>
              <button type="button" className="link" onClick={() => setNearby(undefined)}>
                Back to text search
              </button>
            </div>
          ) : (
            <Facets
              facets={result?.facets ?? {}}
              selected={filters}
              onChange={(facet, value) => {
                setFilters((f) => ({ ...f, [facet]: value }))
                setPage(1)
              }}
            />
          )}

          <div className="status-line" aria-live="polite">
            {error ? (
              <span className="error">Search failed: {error}</span>
            ) : result ? (
              <>
                <span>
                  <strong>{result.total.toLocaleString()}</strong> {result.total === 1 ? 'address' : 'addresses'}
                </span>
                <span className="timing">
                  {result.tookMs} ms · {result.provider}
                  {loading && <span className="spinner" aria-label="updating" />}
                </span>
              </>
            ) : (
              <span>Loading…</span>
            )}
          </div>

          <div className="results-scroll">
            <ResultsList
              hits={hits}
              selectedId={selected?.address.id}
              showScore={info?.features.ShowRelevanceScore ?? false}
              onSelect={select}
            />
          </div>

          {!nearby && totalPages > 1 && (
            <nav className="pager" aria-label="Pagination">
              <button type="button" disabled={page <= 1} onClick={() => setPage((p) => p - 1)} aria-label="Previous page">
                ‹
              </button>
              <span>
                {page} / {totalPages}
              </span>
              <button
                type="button"
                disabled={page >= totalPages}
                onClick={() => setPage((p) => p + 1)}
                aria-label="Next page"
              >
                ›
              </button>
            </nav>
          )}
        </aside>

        {selected && (
          <AddressDetail
            hit={selected}
            nearbyEnabled={nearbyEnabled}
            onClose={() => select(undefined)}
            onNearby={searchNearby}
          />
        )}
      </div>

      <StatsPanel open={statsOpen} onClose={() => setStatsOpen(false)} />
    </div>
  )
}
