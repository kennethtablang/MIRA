import { formatBytes } from '../lib'
import type { HistoryItem, UploadOutcome } from '../types'

const outcome: Record<UploadOutcome, { icon: string; tone: string; text: string }> = {
  Completed: { icon: '✓', tone: 'success', text: 'Backed up' },
  CompletedDuplicate: { icon: '✓', tone: 'success', text: 'Already backed up' },
  Failed: { icon: '✕', tone: 'danger', text: 'Failed' },
  Cancelled: { icon: '–', tone: 'idle', text: 'Cancelled on the phone' },
  Expired: { icon: '!', tone: 'warn', text: 'Not finished in time' },
}

const errorText: Record<string, string> = {
  FILE_HASH_MISMATCH: 'Arrived damaged, not stored',
  UPLOAD_EXPIRED: 'Not finished in time',
  UPLOAD_INTERRUPTED: 'Connection lost',
  STORAGE_UNAVAILABLE: 'Backup drive not available',
  STORAGE_FULL: 'Backup drive full',
}

const time = new Intl.DateTimeFormat(undefined, { hour: 'numeric', minute: '2-digit' })
const day = new Intl.DateTimeFormat(undefined, { weekday: 'long', day: 'numeric', month: 'long', year: 'numeric' })

/** Finished uploads, newest first, under a heading for each day. */
export function ActivityList({ items, emptyText, compact = false }: { items: HistoryItem[]; emptyText: string; compact?: boolean }) {
  if (items.length === 0) return <p className="empty">{emptyText}</p>
  const days: { title: string; items: HistoryItem[] }[] = []
  for (const item of items) {
    const title = day.format(new Date(item.finishedAt))
    if (days[days.length - 1]?.title === title) days[days.length - 1].items.push(item)
    else days.push({ title, items: [item] })
  }
  return (
    <div className={`activity ${compact ? 'compact' : ''}`}>
      {days.map((d) => (
        <section key={d.title}>
          {!compact && <h3 className="activity-day">{d.title}</h3>}
          <ol>
            {d.items.map((h) => {
              const o = outcome[h.outcome]
              const when = new Date(h.finishedAt)
              const text = h.errorCode ? (errorText[h.errorCode] ?? o.text) : o.text
              return (
                <li key={h.id} className={`activity-row tone-${o.tone}`}>
                  <span className="activity-icon" role="img" aria-label={text} title={text}>{o.icon}</span>
                  <span className="activity-file" title={h.fileName}>{h.fileName}</span>
                  {!compact && <span className="activity-text">{text}</span>}
                  {!compact && <span className="activity-device">{h.deviceName}</span>}
                  <span className="activity-size">{formatBytes(h.sizeBytes)}</span>
                  <time dateTime={h.finishedAt} title={when.toLocaleString()}>{time.format(when)}</time>
                </li>
              )
            })}
          </ol>
        </section>
      ))}
    </div>
  )
}
