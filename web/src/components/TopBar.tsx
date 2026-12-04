import type { AppInfo } from '../api'

interface Props {
  info?: AppInfo
  onOpenStats: () => void
}

export function TopBar({ info, onOpenStats }: Props) {
  const isFeatureEnv = !!info?.branch && info.branch !== 'main'
  return (
    <header className="topbar">
      <div className="brand">
        <svg className="brand-mark" viewBox="0 0 24 24" aria-hidden="true">
          <path d="M12 2a7 7 0 0 0-7 7c0 5.2 7 13 7 13s7-7.8 7-13a7 7 0 0 0-7-7Z" />
          <circle cx="12" cy="9" r="2.6" />
        </svg>
        <div>
          <h1>Adreszoeker</h1>
          <p>Dutch addresses from the BAG</p>
        </div>
      </div>

      <div className="topbar-right">
        {info && (
          <span className={`pill provider ${info.elasticsearchEnabled ? 'es' : 'sql'}`} title="Active search provider">
            <span className="dot" />
            {info.searchProvider}
          </span>
        )}
        {info && (
          <span
            className={`pill env ${isFeatureEnv ? 'feature' : ''}`}
            title={[
              `Config label: ${info.configLabel ?? '(none)'}`,
              info.branch && `Branch: ${info.branch}`,
              info.version && `Build: ${info.version}`,
            ]
              .filter(Boolean)
              .join('\n')}
          >
            {info.environment}
            {isFeatureEnv && <span className="branch">{info.branch}</span>}
          </span>
        )}
        <button type="button" className="ghost" onClick={onOpenStats}>
          <span className="ghost-long">Data &amp; imports</span>
          <span className="ghost-short">Data</span>
        </button>
      </div>
    </header>
  )
}
