import { Fragment } from 'react'

/**
 * Renders Elasticsearch highlight fragments ("Lange <mark>Elisa</mark>bethstraat") without
 * dangerouslySetInnerHTML: only <mark> is honoured, everything else is rendered as text.
 */
export function Highlighted({ text, fallback }: { text?: string | null; fallback: string }) {
  if (!text) return <>{fallback}</>
  const parts = text.split(/(<mark>.*?<\/mark>)/g).filter(Boolean)
  return (
    <>
      {parts.map((part, i) =>
        part.startsWith('<mark>') ? (
          <mark key={i}>{part.slice(6, -7)}</mark>
        ) : (
          <Fragment key={i}>{part}</Fragment>
        ),
      )}
    </>
  )
}
