import { useEffect, useState, type MouseEvent } from 'react'
import { FULL_NAME } from '../lib'
import type { Tone } from './Hud'

interface WebViewBridge {
  postMessage(message: unknown): void
  addEventListener(type: 'message', listener: (e: MessageEvent) => void): void
  removeEventListener(type: 'message', listener: (e: MessageEvent) => void): void
}

declare global {
  interface Window {
    chrome?: { webview?: WebViewBridge }
  }
}

const bridge = window.chrome?.webview

function sendWindow(action: 'drag' | 'minimize' | 'toggleMaximize' | 'close' | 'sync') {
  bridge?.postMessage({ type: 'window', action })
}

export interface NavItem<T extends string> {
  id: T
  label: string
}

export interface StatusChip {
  label: string
  value: string
  tone: Tone | 'idle'
}

function Clock() {
  const [now, setNow] = useState(() => new Date())
  useEffect(() => {
    const id = window.setInterval(() => setNow(new Date()), 1000)
    return () => window.clearInterval(id)
  }, [])
  return (
    <time className="nb-clock" dateTime={now.toISOString()}>
      {now.toLocaleTimeString([], { hour12: false })}
    </time>
  )
}

/**
 * Combined window title bar + main navigation (the native Windows title bar is removed).
 * Empty areas drag the window (CSS app-region, with a postMessage fallback); double-click maximizes.
 */
export function NavBar<T extends string>({
  items,
  current,
  onSelect,
  status,
}: {
  items: readonly NavItem<T>[]
  current: T
  onSelect: (id: T) => void
  status: StatusChip[]
}) {
  const [win, setWin] = useState({ maximized: false, active: true })

  useEffect(() => {
    if (!bridge) return
    const onMessage = (e: MessageEvent) => {
      const d = e.data as { type?: string; maximized?: boolean; active?: boolean }
      if (d?.type === 'window') setWin({ maximized: !!d.maximized, active: d.active !== false })
    }
    bridge.addEventListener('message', onMessage)
    sendWindow('sync')
    return () => bridge.removeEventListener('message', onMessage)
  }, [])

  // Fallback for runtimes without native drag regions: these events only reach the page when
  // `app-region: drag` is not handled natively.
  function onBarMouseDown(e: MouseEvent<HTMLElement>) {
    if (e.button !== 0 || (e.target as HTMLElement).closest('button, a, input, [data-no-drag]')) return
    e.preventDefault()
    sendWindow(e.detail >= 2 ? 'toggleMaximize' : 'drag')
  }

  return (
    <header className={`navbar ${win.active ? '' : 'inactive'}`} onMouseDown={onBarMouseDown}>
      <div className="nb-brand" title={`MIRA: ${FULL_NAME}`}>
        <svg className="brand-mark" viewBox="0 0 100 100" aria-hidden>
          <ellipse cx="50" cy="50" rx="42" ry="15" transform="rotate(-20 50 50)" className="brand-orbit" />
          <path d="M50 16 L56.5 43.5 L84 50 L56.5 56.5 L50 84 L43.5 56.5 L16 50 L43.5 43.5 Z" className="brand-star" />
          <circle cx="89.5" cy="35.6" r="6.5" className="brand-star" />
        </svg>
        <span className="brand-name">MIRA</span>
        <span className="brand-full">Memory Intelligence<br />and Retrieval Assistant</span>
      </div>

      <nav className="nb-tabs" aria-label="Main">
        {items.map((item, i) => (
          <button
            key={item.id}
            className={`nb-tab ${current === item.id ? 'active' : ''}`}
            onClick={() => onSelect(item.id)}
            aria-current={current === item.id ? 'page' : undefined}
          >
            <span className="nb-index">{String(i + 1).padStart(2, '0')}</span>
            {item.label}
          </button>
        ))}
      </nav>

      <div className="nb-spacer" aria-hidden />

      <div className="nb-status" aria-label="System status">
        {status.map((s) => (
          <span key={s.label} className={`nb-chip tone-${s.tone}`} title={`${s.label}: ${s.value}`}>
            <span className="status-dot" aria-hidden />
            <span className="nb-chip-label">{s.label}</span>
            <span className="nb-chip-value">{s.value}</span>
          </span>
        ))}
        <Clock />
      </div>

      {bridge && (
        <div className="nb-window" role="group" aria-label="Window">
          <button className="win-btn" onClick={() => sendWindow('minimize')} aria-label="Minimize" title="Minimize">
            <svg viewBox="0 0 10 10" aria-hidden><line x1="0" y1="5.5" x2="10" y2="5.5" /></svg>
          </button>
          <button
            className="win-btn"
            onClick={() => sendWindow('toggleMaximize')}
            aria-label={win.maximized ? 'Restore' : 'Maximize'}
            title={win.maximized ? 'Restore' : 'Maximize'}
          >
            {win.maximized ? (
              <svg viewBox="0 0 10 10" aria-hidden><rect x="0.5" y="2.5" width="7" height="7" /><polyline points="2.5,2.5 2.5,0.5 9.5,0.5 9.5,7.5 7.5,7.5" /></svg>
            ) : (
              <svg viewBox="0 0 10 10" aria-hidden><rect x="0.5" y="0.5" width="9" height="9" /></svg>
            )}
          </button>
          <button className="win-btn win-close" onClick={() => sendWindow('close')} aria-label="Close window" title="Close">
            <svg viewBox="0 0 10 10" aria-hidden><line x1="0.5" y1="0.5" x2="9.5" y2="9.5" /><line x1="9.5" y1="0.5" x2="0.5" y2="9.5" /></svg>
          </button>
        </div>
      )}
    </header>
  )
}
