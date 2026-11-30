import type { ServerState } from '../types'
import { arcPath, tickLines } from './geometry'

const C = 200

const stateTone: Record<ServerState, string> = {
  Running: 'success',
  Starting: 'warn',
  Stopping: 'warn',
  Stopped: 'idle',
  Error: 'danger',
}

const stateCaption: Record<ServerState, string> = {
  Running: 'Accepting devices',
  Starting: 'Bringing link online',
  Stopping: 'Shutting down link',
  Stopped: 'Phones cannot connect',
  Error: 'Needs attention',
}

/**
 * Central status core: concentric rings that rotate while the server is alive and freeze when it is not.
 * The state word in the middle never moves, so status is readable at a glance (NFR-USA-001).
 */
export function ServerCore({ state, port }: { state?: ServerState; port?: number }) {
  const s = state ?? 'Starting'
  const tone = stateTone[s]
  const alive = s === 'Running' || s === 'Starting'
  const outerTicks = tickLines(C, C, 120, 0, 360, (i) => (i % 10 === 0 ? 172 : 180), 188)
  const innerTicks = tickLines(C, C, 60, 0, 360, (i) => (i % 5 === 0 ? 124 : 128), 132)

  return (
    <div className={`core core-${tone} ${alive ? '' : 'core-frozen'}`} role="img" aria-label={`Server ${s}. ${stateCaption[s]}.`}>
      <svg viewBox="0 0 400 400" aria-hidden>
        <defs>
          <radialGradient id="core-halo">
            <stop offset="0%" style={{ stopColor: 'var(--core-color)', stopOpacity: 0.28 }} />
            <stop offset="55%" style={{ stopColor: 'var(--core-color)', stopOpacity: 0.06 }} />
            <stop offset="100%" style={{ stopColor: 'var(--core-color)', stopOpacity: 0 }} />
          </radialGradient>
        </defs>

        <circle className="core-halo" cx={C} cy={C} r={112} fill="url(#core-halo)" />

        <g className="spin spin-slow">
          {outerTicks.map((t) => (
            <line key={t.i} x1={t.x1} y1={t.y1} x2={t.x2} y2={t.y2} className={t.i % 10 === 0 ? 'tick major' : 'tick'} />
          ))}
        </g>

        <g className="spin spin-rev">
          <path d={arcPath(C, C, 160, 10, 100)} className="ring ring-strong" />
          <path d={arcPath(C, C, 160, 130, 170)} className="ring" />
          <path d={arcPath(C, C, 160, 200, 300)} className="ring ring-strong" />
          <path d={arcPath(C, C, 160, 320, 345)} className="ring" />
        </g>

        <circle cx={C} cy={C} r={146} className="ring ring-faint" />

        <g className="spin spin-mid">
          {innerTicks.map((t) => (
            <line key={t.i} x1={t.x1} y1={t.y1} x2={t.x2} y2={t.y2} className="tick fine" />
          ))}
          <path d={arcPath(C, C, 140, 0, 60)} className="ring ring-accent" />
          <path d={arcPath(C, C, 140, 180, 240)} className="ring ring-accent" />
        </g>

        <g className="spin spin-fast">
          <circle cx={C} cy={C} r={112} className="ring ring-dashed" />
        </g>

        <circle cx={C} cy={C} r={98} className="ring ring-state" />
      </svg>

      <div className="core-center">
        <div className="core-label">Server core</div>
        <div className="core-state">{s}</div>
        <div className="core-caption">{stateCaption[s]}</div>
        {port != null && <div className="core-port">LINK :{port}</div>}
      </div>
    </div>
  )
}
