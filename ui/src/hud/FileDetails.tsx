import { useEffect, useState } from 'react'
import { api } from '../api'
import { errorMessage, formatDate } from '../lib'
import type { FileDetails as Details } from '../types'

function length(seconds: number): string {
  const s = Math.round(seconds)
  const parts = [Math.floor(s / 3600), Math.floor(s / 60) % 60, s % 60]
  return (parts[0] ? parts : parts.slice(1)).map((n, i) => (i ? String(n).padStart(2, '0') : n)).join(':')
}

const health = { Unknown: 'Verified when it was stored', Healthy: 'Healthy', Damaged: 'Damaged', Missing: 'Missing' }

/** What is known about the file in the viewer. */
export function FileDetails({ backupId }: { backupId: string }) {
  const [loaded, setLoaded] = useState<{ id: string; details?: Details; error?: string }>()
  useEffect(() => {
    let current = true
    api.get<Details>(`/files/${backupId}/details`).then(
      (details) => current && setLoaded({ id: backupId, details }),
      (e) => current && setLoaded({ id: backupId, error: errorMessage(e) }),
    )
    return () => {
      current = false
    }
  }, [backupId])

  const d = loaded?.id === backupId ? loaded.details : undefined
  const media = d?.media
  const broken = d?.health === 'Damaged' || d?.health === 'Missing'
  return (
    <aside className="viewer-details" aria-label="Details">
      {!d && <p className="muted">{loaded?.id === backupId ? loaded.error : 'Reading…'}</p>}
      {d && (
        <dl>
          {media?.camera && <><dt>Camera</dt><dd>{media.camera}</dd></>}
          {media?.width && media.height && <><dt>Dimensions</dt><dd>{media.width} × {media.height}{media.width * media.height >= 1e6 && ` (${((media.width * media.height) / 1e6).toFixed(1)} MP)`}</dd></>}
          {media?.seconds && <><dt>Length</dt><dd>{length(media.seconds)}</dd></>}
          <dt>Type</dt><dd>{d.mimeType}</dd>
          <dt>Backed up</dt><dd>{formatDate(d.uploadedAt)}</dd>
          {d.albums.length > 0 && <><dt>Albums</dt><dd>{d.albums.join(', ')}</dd></>}
          <dt>Condition</dt>
          <dd className={broken ? 'tone-danger-text' : ''}>{health[d.health]}{d.verifiedAt && `, checked ${formatDate(d.verifiedAt)}`}</dd>
          <dt>Second copy</dt><dd>{d.copiedAt ? `Yes, ${formatDate(d.copiedAt)}` : 'No'}</dd>
          <dt>In the library</dt><dd className="wrap">{d.path}</dd>
        </dl>
      )}
    </aside>
  )
}
