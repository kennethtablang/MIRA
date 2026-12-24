import { useCallback, useEffect, useRef, useState, type CSSProperties, type MouseEvent as ReactMouseEvent, type ReactNode } from 'react'
import { createPortal } from 'react-dom'
import { api } from '../api'
import { errorMessage, formatBytes, formatDate, useData } from '../lib'
import type { Album, BackupItem, Device, MatchingFiles, Paged, TimelineMonth } from '../types'
import { Alert, PageHeader } from '../hud/Hud'
import { AlbumGrid } from '../hud/AlbumGrid'
import { ExportStatus } from '../hud/ExportStatus'
import { FileDetails } from '../hud/FileDetails'
import { ImportPanel } from '../hud/ImportPanel'
import { Pager } from '../hud/Pager'
import { Thumb } from '../hud/Thumb'

export type View = 'media' | 'albums' | 'documents' | 'all' | 'favorites' | 'memories' | 'trash'
const views: { id: View; label: string; query: string }[] = [
  { id: 'media', label: 'Photos & videos', query: '&media=true&sort=Taken' },
  { id: 'albums', label: 'Albums', query: '&sort=Taken' },
  { id: 'documents', label: 'Documents', query: '&category=Document' },
  { id: 'all', label: 'All files', query: '' },
  { id: 'favorites', label: 'Favorites', query: '&favorite=true&sort=Taken' },
  { id: 'memories', label: 'On this day', query: '' },
  { id: 'trash', label: 'Trash', query: '&trash=true' },
]
const badges: Record<BackupItem['category'], string> = { Photo: 'IMG', Video: 'VID', Audio: 'AUD', Document: 'DOC', Other: 'BIN' }
const PAGE_SIZE = 60
const TRASH_DAYS = 30
const BATCH = 500 // the most files the server changes in one request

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

const localDay = (date: Date) => `${date.getFullYear()}-${String(date.getMonth() + 1).padStart(2, '0')}-${String(date.getDate()).padStart(2, '0')}`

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
  // The phones of a selection that goes beyond this page.
  const [allOwners, setAllOwners] = useState<string[]>()
  const [dating, setDating] = useState(false)
  const [day, setDay] = useState('')
  const [byMonth, setByMonth] = useState(false)
  const [open, setOpen] = useState(start?.open)
  const [busy, setBusy] = useState<string>()
  const [confirming, setConfirming] = useState<'purge' | 'trash' | 'album'>()
  const [notice, setNotice] = useState<{ tone: 'info' | 'danger'; title: string; text: string }>()
  const [version, setVersion] = useState(0)
  const [importing, setImporting] = useState(false)
  const [naming, setNaming] = useState<'create' | 'rename'>()
  const [name, setName] = useState('')
  const top = useRef<HTMLDivElement>(null)
  const lastToggled = useRef<string>(undefined)
  // Set while the viewer waits for a list: the position to show from it, or -1 for the last.
  const entering = useRef<number>(undefined)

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

  const covers = view === 'albums' && !album // the albums themselves, not their files

  useEffect(() => {
    if (view === 'memories' || covers) return
    let current = true
    api.get<TimelineMonth[]>(`/files/timeline?offsetMinutes=${-new Date().getTimezoneOffset()}${filter}`).then(
      (months) => current && setTimeline(months),
      () => current && setTimeline([]), // the list itself reports the problem
    )
    return () => {
      current = false
    }
  }, [view, covers, filter, version])

  useEffect(() => {
    if (covers) return
    let current = true
    api.get<Paged<BackupItem> | BackupItem[]>(query).then(
      (result) => {
        if (!current) return
        setData(Array.isArray(result) ? { items: result, page: 1, pageSize: Math.max(1, result.length), totalCount: result.length, hasMore: false } : result)
        const found = Array.isArray(result) ? result : result.items
        if (entering.current !== undefined) setOpen((found[entering.current] ?? found.at(-1))?.backupId)
        entering.current = undefined
        setSelected(new Set())
        setAllOwners(undefined)
        setConfirming(undefined)
        setNaming(undefined)
        setDating(false)
      },
      (e) => current && setNotice({ tone: 'danger', title: 'Library unavailable', text: errorMessage(e) }),
    )
    return () => {
      current = false
    }
  }, [covers, query, version])

  const items = data?.items ?? []
  const openIndex = items.findIndex((i) => i.backupId === open)
  const pages = data ? Math.max(1, Math.ceil(data.totalCount / data.pageSize)) : 1
  const trash = view === 'trash'
  const byDay = view === 'media' || view === 'albums' || view === 'favorites' || view === 'memories'
  const chosenAlbum = albums.data?.find((a) => a.id === album)

  function change(apply: () => void) {
    entering.current = undefined
    setConfirming(undefined)
    apply()
    setPage(1)
    setNotice(undefined)
  }

  function go(next: number) {
    setPage(next)
    top.current?.scrollIntoView({ block: 'start' })
  }

  /** Moves the viewer by one file, onto the next page if needed. Not while files are selected: a new page clears that. */
  function step(by: 1 | -1): (() => void) | undefined {
    const next = items[openIndex + by]
    if (next) return () => { setNotice(undefined); setOpen(next.backupId) }
    if (!data || data.page !== page || selected.size > 0 || page + by < 1 || page + by > pages) return undefined
    return () => {
      setNotice(undefined)
      entering.current = by > 0 ? 0 : -1
      go(page + by)
    }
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
    if (next.size === 0) setAllOwners(undefined)
    setConfirming(undefined)
  }

  const shown = useRef(query)
  useEffect(() => {
    shown.current = query
  }, [query])

  /** Every file of this view and its filters, on all pages. */
  const selectAll = () =>
    run('select', async () => {
      const asked = query
      const all = await api.get<MatchingFiles>(`/files/ids?${filter}${periodQuery(period)}`)
      if (shown.current !== asked) return undefined // the page shows something else by now
      setSelected(new Set(all.backupIds))
      setAllOwners(all.deviceIds)
      setConfirming(undefined)
      return undefined
    }, false)

  /** Sends a large selection in parts and adds up what changed. */
  async function inBatches(ids: string[], send: (part: string[]) => Promise<{ changed: number }>): Promise<number> {
    let changed = 0
    for (let i = 0; i < ids.length; i += BATCH) changed += (await send(ids.slice(i, i + BATCH))).changed
    return changed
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
      const changed = await inBatches(ids, (part) => api.post('/files/actions', { backupIds: part, action }))
      // The viewer goes on with the file that takes this one's place.
      if ((action === 'Trash' || action === 'Restore') && open && ids.includes(open)) entering.current = openIndex
      return done?.(changed)
    })
  const moveToTrash = (ids: string[]) =>
    act('Trash', ids, (n) => `${count(n)} moved to the trash. MIRA deletes them for good after ${TRASH_DAYS} days, but asks you first when a phone has 20 or more in the trash. Copies on the phone are not touched.`)
  const restore = (ids: string[]) => act('Restore', ids, (n) => `${count(n)} restored.`)
  const exportFiles = (ids: string[]) =>
    run('export', async () => {
      await api.post('/files/export', { backupIds: ids, byMonth: byMonth && ids.length > 1 }) // ExportStatus shows the rest
      return undefined
    }, false)
  const purge = (ids: string[] | null) =>
    run('purge', async () => {
      const empty = (part: string[] | null) => api.post<{ changed: number }>('/files/trash/empty', { backupIds: part })
      const changed = ids ? await inBatches(ids, empty) : (await empty(null)).changed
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

  const changeDate = (ids: string[], date: string | null) =>
    run('date', async () => {
      const changed = await inBatches(ids, (part) => api.post('/files/date', { backupIds: part, date }))
      setDating(false)
      if (changed > 0) return `The date of ${count(changed)} was changed. The files themselves stay as they are.`
      return date ? 'They already have this date.' : 'They already have their original date.'
    })

  const addToAlbum = (target: { id: string; name: string }, ids: string[]) =>
    run('album', async () => {
      const changed = await inBatches(ids, (part) => api.post(`/albums/${target.id}/items`, { backupIds: part }))
      setSelected(new Set())
      setAllOwners(undefined)
      return changed === 0 ? `Already in ${target.name}.` : `${count(changed)} added to ${target.name}.`
    }, false).then(() => albums.refresh())
  const removeFromAlbum = (ids: string[]) =>
    run('album', async () => {
      const changed = await inBatches(ids, (part) => api.post(`/albums/${album}/items`, { backupIds: part, remove: true }))
      return `${count(changed)} removed from the album. They are still in the library.`
    })
  const deleteAlbum = () =>
    run('album', async () => {
      await api.del(`/albums/${album}`)
      setAlbum('')
      setConfirming(undefined)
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
  const owners = allOwners ?? [...new Set(items.filter((i) => selected.has(i.backupId)).map((i) => i.deviceId))]

  return (
    <div ref={top}>
      <PageHeader title="Library" actions={!importing && <button className="btn btn-primary" onClick={() => setImporting(true)}>Add files from this PC</button>} />

      {importing && <ImportPanel devices={devices.data ?? []} onChanged={imported} onClose={() => setImporting(false)} />}

        <div className="tabs" role="group" aria-label="Show">
          {views.map((v) => (
            <button key={v.id} className="tab" aria-pressed={view === v.id} onClick={() => change(() => { setView(v.id); setAlbum(''); setPeriod(''); setSelected(new Set()); setData(undefined); setVersion((n) => n + 1); if (v.id === 'albums') void albums.refresh() })}>
              {v.label}
            </button>
          ))}
        </div>
      {view !== 'memories' && !covers && <div className="lib-bar">
        <input type="search" aria-label="Search file names" placeholder="Search file names" value={text} onChange={(e) => setText(e.target.value)} />
        {!album && (devices.data?.length ?? 0) > 1 && <select aria-label="Phone" value={device} onChange={(e) => change(() => { setDevice(e.target.value); setAlbum(''); setPeriod('') })}>
          <option value="">All phones</option>
          {devices.data?.map((d) => <option key={d.id} value={d.id}>{d.name}</option>)}
        </select>}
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
      </div>}

      <ExportStatus />
      {notice && <Alert tone={notice.tone} title={notice.title} action={<button className="btn" onClick={() => setNotice(undefined)}>Dismiss</button>}>{notice.text}</Alert>}

      {covers ? (
        <AlbumGrid albums={albums.data} showPhone={(devices.data?.length ?? 0) > 1} onOpen={(a) => change(() => { setData(undefined); setText(''); setSearch(''); setDevice(''); setAlbum(a.id) })} />
      ) : <>
        {chosenAlbum && (
          <div className="album-head">
            <button className="btn btn-small" onClick={() => change(() => { setAlbum(''); setPeriod(''); setSelected(new Set()); void albums.refresh() })}>◂ All albums</button>
            <h2>{chosenAlbum.name}</h2>
          </div>
        )}
        <div className={`sticky-bar ${ids.length > 0 ? 'active' : ''}`}>
          <span className="bar-title" aria-live="polite">{ids.length > 0 ? `${ids.length.toLocaleString()} selected` : data ? count(data.totalCount) : 'Loading…'}</span>
          <button className="btn btn-small" disabled={items.length === 0} onClick={() => {
            setSelected(new Set(selected.size >= items.length ? [] : items.map((i) => i.backupId)))
            setAllOwners(undefined)
            setConfirming(undefined)
          }}>
            {selected.size > 0 && selected.size >= items.length ? 'Clear selection' : 'Select page'}
          </button>
          {data && data.totalCount > items.length && selected.size < data.totalCount && (
            <button className="btn btn-small" disabled={!!busy} onClick={selectAll}>Select all {data.totalCount.toLocaleString()}</button>
          )}
          {ids.length > 0 && !trash && (
            <>
              {owners.length === 1 ? (
                <select aria-label="Add to album" value="" disabled={!!busy} onChange={(e) => {
                  const target = albums.data?.find((a) => a.id === e.target.value)
                  if (target) void addToAlbum(target, ids)
                  else {
                    setName('')
                    setDating(false)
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
              <button className="btn btn-small" disabled={!!busy} onClick={() => exportFiles(ids)}>{busy === 'export' ? 'Choosing…' : 'Copy to folder'}</button>
              {ids.length > 1 && (
                <label className="check" title="Such as 2015\\2015-03, by the date a photo was taken">
                  <input type="checkbox" checked={byMonth} onChange={(e) => setByMonth(e.target.checked)} />
                  In folders by month
                </label>
              )}
              <button className="btn btn-small" disabled={!!busy} onClick={() => act(view === 'favorites' ? 'Unfavorite' : 'Favorite', ids)}>
                {view === 'favorites' ? 'Remove favorite' : 'Favorite'}
              </button>
              {!dating && <button className="btn btn-small" disabled={!!busy} onClick={() => { setDay(''); setNaming(undefined); setDating(true) }}>Change date</button>}
              <button className="btn btn-small btn-danger" disabled={!!busy} onClick={() => (ids.length > PAGE_SIZE ? setConfirming('trash') : void moveToTrash(ids))}>Move to trash</button>
            </>
          )}
          {ids.length > 0 && trash && <button className="btn btn-small" disabled={!!busy} onClick={() => restore(ids)}>Restore</button>}
          {chosenAlbum && ids.length === 0 && !naming && confirming !== 'album' && (
            <>
              <button className="btn btn-small" disabled={!!busy} onClick={() => { setName(chosenAlbum.name); setNaming('rename') }}>Rename album</button>
              <button className="btn btn-small" disabled={!!busy} onClick={() => setConfirming('album')} title="The files stay in the library">Delete album</button>
            </>
          )}
          {naming && (
            <form className="name-form" onSubmit={(e) => { e.preventDefault(); void saveName() }}>
              <input autoFocus aria-label="Album name" placeholder="Album name" maxLength={100} value={name} onChange={(e) => setName(e.target.value)} />
              <button className="btn btn-small btn-primary" disabled={!!busy || !name.trim()}>{naming === 'rename' ? 'Rename' : 'Create'}</button>
              <button type="button" className="btn btn-small" onClick={() => setNaming(undefined)}>Cancel</button>
            </form>
          )}
          {dating && ids.length > 0 && (
            <form className="name-form" onSubmit={(e) => { e.preventDefault(); void changeDate(ids, day) }}>
              <input type="date" autoFocus aria-label="Date taken" min="1826-01-01" max={localDay(new Date())} value={day} onChange={(e) => setDay(e.target.value)} />
              <button className="btn btn-small btn-primary" disabled={!!busy || !day}>{busy === 'date' ? 'Changing…' : `Set for ${count(ids.length)}`}</button>
              <button type="button" className="btn btn-small" disabled={!!busy} title="The date in the photo itself, otherwise the one it was backed up with" onClick={() => changeDate(ids, null)}>Original date</button>
              <button type="button" className="btn btn-small" onClick={() => setDating(false)}>Cancel</button>
            </form>
          )}
          {trash && items.length > 0 && !confirming && (
            <button className="btn btn-small btn-danger" disabled={!!busy} onClick={() => setConfirming('purge')}>
              {ids.length > 0 ? 'Delete for good' : 'Empty trash'}
            </button>
          )}
          {trash && confirming === 'purge' && (
            <>
              <span className="tone-danger-text">
                {ids.length > 0 ? `Delete ${count(ids.length)} for good?` : 'Delete everything in the trash for good, from all phones?'} This can't be undone.
              </span>
              <button className="btn btn-small btn-danger" disabled={!!busy} onClick={() => purge(ids.length > 0 ? ids : null)}>
                {busy === 'purge' ? 'Deleting…' : 'Delete for good'}
              </button>
              <button className="btn btn-small" disabled={!!busy} onClick={() => setConfirming(undefined)}>Keep</button>
            </>
          )}
          {chosenAlbum && ids.length === 0 && confirming === 'album' && (
            <>
              <span className="tone-danger-text">Delete this album? Its files stay in the library.</span>
              <button className="btn btn-small btn-danger" disabled={!!busy} onClick={deleteAlbum}>Delete the album</button>
              <button className="btn btn-small" disabled={!!busy} onClick={() => setConfirming(undefined)}>Keep</button>
            </>
          )}
          {!trash && confirming === 'trash' && (
            <>
              <span className="tone-danger-text">Move {count(ids.length)} to the trash? You can restore them there.</span>
              <button className="btn btn-small btn-danger" disabled={!!busy} onClick={() => moveToTrash(ids)}>Move them</button>
              <button className="btn btn-small" disabled={!!busy} onClick={() => setConfirming(undefined)}>Keep</button>
            </>
          )}
          <span className="bar-space" />
          {ids.length === 0 && <Pager page={page} pages={pages} onGo={go} />}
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
        <div className="bottom-pager"><Pager page={page} pages={pages} onGo={go} /></div>
      </>}

      {openIndex >= 0 && (
        <Viewer
          item={items[openIndex]}
          busy={!!busy}
          onClose={() => setOpen(undefined)}
          position={`${((data!.page - 1) * data!.pageSize + openIndex + 1).toLocaleString()} of ${data!.totalCount.toLocaleString()}`}
          onPrevious={step(-1)}
          onNext={step(1)}
          onKey={(key) => {
            const item = items[openIndex]
            if (busy || trash) return
            if (key === 'Delete') void moveToTrash([item.backupId])
            if (key === 'f') void act(item.isFavorite ? 'Unfavorite' : 'Favorite', [item.backupId])
          }}
        >
          {trash ? (
            <button className="btn" disabled={!!busy} onClick={() => restore([items[openIndex].backupId])}>Restore</button>
          ) : (
            <>
              <button className="btn btn-primary" disabled={!!busy} onClick={() => openFile(items[openIndex])}>{items[openIndex].category === 'Video' ? 'Play' : 'Open'}</button>
              <button className="btn" disabled={!!busy} onClick={() => showInFolder(items[openIndex])}>Show in folder</button>
              <button className="btn" disabled={!!busy} onClick={() => exportFiles([items[openIndex].backupId])}>Copy to folder</button>
              <button className="btn" disabled={!!busy} title="Favorite (F)" onClick={() => act(items[openIndex].isFavorite ? 'Unfavorite' : 'Favorite', [items[openIndex].backupId])}>
                {items[openIndex].isFavorite ? '♥ Favorite' : '♡ Favorite'}
              </button>
              <button className="btn btn-danger" disabled={!!busy} title="Move to trash (Delete)" onClick={() => moveToTrash([items[openIndex].backupId])}>Move to trash</button>
            </>
          )}
          {notice && <span role="status" className={notice.tone === 'danger' ? 'tone-danger-text' : 'muted'}>{notice.tone === 'danger' ? notice.text : notice.text.split('. ')[0]}</span>}
        </Viewer>
      )}
    </div>
  )
}

function Viewer({ item, position, busy, onClose, onPrevious, onNext, onKey, children }: {
  item: BackupItem
  position: string
  busy: boolean
  onClose: () => void
  onPrevious?: () => void
  onNext?: () => void
  onKey: (key: string) => void
  children: ReactNode
}) {
  const [details, setDetails] = useState(false)
  const box = useRef<HTMLDivElement>(null)
  const [zoom, setZoom] = useState<{ id: string; x: number; y: number }>()
  const zoomed = zoom?.id === item.backupId ? zoom : undefined
  const photo = item.category === 'Photo'
  const toggleZoom = () => setZoom(zoomed ? undefined : { id: item.backupId, x: 50, y: 50 })
  useEffect(() => box.current?.focus(), [])

  // On the window, because the focus is lost when the button that has it is disabled.
  useEffect(() => {
    function press(e: KeyboardEvent) {
      if (e.ctrlKey || e.altKey || e.metaKey) return
      if (e.key === 'ArrowLeft') onPrevious?.()
      else if (e.key === 'ArrowRight') onNext?.()
      else if (e.repeat) return // holding a key must not trash one file after another
      else if (e.key === 'Escape') onClose()
      else if (e.key.toLowerCase() === 'i') setDetails((on) => !on)
      else if (e.key.toLowerCase() === 'z' && photo) toggleZoom()
      else onKey(e.key.length === 1 ? e.key.toLowerCase() : e.key)
    }
    window.addEventListener('keydown', press)
    return () => window.removeEventListener('keydown', press)
  })

  /** The point under the mouse stays under it, so moving the mouse moves around the photo. */
  function zoomTo(e: ReactMouseEvent<HTMLDivElement>) {
    const area = e.currentTarget.getBoundingClientRect()
    setZoom({ id: item.backupId, x: ((e.clientX - area.left) / area.width) * 100, y: ((e.clientY - area.top) / area.height) * 100 })
  }

  // Outside the page, whose entrance animation would otherwise confine it.
  return createPortal(
    <div
      ref={box}
      className="viewer"
      role="dialog"
      aria-modal="true"
      aria-label={item.name}
      tabIndex={-1}
    >
      <header className="viewer-bar">
        <div className="viewer-title">
          <strong>{item.name}</strong>
          <span className="mono muted">{position} · {formatBytes(item.sizeBytes)} · {formatDate(item.originalCreatedAt ?? item.uploadedAt)} · {item.deviceName}</span>
        </div>
        <div className="actions">
          <button className="btn" aria-pressed={details} title="Details (I)" onClick={() => setDetails(!details)}>Details</button>
          {photo && <button className="btn" aria-pressed={!!zoomed} title="Zoom (Z)" onClick={toggleZoom}>{zoomed ? 'Fit' : 'Zoom'}</button>}
          <button className="btn" title="Close (Esc)" onClick={onClose}>Close</button>
        </div>
      </header>
      <div className={`viewer-stage ${details ? 'with-details' : ''}`}>
        <button className="btn viewer-step" disabled={!onPrevious} onClick={onPrevious} aria-label="Previous file">◂</button>
        <div
          className={`viewer-photo ${photo ? (zoomed ? 'zoomed' : 'can-zoom') : ''}`}
          style={zoomed && { '--x': `${zoomed.x}%`, '--y': `${zoomed.y}%` } as CSSProperties}
          onClick={photo ? (e) => (zoomed ? setZoom(undefined) : zoomTo(e)) : undefined}
          onMouseMove={zoomed ? zoomTo : undefined}
        >
          <Thumb fileId={item.fileId} size="Preview" fallback="No preview. Use Open or Show in folder." />
        </div>
        <button className="btn viewer-step" disabled={!onNext} onClick={onNext} aria-label="Next file">▸</button>
        {details && <FileDetails backupId={item.backupId} />}
      </div>
      <footer className="viewer-bar viewer-actions" aria-busy={busy}>{children}</footer>
    </div>,
    document.body,
  )
}
