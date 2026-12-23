import { useCallback, useEffect, useRef, useState, type CSSProperties, type ReactNode } from 'react'
import { createPortal } from 'react-dom'
import { api } from '../api'
import { errorMessage, formatBytes, formatDate, useData } from '../lib'
import type { Album, BackupItem, Device, ExportResult, Paged, TimelineMonth } from '../types'
import { Alert, PageHeader, Panel } from '../hud/Hud'
import { ImportPanel } from '../hud/ImportPanel'
import { Thumb } from '../hud/Thumb'

export type View = 'media' | 'documents' | 'all' | 'favorites' | 'memories' | 'trash'
const views: { id: View; label: string; query: string }[] = [
  { id: 'media', label: 'Photos & videos', query: '&media=true&sort=Taken' },
  { id: 'documents', label: 'Documents', query: '&category=Document' },
  { id: 'all', label: 'All files', query: '' },
  { id: 'favorites', label: 'Favorites', query: '&favorite=true&sort=Taken' },
  { id: 'memories', label: 'On this day', query: '' },
  { id: 'trash', label: 'Trash', query: '&trash=true' },
]
const badges: Record<BackupItem['category'], string> = { Photo: 'IMG', Video: 'VID', Audio: 'AUD', Document: 'DOC', Other: 'BIN' }
const PAGE_SIZE = 60
const TRASH_DAYS = 30

const dayTitle = new Intl.DateTimeFormat(undefined, { weekday: 'long', day: 'numeric', month: 'long' })
const dayTitleWithYear = new Intl.DateTimeFormat(undefined, { day: 'numeric', month: 'long', year: 'numeric' })
const taken = (item: BackupItem) => new Date(item.originalCreatedAt ?? item.uploadedAt)

function titleOf(date: Date): string {
  const today = new Date()
  const days = Math.round((new Date(today.toDateString()).getTime() - new Date(date.toDateString()).getTime()) / 86400000)
  if (days === 0) return 'Today'
  if (days === 1) return 'Yesterday'
  return (date.getFullYear() === today.getFullYear() ? dayTitle : dayTitleWithYear).format(date)
}

/** Photos in one group per day; other lists stay in one group without a heading. */
function groupByDay(items: BackupItem[], byDay: boolean): { title?: string; items: BackupItem[] }[] {
  if (!byDay) return [{ items }]
  const groups: { title: string; items: BackupItem[] }[] = []
  for (const item of items) {
    const title = titleOf(taken(item))
    const last = groups[groups.length - 1]
    if (last?.title === title) last.items.push(item)
    else groups.push({ title, items: [item] })
  }
  return groups
}

// A period is "2011" or "2011-7", in local time.
const monthName = new Intl.DateTimeFormat(undefined, { month: 'long', year: 'numeric' })
const parsePeriod = (period: string) => period.split('-').map(Number) as [number, number | undefined]

function periodName(period: string): string {
  const [year, month] = parsePeriod(period)
  return month ? monthName.format(new Date(year, month - 1, 1)) : `All of ${year}`
}

function periodQuery(period: string): string {
  if (!period) return ''
  const [year, month] = parsePeriod(period)
  const from = new Date(year, month ? month - 1 : 0, 1)
  const to = month ? new Date(year, month, 1) : new Date(year + 1, 0, 1)
  return `&from=${from.toISOString()}&to=${to.toISOString()}`
}

function hasPeriod(timeline: TimelineMonth[], period: string): boolean {
  const [year, month] = parsePeriod(period)
  return timeline.some((m) => m.year === year && (!month || m.month === month))
}

function daysLeft(deletedAt: string): string {
  const days = Math.max(0, Math.ceil(TRASH_DAYS - (Date.now() - new Date(deletedAt).getTime()) / 86400000))
  if (days === 0) return 'Ready to delete'
  return days === 1 ? '1 day left' : `${days} days left`
}

/** @param start Opens the page on this view, with this photo showing. */
export function LibraryPage({ start }: { start?: { view: View; open: string } }) {
  const devices = useData(() => api.get<Device[]>('/devices'))
  const albums = useData(() => api.get<Album[]>('/albums'))
  const [view, setView] = useState<View>(start?.view ?? 'media')
  const [device, setDevice] = useState('')
  const [album, setAlbum] = useState('')
  const [period, setPeriod] = useState('')
  const [timeline, setTimeline] = useState<TimelineMonth[]>([])
  const [text, setText] = useState('')
  const [search, setSearch] = useState('')
  const [page, setPage] = useState(1)
  const [data, setData] = useState<Paged<BackupItem>>()
  const [selected, setSelected] = useState<ReadonlySet<string>>(new Set())
  const [open, setOpen] = useState(start?.open)
  const [busy, setBusy] = useState<string>()
  const [confirming, setConfirming] = useState(false)
  const [notice, setNotice] = useState<{ tone: 'info' | 'danger'; title: string; text: string }>()
  const [version, setVersion] = useState(0)
  const [importing, setImporting] = useState(false)
  const [naming, setNaming] = useState<'create' | 'rename'>()
  const [name, setName] = useState('')
  const top = useRef<HTMLDivElement>(null)
  const lastToggled = useRef<string>(undefined)

  useEffect(() => {
    const id = window.setTimeout(() => {
      setSearch(text.trim())
      setPage(1)
    }, 300)
    return () => window.clearTimeout(id)
  }, [text])

  const filter = views.find((v) => v.id === view)!.query + (device && `&deviceId=${device}`) + (album && `&albumId=${album}`) + (search && `&search=${encodeURIComponent(search)}`)
  const query = view === 'memories'
    ? `/files/memories?offsetMinutes=${-new Date().getTimezoneOffset()}`
    : `/files?page=${page}&pageSize=${PAGE_SIZE}${filter}${periodQuery(period)}`

  useEffect(() => {
    if (view === 'memories') return
    let current = true
    api.get<TimelineMonth[]>(`/files/timeline?offsetMinutes=${-new Date().getTimezoneOffset()}${filter}`).then(
      (months) => current && setTimeline(months),
      () => current && setTimeline([]), // the list itself reports the problem
    )
    return () => {
      current = false
    }
  }, [view, filter, version])

  useEffect(() => {
    let current = true
    api.get<Paged<BackupItem> | BackupItem[]>(query).then(
      (result) => {
        if (!current) return
        setData(Array.isArray(result) ? { items: result, page: 1, pageSize: Math.max(1, result.length), totalCount: result.length, hasMore: false } : result)
        setSelected(new Set())
        setConfirming(false)
        setNaming(undefined)
      },
      (e) => current && setNotice({ tone: 'danger', title: 'Library unavailable', text: errorMessage(e) }),
    )
    return () => {
      current = false
    }
  }, [query, version])

  const items = data?.items ?? []
  const openIndex = items.findIndex((i) => i.backupId === open)
  const pages = data ? Math.max(1, Math.ceil(data.totalCount / data.pageSize)) : 1
  const trash = view === 'trash'
  const byDay = view === 'media' || view === 'favorites' || view === 'memories'
  const chosenAlbum = albums.data?.find((a) => a.id === album)

  function change(apply: () => void) {
    apply()
    setPage(1)
    setNotice(undefined)
  }

  function go(next: number) {
    setPage(next)
    top.current?.scrollIntoView({ block: 'start' })
  }

  /** With Shift, everything between the previous click and this one is selected as well. */
  function toggle(id: string, range: boolean) {
    const next = new Set(selected)
    const from = items.findIndex((i) => i.backupId === lastToggled.current)
    const to = items.findIndex((i) => i.backupId === id)
    if (range && from >= 0) items.slice(Math.min(from, to), Math.max(from, to) + 1).forEach((i) => next.add(i.backupId))
    else if (!next.delete(id)) next.add(id)
    lastToggled.current = id
    setSelected(next)
    setConfirming(false)
  }

  async function run(name: string, action: () => Promise<string | undefined>, reload = true) {
    setBusy(name)
    setNotice(undefined)
    try {
      const done = await action()
      if (done) setNotice({ tone: 'info', title: 'Done', text: done })
      if (reload) {
        setVersion((v) => v + 1)
        void albums.refresh()
      }
    } catch (e) {
      setNotice({ tone: 'danger', title: 'Not done', text: errorMessage(e) })
    } finally {
      setBusy(undefined)
    }
  }

  const refreshAlbums = albums.refresh
  const imported = useCallback(() => {
    setVersion((v) => v + 1)
    void refreshAlbums()
  }, [refreshAlbums])

  const count = (n: number) => `${n.toLocaleString()} ${n === 1 ? 'file' : 'files'}`
  const act = (action: string, ids: string[], done?: (n: number) => string) =>
    run(action, async () => {
      const { changed } = await api.post<{ changed: number }>('/files/actions', { backupIds: ids, action })
      if (action === 'Trash' || action === 'Restore') setOpen(undefined)
      return done?.(changed)
    })
  const moveToTrash = (ids: string[]) =>
    act('Trash', ids, (n) => `${count(n)} moved to the trash. MIRA deletes them for good after ${TRASH_DAYS} days, but asks you first when a phone has 20 or more in the trash. Copies on the phone are not touched.`)
  const restore = (ids: string[]) => act('Restore', ids, (n) => `${count(n)} restored.`)
  const exportFiles = (ids: string[]) =>
    run('export', async () => {
      const result = await api.post<ExportResult | undefined>('/files/export', { backupIds: ids })
      if (!result) return undefined
      if (result.failed.length > 0) throw new Error(`${count(result.copied)} copied, but these failed: ${result.failed.slice(0, 10).join(', ')}`)
      return `${count(result.copied)} copied to ${result.folder}`
    }, false)
  const purge = (ids: string[] | null) =>
    run('purge', async () => {
      const { changed } = await api.post<{ changed: number }>('/files/trash/empty', { backupIds: ids })
      return `${count(changed)} deleted for good.`
    })
  const openFile = (item: BackupItem) => run('open', () => api.post<undefined>(`/files/${item.fileId}/open`), false)
  const showInFolder = (item: BackupItem) =>
    run('reveal', async () => {
      const { marked } = await api.post<{ marked: boolean }>(`/files/${item.fileId}/reveal`)
      // For every file: the type shown here comes from the phone and may be wrong.
      if (!marked)
        throw new Error('This drive can’t mark files as untrusted, so Windows won’t warn you before opening this one. Only open it if you trust where it came from.')
      return undefined
    }, false)

  const addToAlbum = (target: { id: string; name: string }, ids: string[]) =>
    run('album', async () => {
      const { changed } = await api.post<{ changed: number }>(`/albums/${target.id}/items`, { backupIds: ids })
      setSelected(new Set())
      return changed === 0 ? `Already in ${target.name}.` : `${count(changed)} added to ${target.name}.`
    }, false).then(() => albums.refresh())
  const removeFromAlbum = (ids: string[]) =>
    run('album', async () => {
      const { changed } = await api.post<{ changed: number }>(`/albums/${album}/items`, { backupIds: ids, remove: true })
      return `${count(changed)} removed from the album. They are still in the library.`
    })
  const deleteAlbum = () =>
    run('album', async () => {
      await api.del(`/albums/${album}`)
      setAlbum('')
      return 'Album deleted. Its files are still in the library.'
    })

  async function saveName() {
    const text = name.trim()
    if (!text) return
    if (naming === 'rename') {
      await run('album', async () => {
        await api.put(`/albums/${album}`, { name: text })
        return undefined
      })
    } else {
      let created: Album | undefined
      await run('album', async () => {
        created = await api.post<Album>(`/devices/${owners[0]}/albums`, { name: text })
        return undefined
      }, false)
      if (created) await addToAlbum(created, ids)
    }
    setNaming(undefined)
  }

  const ids = [...selected]
  const owners = [...new Set(items.filter((i) => selected.has(i.backupId)).map((i) => i.deviceId))]

  return (
    <div ref={top}>
      <PageHeader title="Library" subtitle="Everything your phones have backed up to this computer." />

      {importing && <ImportPanel devices={devices.data ?? []} onChanged={imported} onClose={() => setImporting(false)} />}

      <div className="lib-bar">
        <div className="lib-views" role="group" aria-label="Show">
          {views.map((v) => (
            <button key={v.id} className={`btn btn-small ${view === v.id ? 'btn-primary' : ''}`} aria-pressed={view === v.id} onClick={() => change(() => { setView(v.id); setPeriod('') })}>
              {v.label}
            </button>
          ))}
        </div>
        <select aria-label="Phone" value={device} onChange={(e) => change(() => { setDevice(e.target.value); setAlbum(''); setPeriod('') })}>
          <option value="">All phones</option>
          {devices.data?.map((d) => <option key={d.id} value={d.id}>{d.name}</option>)}
        </select>
        <select aria-label="Album" value={album} onChange={(e) => change(() => { setAlbum(e.target.value); setPeriod('') })}>
          <option value="">All albums</option>
          {albums.data?.filter((a) => !device || a.deviceId === device).map((a) => (
            <option key={a.id} value={a.id}>{a.name} ({a.count}) · {a.deviceName}</option>
          ))}
        </select>
        {view !== 'memories' && (
          <select aria-label="Date" value={period} onChange={(e) => change(() => setPeriod(e.target.value))}>
            <option value="">Any date</option>
            {period && !hasPeriod(timeline, period) && <option value={period}>{periodName(period)} (0)</option>}
            {[...new Set(timeline.map((m) => m.year))].map((year) => {
              const months = timeline.filter((m) => m.year === year)
              return (
                <optgroup key={year} label={String(year)}>
                  <option value={year}>All of {year} ({months.reduce((n, m) => n + m.count, 0).toLocaleString()})</option>
                  {months.map((m) => <option key={m.month} value={`${year}-${m.month}`}>{periodName(`${year}-${m.month}`)} ({m.count.toLocaleString()})</option>)}
                </optgroup>
              )
            })}
          </select>
        )}
        {!importing && <button className="btn btn-small" onClick={() => setImporting(true)}>Add files from this PC</button>}
        <input type="search" aria-label="Search file names" placeholder="Search file names" value={text} onChange={(e) => setText(e.target.value)} />
      </div>

      {notice && <Alert tone={notice.tone} title={notice.title} action={<button className="btn" onClick={() => setNotice(undefined)}>Dismiss</button>}>{notice.text}</Alert>}

      <Panel
        title={selected.size > 0 ? `${selected.size} selected` : views.find((v) => v.id === view)!.label}
        tag={data ? `${data.totalCount.toLocaleString()} FILES` : 'LIB-02'}
        actions={
          <div className="pager">
            <button className="btn btn-small" disabled={page <= 1} onClick={() => go(page - 1)}>◂ Previous</button>
            <span className="mono muted">{page}/{pages}</span>
            <button className="btn btn-small" disabled={!data?.hasMore} onClick={() => go(page + 1)}>Next ▸</button>
          </div>
        }
      >
        <div className="lib-actions">
          <button className="btn btn-small" disabled={items.length === 0} onClick={() => setSelected(new Set(selected.size === items.length ? [] : items.map((i) => i.backupId)))}>
            {selected.size > 0 && selected.size === items.length ? 'Clear selection' : 'Select page'}
          </button>
          {ids.length > 0 && !trash && (
            <>
              {owners.length === 1 ? (
                <select aria-label="Add to album" value="" disabled={!!busy} onChange={(e) => {
                  const target = albums.data?.find((a) => a.id === e.target.value)
                  if (target) void addToAlbum(target, ids)
                  else {
                    setName('')
                    setNaming('create')
                  }
                }}>
                  <option value="" disabled>Add to album…</option>
                  {albums.data?.filter((a) => a.deviceId === owners[0]).map((a) => <option key={a.id} value={a.id}>{a.name}</option>)}
                  <option value="new">+ New album</option>
                </select>
              ) : (
                <span className="muted small">Albums hold files from one phone</span>
              )}
              {album && <button className="btn btn-small" disabled={!!busy} onClick={() => removeFromAlbum(ids)}>Remove from album</button>}
              <button className="btn btn-small" disabled={!!busy} onClick={() => exportFiles(ids)}>{busy === 'export' ? 'Copying…' : 'Copy to folder'}</button>
              <button className="btn btn-small" disabled={!!busy} onClick={() => act(view === 'favorites' ? 'Unfavorite' : 'Favorite', ids)}>
                {view === 'favorites' ? 'Remove favorite' : 'Favorite'}
              </button>
              <button className="btn btn-small btn-danger" disabled={!!busy} onClick={() => moveToTrash(ids)}>Move to trash</button>
            </>
          )}
          {ids.length > 0 && trash && <button className="btn btn-small" disabled={!!busy} onClick={() => restore(ids)}>Restore</button>}
          {chosenAlbum && ids.length === 0 && !naming && (
            <>
              <button className="btn btn-small" disabled={!!busy} onClick={() => { setName(chosenAlbum.name); setNaming('rename') }}>Rename album</button>
              <button className="btn btn-small" disabled={!!busy} onClick={deleteAlbum} title="The files stay in the library">Delete album</button>
            </>
          )}
          {naming && (
            <form className="name-form" onSubmit={(e) => { e.preventDefault(); void saveName() }}>
              <input autoFocus aria-label="Album name" placeholder="Album name" maxLength={100} value={name} onChange={(e) => setName(e.target.value)} />
              <button className="btn btn-small btn-primary" disabled={!!busy || !name.trim()}>{naming === 'rename' ? 'Rename' : 'Create'}</button>
              <button type="button" className="btn btn-small" onClick={() => setNaming(undefined)}>Cancel</button>
            </form>
          )}
          {trash && items.length > 0 && !confirming && (
            <button className="btn btn-small btn-danger" disabled={!!busy} onClick={() => setConfirming(true)}>
              {ids.length > 0 ? 'Delete for good' : 'Empty trash'}
            </button>
          )}
          {trash && confirming && (
            <>
              <span className="tone-danger-text">
                {ids.length > 0 ? `Delete ${count(ids.length)} for good?` : 'Delete everything in the trash for good, from all phones?'} This can't be undone.
              </span>
              <button className="btn btn-small btn-danger" disabled={!!busy} onClick={() => purge(ids.length > 0 ? ids : null)}>
                {busy === 'purge' ? 'Deleting…' : 'Delete for good'}
              </button>
              <button className="btn btn-small" disabled={!!busy} onClick={() => setConfirming(false)}>Keep</button>
            </>
          )}
        </div>

        {data && items.length === 0 && <p className="empty">{trash ? 'The trash is empty.' : view === 'memories' ? 'No photos from this day in earlier years.' : 'No files here.'}</p>}
        <div className={`lib-grid ${byDay ? 'photos' : ''} ${ids.length > 0 ? 'selecting' : ''}`}>
          {groupByDay(items, byDay).map((group) => (
          <section key={group.title ?? 'all'} className="lib-group" style={{ '--n': group.items.length } as CSSProperties}>
          {group.title && <h3 className="lib-day">{group.title}</h3>}
          {group.items.map((item) => (
            <div key={item.backupId} className={`tile ${selected.has(item.backupId) ? 'selected' : ''}`}>
              <button className="tile-open" onClick={() => setOpen(item.backupId)} aria-label={`View ${item.name}`}>
                <Thumb fileId={item.fileId} fallback={badges[item.category]} />
                {item.category === 'Video' && <span className="tile-play" aria-hidden>▶</span>}
                {item.isFavorite && <span className="tile-fav" title="Favorite">♥</span>}
                <span className="tile-name" title={item.name}>{item.name}</span>
                <span className="tile-info mono">
                  {formatBytes(item.sizeBytes)}{trash && item.deletedAt && ` · ${daysLeft(item.deletedAt)}`}
                </span>
              </button>
              <input type="checkbox" checked={selected.has(item.backupId)} onChange={(e) => toggle(item.backupId, (e.nativeEvent as MouseEvent).shiftKey)} aria-label={`Select ${item.name}`} />
            </div>
          ))}
          </section>
          ))}
        </div>
      </Panel>

      {openIndex >= 0 && (
        <Viewer
          item={items[openIndex]}
          busy={!!busy}
          onClose={() => setOpen(undefined)}
          onPrevious={openIndex > 0 ? () => setOpen(items[openIndex - 1].backupId) : undefined}
          onNext={openIndex < items.length - 1 ? () => setOpen(items[openIndex + 1].backupId) : undefined}
        >
          {trash ? (
            <button className="btn" disabled={!!busy} onClick={() => restore([items[openIndex].backupId])}>Restore</button>
          ) : (
            <>
              <button className="btn btn-primary" disabled={!!busy} onClick={() => openFile(items[openIndex])}>{items[openIndex].category === 'Video' ? 'Play' : 'Open'}</button>
              <button className="btn" disabled={!!busy} onClick={() => showInFolder(items[openIndex])}>Show in folder</button>
              <button className="btn" disabled={!!busy} onClick={() => exportFiles([items[openIndex].backupId])}>Copy to folder</button>
              <button className="btn" disabled={!!busy} onClick={() => act(items[openIndex].isFavorite ? 'Unfavorite' : 'Favorite', [items[openIndex].backupId])}>
                {items[openIndex].isFavorite ? '♥ Favorite' : '♡ Favorite'}
              </button>
              <button className="btn btn-danger" disabled={!!busy} onClick={() => moveToTrash([items[openIndex].backupId])}>Move to trash</button>
            </>
          )}
          {notice?.tone === 'danger' && <span className="tone-danger-text">{notice.text}</span>}
        </Viewer>
      )}
    </div>
  )
}

function Viewer({ item, busy, onClose, onPrevious, onNext, children }: {
  item: BackupItem
  busy: boolean
  onClose: () => void
  onPrevious?: () => void
  onNext?: () => void
  children: ReactNode
}) {
  const box = useRef<HTMLDivElement>(null)
  useEffect(() => box.current?.focus(), [])
  // Outside the page, whose entrance animation would otherwise confine it.
  return createPortal(
    <div
      ref={box}
      className="viewer"
      role="dialog"
      aria-modal="true"
      aria-label={item.name}
      tabIndex={-1}
      onKeyDown={(e) => {
        if (e.key === 'Escape') onClose()
        if (e.key === 'ArrowLeft') onPrevious?.()
        if (e.key === 'ArrowRight') onNext?.()
      }}
    >
      <header className="viewer-bar">
        <div className="viewer-title">
          <strong>{item.name}</strong>
          <span className="mono muted">{formatBytes(item.sizeBytes)} · {formatDate(item.originalCreatedAt ?? item.uploadedAt)} · {item.deviceName}</span>
        </div>
        <button className="btn" onClick={onClose}>Close</button>
      </header>
      <div className="viewer-stage">
        <button className="btn viewer-step" disabled={!onPrevious} onClick={onPrevious} aria-label="Previous file">◂</button>
        <Thumb fileId={item.fileId} size="Preview" fallback="No preview. Use Open or Show in folder." />
        <button className="btn viewer-step" disabled={!onNext} onClick={onNext} aria-label="Next file">▸</button>
      </div>
      <footer className="viewer-bar viewer-actions" aria-busy={busy}>{children}</footer>
    </div>,
    document.body,
  )
}
