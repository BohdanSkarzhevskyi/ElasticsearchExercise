/** Radius of the map-click / "nearby" geo_distance search. */
export const NEARBY_RADIUS_M = 300

export interface Address {
  id: string
  displayName: string
  street: string
  houseNumber: number
  houseLetter?: string | null
  houseNumberAddition?: string | null
  postalCode: string
  city: string
  municipality: string
  province: string
  neighbourhood?: string | null
  district?: string | null
  latitude?: number | null
  longitude?: number | null
}

export interface AddressHit {
  address: Address
  score?: number | null
  highlightedDisplayName?: string | null
  distanceMeters?: number | null
}

export interface FacetBucket {
  value: string
  count: number
}

export interface SearchResult {
  total: number
  hits: AddressHit[]
  facets: Record<string, FacetBucket[]>
  provider: string
  tookMs: number
}

export interface Suggestion {
  id: string
  text: string
  highlighted?: string | null
}

export interface AppInfo {
  environment: string
  branch?: string | null
  configLabel?: string | null
  version?: string | null
  banner?: string | null
  searchProvider: string
  elasticsearchEnabled: boolean
  features: Record<string, boolean>
}

export interface ImportRun {
  id: number
  postcodeArea: string
  startedAt: string
  completedAt?: string | null
  status: string
  fetched: number
  inserted: number
  updated: number
  unchanged: number
  indexed: number
}

export interface Stats {
  totalAddresses: number
  areas: { province: string; municipality: string; addresses: number; lastUpdated?: string | null }[]
  recentImports: ImportRun[]
}

export interface SearchParams {
  q?: string
  province?: string
  municipality?: string
  city?: string
  page?: number
  pageSize?: number
}

export function buildQuery(params: object): string {
  const qs = new URLSearchParams()
  for (const [key, value] of Object.entries(params)) {
    if (value !== undefined && value !== null && value !== '') qs.set(key, String(value))
  }
  const s = qs.toString()
  return s ? `?${s}` : ''
}

async function get<T>(path: string, signal?: AbortSignal): Promise<T> {
  const res = await fetch(path, { signal, headers: { Accept: 'application/json' } })
  if (!res.ok) {
    let detail = res.statusText
    try {
      const problem = await res.json()
      detail = problem.title ?? problem.detail ?? detail
    } catch {
      /* not JSON */
    }
    throw new Error(`${res.status} ${detail}`)
  }
  return res.json() as Promise<T>
}

export const api = {
  info: (signal?: AbortSignal) => get<AppInfo>('/api/info', signal),
  search: (p: SearchParams, signal?: AbortSignal) => get<SearchResult>(`/api/addresses/search${buildQuery(p)}`, signal),
  suggest: (q: string, signal?: AbortSignal) => get<Suggestion[]>(`/api/addresses/suggest${buildQuery({ q })}`, signal),
  nearby: (lat: number, lon: number, radius: number, signal?: AbortSignal) =>
    get<SearchResult>(`/api/addresses/nearby${buildQuery({ lat, lon, radius })}`, signal),
  stats: (signal?: AbortSignal) => get<Stats>('/api/stats', signal),
}
