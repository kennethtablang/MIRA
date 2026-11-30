import type { CSSProperties, ReactNode } from 'react'
import { useCountUp, useTypedText } from './motion'

export type Tone = 'default' | 'success' | 'warn' | 'danger'

/** Chamfered glass panel with a 1px outline, corner brackets and a hover glow. */
export function Panel({
  title,
  tag,
  tone = 'default',
  pulse = false,
  className = '',
  actions,
  children,
  style,
}: {
  title?: string
  tag?: string
  tone?: Tone
  pulse?: boolean
  className?: string
  actions?: ReactNode
  children: ReactNode
  style?: CSSProperties
}) {
  return (
    <section className={`panel tone-${tone} ${pulse ? 'pulse' : ''} ${className}`} style={style}>
      <span className="br br-tr" aria-hidden />
      <span className="br br-bl" aria-hidden />
      {(title || tag || actions) && (
        <header className="panel-head">
          <div className="panel-heading">
            {title && <h2 className="panel-title">{title}</h2>}
            {tag && <span className="panel-tag">{tag}</span>}
          </div>
          {actions && <div className="panel-actions">{actions}</div>}
        </header>
      )}
      {children}
    </section>
  )
}

/** Plain-language alert with a pulsing border. Text is always fully readable; only the frame animates. */
export function Alert({ tone, title, children, action }: { tone: 'warn' | 'danger' | 'info'; title: string; children?: ReactNode; action?: ReactNode }) {
  return (
    <div className={`alert alert-${tone}`} role={tone === 'info' ? 'status' : 'alert'}>
      <span className="alert-glyph" aria-hidden>{tone === 'info' ? '◆' : '▲'}</span>
      <div className="alert-body">
        <div className="alert-title">{title}</div>
        {children && <div className="alert-text">{children}</div>}
      </div>
      {action && <div className="alert-action">{action}</div>}
    </div>
  )
}

export function PageHeader({ index, title, subtitle }: { index: string; title: string; subtitle?: string }) {
  const typed = useTypedText(title, 28)
  return (
    <header className="page-head">
      <div className="page-head-row">
        <span className="page-index">{index}</span>
        <h1 aria-label={title}>
          <span aria-hidden>{typed}</span>
          <span className="caret" aria-hidden />
        </h1>
        <span className="page-rule" aria-hidden />
      </div>
      {subtitle && <p className="page-sub">{subtitle}</p>}
    </header>
  )
}

/** A number that counts up when it changes. */
export function CountUp({ value, format = (n) => Math.round(n).toLocaleString() }: { value: number; format?: (n: number) => string }) {
  const animated = useCountUp(value)
  return <span aria-label={format(value)}>{format(animated)}</span>
}

/** Labelled telemetry value. */
export function Readout({ label, children, sub, tone = 'default' }: { label: string; children: ReactNode; sub?: ReactNode; tone?: Tone }) {
  return (
    <div className={`readout tone-${tone}`}>
      <div className="readout-label">{label}</div>
      <div className="readout-value">{children}</div>
      {sub && <div className="readout-sub">{sub}</div>}
    </div>
  )
}

/** Segmented bar; `active` adds a moving sheen to signal ongoing activity. */
export function Meter({ percent, tone = 'default', active = false, label }: { percent: number; tone?: Tone; active?: boolean; label: string }) {
  const p = Math.max(0, Math.min(100, percent))
  return (
    <div className={`meter tone-${tone} ${active ? 'active' : ''}`} role="meter" aria-label={label} aria-valuenow={Math.round(p)} aria-valuemin={0} aria-valuemax={100}>
      <span className="meter-fill" style={{ transform: `scaleX(${p / 100})` }} />
    </div>
  )
}

export function StatusTag({ tone, children }: { tone: Tone; children: ReactNode }) {
  return <span className={`tag tone-${tone}`}>{children}</span>
}
