import { useState } from 'react'
import { Link } from 'react-router'
import { keepPreviousData, useMutation, useQuery } from '@tanstack/react-query'
import { api } from '../api/client'
import { bytes, count, date } from '../lib/format'
import { ArchiveRemovalDialog } from './ArchiveRemovalDialog'
import { Empty, ErrorBox, Loading, Section } from './ui'

export interface ArchiveSide {
  id: number
  rootId: number
  root?: string
  relPath: string
  size: number
  mTime: number
  hash?: string
  files: number
  bytes: number
  testedAt?: number
  badMembers: number
}

export interface ArchivePair {
  a: ArchiveSide
  b: ArchiveSide
  sharedFiles: number
  sharedBytes: number
  /** Every file of a is in b too (same size and CRC32), and the other way round. */
  aInB: boolean
  bInA: boolean
  identical: boolean
}

export const archivePlace = (s: { root?: string; relPath: string }) => `${s.root ?? '?'}/${s.relPath}`

/** Queues reading every file of these archives and comparing it with its CRC32. */
export const useArchiveTest = () =>
  useMutation({ mutationFn: (ids: number[]) => api<{ queued: number }>('/archives/test', { method: 'POST', json: { ids } }) })

export function TestedPill({ s }: { s: { testedAt?: number; badMembers: number; testError?: string } }) {
  if (s.testedAt == null)
    return (
      <span className="pill-muted" title="Nobody has checked yet that every file in the archive can still be read">
        archive not tested
      </span>
    )
  return s.badMembers || s.testError ? (
    <span className="inline-flex items-center rounded bg-danger/10 px-2 py-0.5 text-xs text-danger" title={s.testError}>
      {s.badMembers ? `${count(s.badMembers)} damaged files in the archive` : 'the archive cannot be read to the end'}
    </span>
  ) : (
    <span className="inline-flex items-center rounded bg-success/10 px-2 py-0.5 text-xs text-success" title={`Tested ${date(s.testedAt)}`}>
      ✓ archive tested
    </span>
  )
}

/** Plans removing one archive because the other one holds every file of it. */
export function ContainedDialog({ remove, keep, onClose }: { remove: ArchiveSide; keep: ArchiveSide; onClose: () => void }) {
  return (
    <ArchiveRemovalDialog
      title="Remove an archive another one contains"
      what={`Remove ${archivePlace(remove)}: every file in it is also in ${archivePlace(keep)}.`}
      url="/archives/contained/plan"
      body={{ remove: remove.id, keep: keep.id }}
      warnings={keep.testedAt == null ? ['The archive that stays was never tested: use “Test” first to be sure its files can be read.'] : []}
      onClose={onClose}
    />
  )
}

/** Archives that hold some of the same files: copies packed again, older versions, one inside another. */
export function ArchivePairs() {
  const [contained, setContained] = useState(false)
  const [removing, setRemoving] = useState<{ remove: ArchiveSide; keep: ArchiveSide }>()
  const pairs = useQuery({
    queryKey: ['archive-overlaps', contained],
    queryFn: () => api<ArchivePair[]>('/archives/overlaps', { query: { contained: contained || undefined, limit: 200 } }),
    placeholderData: keepPreviousData,
  })
  return (
    <Section title="Archives sharing files" actions={<span className="text-xs muted">compared by size and CRC32, whatever the paths</span>}>
      <label className="mb-3 flex items-center gap-2 text-sm">
        <input type="checkbox" className="accent-accent" checked={contained} onChange={(e) => setContained(e.target.checked)} />
        Only where one archive holds everything the other does
      </label>
      {pairs.isLoading ? (
        <Loading />
      ) : pairs.error ? (
        <ErrorBox error={pairs.error} />
      ) : !pairs.data?.length ? (
        <Empty>No archives share files{contained ? ' completely' : ''}. Archives are listed during scans (Settings → Archives).</Empty>
      ) : (
        <ul className="divide-y divide-line/60">
          {pairs.data.map((p) => (
            <li key={`${p.a.id}-${p.b.id}`} className="flex flex-wrap items-center gap-3 py-2 text-sm">
              <div className="min-w-0 flex-1 space-y-0.5">
                {([p.a, p.b] as const).map((s) => (
                  <div key={s.id} className="flex min-w-0 items-baseline gap-2">
                    <span className="min-w-0 flex-1 truncate" title={archivePlace(s)}>
                      🗜 <span className="muted">{s.root}/</span>
                      {s.relPath}
                    </span>
                    <span className="shrink-0 text-xs muted tabular">
                      {bytes(s.size)} · {count(s.files)} files
                    </span>
                  </div>
                ))}
              </div>
              <div className="w-40 text-right text-xs">
                <div className="font-semibold">{p.identical ? 'identical' : p.aInB && p.bInA ? 'same files' : p.aInB ? 'first is in second' : p.bInA ? 'second is in first' : 'overlap'}</div>
                <div className="muted">
                  <span className="text-amber">{bytes(p.sharedBytes)}</span> · {count(p.sharedFiles)} shared
                </div>
              </div>
              <div className="flex gap-2">
                <Link to={`/duplicates/archive-compare?a=${p.a.id}&b=${p.b.id}`} className="btn-secondary px-2.5 py-1 text-xs">
                  Compare
                </Link>
                {(p.aInB || p.bInA) && (
                  <button className="btn-secondary px-2.5 py-1 text-xs" onClick={() => setRemoving(p.aInB ? { remove: p.a, keep: p.b } : { remove: p.b, keep: p.a })} title={`Remove ${archivePlace(p.aInB ? p.a : p.b)}`}>
                    Remove {p.aInB && p.bInA ? 'one' : 'contained'}…
                  </button>
                )}
              </div>
            </li>
          ))}
        </ul>
      )}
      {removing && <ContainedDialog {...removing} onClose={() => setRemoving(undefined)} />}
    </Section>
  )
}
