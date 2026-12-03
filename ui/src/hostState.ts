/**
 * Tracks whether the dashboard is actually on screen. The desktop host posts
 * `{ type: 'window', minimized }` when the window is minimized; `document.hidden` covers the rest.
 * While idle, polling stops and decorative animations are paused (`html.host-idle`), so a
 * minimized MIRA costs almost no CPU or GPU.
 */

type Listener = (idle: boolean) => void

const listeners = new Set<Listener>()
let minimized = false
let idle = false

function update() {
  const next = minimized || document.hidden
  if (next === idle) return
  idle = next
  document.documentElement.classList.toggle('host-idle', idle)
  for (const listener of listeners) listener(idle)
}

document.addEventListener('visibilitychange', update)
window.chrome?.webview?.addEventListener('message', (e: MessageEvent) => {
  const d = e.data as { type?: string; minimized?: boolean }
  if (d?.type === 'window' && typeof d.minimized === 'boolean') {
    minimized = d.minimized
    update()
  }
})
update()

export function isHostIdle(): boolean {
  return idle
}

/** Calls `listener` whenever the dashboard becomes idle or visible again. Returns an unsubscribe function. */
export function onHostIdleChange(listener: Listener): () => void {
  listeners.add(listener)
  return () => listeners.delete(listener)
}
