import { useEffect, useState } from 'react'
import { api, type Stats } from '../api'

export function StatsPanel() {
  const [stats, setStats] = useState<Stats>()
  const [error, setError] = useState<string>()

  useEffect(() => {
    const ctrl = new AbortController()
    api.stats(ctrl.signal).then(setStats).catch((e: Error) => e.name !== 'AbortError' && setError(e.message))
    return () => ctrl.abort()
  }, [])

  if (error) return <p className="error">Stats unavailable: {error}</p>
  if (!stats) return <p className="muted">Loading statistics…</p>

  return (
    <details className="stats">
      <summary>
        {stats.totalAddresses.toLocaleString()} addresses in Azure SQL · {stats.areas.length} municipalities · last
        imports
      </summary>
      <table>
        <thead>
          <tr>
            <th>Area</th>
            <th>Status</th>
            <th>Fetched</th>
            <th>New</th>
            <th>Updated</th>
            <th>Unchanged</th>
            <th>Indexed</th>
            <th>Started (UTC)</th>
          </tr>
        </thead>
        <tbody>
          {stats.recentImports.map((r) => (
            <tr key={r.id}>
              <td>{r.postcodeArea}</td>
              <td className={`status ${r.status.toLowerCase()}`}>{r.status}</td>
              <td>{r.fetched}</td>
              <td>{r.inserted}</td>
              <td>{r.updated}</td>
              <td>{r.unchanged}</td>
              <td>{r.indexed}</td>
              <td>{new Date(r.startedAt).toISOString().slice(0, 16).replace('T', ' ')}</td>
            </tr>
          ))}
        </tbody>
      </table>
    </details>
  )
}
