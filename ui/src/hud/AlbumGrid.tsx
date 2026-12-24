import type { Album } from '../types'
import { countFiles } from '../lib'
import { Thumb } from './Thumb'

/** Albums as covers. The cover is the newest photo or video in the album. */
export function AlbumGrid({ albums, showPhone, onOpen }: { albums?: Album[]; showPhone: boolean; onOpen: (album: Album) => void }) {
  if (!albums) return <p className="empty">Loading…</p>
  if (albums.length === 0) return <p className="empty">No albums yet. Select files under Photos &amp; videos, then choose “Add to album…”.</p>
  return (
    <div className="album-grid">
      {albums.map((a) => (
        <button key={a.id} className="album" onClick={() => onOpen(a)}>
          {a.coverFileId ? <Thumb fileId={a.coverFileId} fallback="No preview" /> : <div className="thumb"><span className="muted">{a.count === 0 ? 'Empty' : 'No photos'}</span></div>}
          <strong title={a.name}>{a.name}</strong>
          <span className="muted">{countFiles(a.count)}{showPhone && ` · ${a.deviceName}`}</span>
        </button>
      ))}
    </div>
  )
}
