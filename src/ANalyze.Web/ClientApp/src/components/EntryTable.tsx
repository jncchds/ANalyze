import { memo, useCallback, useEffect, useMemo, useRef, type ReactNode } from 'react'
import { useVirtualizer } from '@tanstack/react-virtual'
import clsx from 'clsx'
import type { Annotations, Category, Entry } from '../api/types'
import { useCategoryMap } from '../api/hooks'
import { date, kindIcon } from '../lib/format'
import { bytes, pct } from '../lib/format'
import { AnnotationBadges, CategoryPill, ShareBar } from './ui'

export type SortKey = 'size' | 'name' | 'mtime' | 'files'

/**
 * Virtualized list of files/folders with selection checkboxes. Rows show size share, category,
 * integration badges and dates; a click opens (folder) or previews (file).
 */
export function EntryTable({
  items,
  annotations,
  total,
  selected,
  onToggle,
  onToggleAll,
  onOpen,
  sort,
  asc,
  onSort,
  showPath,
  height = 'calc(100dvh - 22rem)',
  onEnd,
  footer,
}: {
  items: Entry[]
  annotations?: Annotations
  total?: number
  selected?: Set<number>
  onToggle?: (id: number) => void
  onToggleAll?: (all: boolean) => void
  onOpen: (e: Entry) => void
  sort?: SortKey
  asc?: boolean
  onSort?: (s: SortKey) => void
  showPath?: boolean
  height?: string
  /** Called when the last rows come near: load more. */
  onEnd?: () => void
  footer?: ReactNode
}) {
  const parentRef = useRef<HTMLDivElement>(null)
  const categories = useCategoryMap()
  const max = useMemo(() => items.reduce((m, i) => Math.max(m, i.size), 1), [items])
  const sum = useMemo(() => items.reduce((s, i) => s + i.size, 0), [items])
  const shareOf = total ?? sum
  const virtual = useVirtualizer({ count: items.length, getScrollElement: () => parentRef.current, estimateSize: () => (showPath ? 52 : 44), overscan: 12 })
  const allSelected = useMemo(() => !!selected && items.length > 0 && items.every((i) => selected.has(i.id)), [items, selected])
  // Scrolling renders this component for every few rows; the rows themselves only when something in them changes.
  const open = useRef(onOpen)
  useEffect(() => {
    open.current = onOpen
  })
  const openRow = useCallback((e: Entry) => open.current(e), [])
  const rows = virtual.getVirtualItems()
  const nearEnd = rows.length > 0 && rows[rows.length - 1].index >= items.length - 40
  useEffect(() => {
    if (nearEnd) onEnd?.()
    // Once per loaded page: onEnd is a new function on every render.
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [nearEnd, items.length, !!onEnd])

  const head = { sort, asc, onSort }

  return (
    <div className="card overflow-hidden">
      <div className="grid grid-cols-[1.75rem_minmax(0,1fr)_6.5rem] items-center gap-3 border-b border-line px-3 py-2 md:grid-cols-[1.75rem_minmax(0,1fr)_10rem_6.5rem_6rem]">
        {onToggleAll ? (
          <input type="checkbox" className="h-4 w-4 accent-accent" checked={allSelected} onChange={(e) => onToggleAll(e.target.checked)} aria-label="Select all" />
        ) : (
          <span />
        )}
        <Head {...head} k="name">Name</Head>
        <Head {...head} className="max-md:hidden">Category</Head>
        <Head {...head} k="size" className="text-right">Size</Head>
        <Head {...head} k="mtime" className="max-md:hidden">Modified</Head>
      </div>
      <div ref={parentRef} style={{ height, minHeight: '12rem' }} className="overflow-y-auto">
        <div style={{ height: virtual.getTotalSize(), position: 'relative' }}>
          {rows.map((v) => {
            const e = items[v.index]
            return (
              <Row
                key={e.id}
                e={e}
                start={v.start}
                height={v.size}
                category={e.categoryId ? categories.get(e.categoryId) : undefined}
                annotations={annotations?.[e.id]}
                selected={selected?.has(e.id) ?? false}
                max={max}
                shareOf={shareOf}
                showPath={showPath}
                onToggle={onToggle}
                onOpen={openRow}
              />
            )
          })}
        </div>
      </div>
      {footer && <div className="border-t border-line px-3 py-2">{footer}</div>}
    </div>
  )
}

function Head({ k, sort, asc, onSort, children, className }: { k?: SortKey; sort?: SortKey; asc?: boolean; onSort?: (s: SortKey) => void; children: ReactNode; className?: string }) {
  return (
    <button
      type="button"
      disabled={!k || !onSort}
      onClick={() => k && onSort?.(k)}
      className={clsx('truncate text-left text-xs font-semibold tracking-wide text-muted uppercase enabled:hover:text-fg', className, k && sort === k && 'text-accent')}
    >
      {children}
      {k && sort === k ? (asc ? ' ↑' : ' ↓') : ''}
    </button>
  )
}

const Row = memo(function Row({
  e,
  start,
  height,
  category: cat,
  annotations,
  selected,
  max,
  shareOf,
  showPath,
  onToggle,
  onOpen,
}: {
  e: Entry
  start: number
  height: number
  category?: Category
  annotations?: Annotations[number]
  selected: boolean
  max: number
  shareOf: number
  showPath?: boolean
  onToggle?: (id: number) => void
  onOpen: (e: Entry) => void
}) {
  return (
    <div
      style={{ position: 'absolute', top: 0, left: 0, right: 0, transform: `translateY(${start}px)`, height }}
      className={clsx(
        'grid cursor-pointer grid-cols-[1.75rem_minmax(0,1fr)_6.5rem] items-center gap-3 border-b border-line/60 px-3 hover:bg-accent-faint md:grid-cols-[1.75rem_minmax(0,1fr)_10rem_6.5rem_6rem]',
        selected && 'bg-accent-faint',
      )}
      onClick={() => onOpen(e)}
    >
      {onToggle ? (
        <input
          type="checkbox"
          className="h-4 w-4 accent-accent"
          checked={selected}
          onClick={(ev) => ev.stopPropagation()}
          onChange={() => onToggle(e.id)}
          aria-label={`Select ${e.name}`}
        />
      ) : (
        <span />
      )}
      <div className="min-w-0">
        {/* One line, never wrapping (rows have a fixed height): the name keeps at least 6rem and shrinks least,
            the extras after it shrink and clip; integration badges collapse into "+N" (a count on phones). */}
        <div className="flex min-w-0 flex-nowrap items-center gap-2 overflow-hidden text-sm">
          <span className="shrink-0">{e.isSymlink ? '🔗' : kindIcon(e.kind, e.isDir)}</span>
          <span
            className={clsx('min-w-[min(100%,6rem)] shrink-[0.25] truncate', e.isDir && 'font-semibold', e.brokenLink && 'text-danger line-through')}
            title={e.relPath}
          >
            {e.name}
          </span>
          {e.isDir && <span className="shrink-0 text-xs whitespace-nowrap muted max-sm:hidden">{e.files.toLocaleString()} files</span>}
          {e.otherFilesystem && (
            <span
              className="pill-amber shrink-0 cursor-help whitespace-nowrap"
              title={'Another filesystem is mounted here (a separate disk, share, dataset or subvolume), so the scan did not go inside and it looks empty. Open it and choose "Enter this filesystem", or turn on "Descend into other filesystems mounted inside a root" in Settings.'}
            >
              <span className="max-md:hidden">not scanned: </span>other filesystem
            </span>
          )}
          {e.isDir && e.error && !e.otherFilesystem && (
            <span className="pill-amber shrink-0 cursor-help whitespace-nowrap" title="A folder in here could not be read during the last scan; see the activity log.">
              unreadable parts
            </span>
          )}
          {e.nLink > 1 && !e.isDir && <span className="pill-muted shrink-0" title="Hard-linked">×{e.nLink}</span>}
          {annotations && (
            <>
              <span className="flex min-w-0 max-md:hidden">
                <AnnotationBadges items={annotations} max={2} />
              </span>
              <span className="flex shrink-0 md:hidden">
                <AnnotationBadges items={annotations} max={0} />
              </span>
            </>
          )}
        </div>
        {showPath && <div className="truncate text-xs muted">{e.relPath}</div>}
        <ShareBar value={e.size} max={max} color={cat?.color} className="mt-1 max-w-[18rem]" />
      </div>
      <div className="truncate max-md:hidden">{!e.isDir && <CategoryPill category={cat} source={e.categorySource} />}</div>
      <div className="text-right text-sm tabular">
        <div className="font-semibold">{bytes(e.size)}</div>
        <div className="text-xs muted">{pct(e.size, shareOf)}</div>
      </div>
      <div className="text-xs muted max-md:hidden">{date(e.mTime)}</div>
    </div>
  )
})
