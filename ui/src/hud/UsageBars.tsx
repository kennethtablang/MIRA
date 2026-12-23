import { formatBytes } from '../lib'
import type { Usage } from '../types'

const names = { Photo: 'Photos', Video: 'Videos', Document: 'Documents', Audio: 'Audio', Other: 'Other' }

/** What the backups consist of, largest first. Bars are relative to the largest type. */
export function UsageBars({ usage }: { usage: Usage }) {
  const max = Math.max(1, ...usage.categories.map((c) => c.bytes))
  return (
    <ul className="usage" aria-label="Space by type">
      {usage.categories.map((c) => (
        <li key={c.category}>
          <span>{names[c.category]}</span>
          <span className="usage-bar" aria-hidden><i style={{ width: `${Math.max(1, (c.bytes / max) * 100)}%` }} /></span>
          <span className="mono">{formatBytes(c.bytes)}</span>
        </li>
      ))}
    </ul>
  )
}
