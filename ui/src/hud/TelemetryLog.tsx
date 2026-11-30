import { formatBytes } from '../lib'
import type { HistoryItem, UploadOutcome } from '../types'

const outcome: Record<UploadOutcome, { code: string; tone: string; text: string }> = {
  Completed: { code: 'OK', tone: 'success', text: 'Stored and verified' },
  CompletedDuplicate: { code: 'DUP', tone: 'success', text: 'Already stored, linked' },
  Failed: { code: 'ERR', tone: 'danger', text: 'Failed' },
  Cancelled: { code: 'CXL', tone: 'idle', text: 'Cancelled by device' },
  Expired: { code: 'EXP', tone: 'warn', text: 'Abandoned before finishing' },
}

const errorText: Record<string, string> = {
  FILE_HASH_MISMATCH: 'Corrupted, rejected',
  UPLOAD_EXPIRED: 'Abandoned before finishing',
  UPLOAD_INTERRUPTED: 'Transfer interrupted',
  STORAGE_UNAVAILABLE: 'Storage unavailable',
  STORAGE_FULL: 'Storage full',
}

const time = new Intl.DateTimeFormat(undefined, { hour: '2-digit', minute: '2-digit', second: '2-digit', hour12: false })
const day = new Intl.DateTimeFormat(undefined, { month: 'short', day: '2-digit' })

/** Monospace telemetry feed of upload outcomes. New lines slide in; existing lines stay put. */
export function TelemetryLog({ items, emptyText, compact = false }: { items: HistoryItem[]; emptyText: string; compact?: boolean }) {
  return (
    <div className={`telemetry ${compact ? 'compact' : ''}`}>
      <ol aria-label="Upload telemetry">
        {items.map((h) => {
          const o = outcome[h.outcome]
          const when = new Date(h.finishedAt)
          return (
            <li key={h.id} className={`tl-line tone-${o.tone}`}>
              <time dateTime={h.finishedAt} title={when.toLocaleString()}>
                {!compact && <span className="tl-day">{day.format(when)} </span>}
                {time.format(when)}
              </time>
              <span className="tl-code">[{o.code.padEnd(3, ' ')}]</span>
              <span className="tl-file" title={h.fileName}>{h.fileName}</span>
              <span className="tl-size">{formatBytes(h.sizeBytes)}</span>
              <span className="tl-device">◂ {h.deviceName}</span>
              {!compact && <span className="tl-detail">{h.errorCode ? (errorText[h.errorCode] ?? h.errorCode) : o.text}</span>}
            </li>
          )
        })}
      </ol>
      <div className="tl-idle">
        {items.length === 0 ? emptyText : 'Awaiting telemetry'}
        <span className="caret" aria-hidden />
      </div>
    </div>
  )
}
