import type { ReactNode } from 'react'
import { bytes, pct } from '../lib/format'

export interface BarItem {
  key: string | number
  label: ReactNode
  value: number
  color?: string
  hint?: string
  onClick?: () => void
}

/** Labeled horizontal bars: label + value as text (never color alone), thin bar for magnitude. */
export function BarList({ items, total, format = bytes, empty }: { items: BarItem[]; total?: number; format?: (n: number) => string; empty?: ReactNode }) {
  const max = Math.max(1, ...items.map((i) => i.value))
  if (items.length === 0) return <div className="py-6 text-center text-sm muted">{empty ?? 'No data yet.'}</div>
  return (
    <ul className="space-y-1.5">
      {items.map((i) => (
        <li key={i.key}>
          <button
            type="button"
            onClick={i.onClick}
            disabled={!i.onClick}
            title={i.hint}
            className="group w-full rounded-md px-1.5 py-1 text-left enabled:hover:bg-accent-faint"
          >
            <div className="flex items-baseline gap-2 text-sm">
              {i.color && <span className="h-2.5 w-2.5 shrink-0 self-center rounded-sm" style={{ background: i.color }} />}
              <span className="min-w-0 flex-1 truncate">{i.label}</span>
              <span className="shrink-0 font-semibold tabular">{format(i.value)}</span>
              {total ? <span className="w-12 shrink-0 text-right text-xs muted tabular">{pct(i.value, total)}</span> : null}
            </div>
            <div className="mt-1 h-1.5 overflow-hidden rounded-full bg-surface-2">
              <div className="h-full rounded-r-[4px]" style={{ width: `${Math.max(0.8, (i.value / max) * 100)}%`, background: i.color ?? 'var(--accent)' }} />
            </div>
          </button>
        </li>
      ))}
    </ul>
  )
}
