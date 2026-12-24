import { useMemo, useState } from 'react'
import { Link } from 'react-router'
import { keepPreviousData, useMutation, useQuery } from '@tanstack/react-query'
import { api, fileUrl } from '../api/client'
import { FolderCompare, type CompareRow, type CompareText } from '../components/FolderCompare'
import { FolderDedupeDialog } from '../components/FolderDedupeDialog'
import { PlanDialog } from '../components/PlanDialog'
import { Empty, ErrorBox, Loading, PageTitle, ShareBar, Stat } from '../components/ui'
import { useUrlOverlay, useUrlParams } from '../hooks/useUrlState'
import { bytes, count } from '../lib/format'
import { folderPlan } from '../lib/folderDedupe'

interface Side {
  id: number
  rootId: number
  root?: string
  relPath: string
  parentId?: number | null
  files: number
  size: number
}

interface Copy {
  id: number
  rootId: number
  root?: string
  relPath: string
  parentId?: number | null
}

interface CompareResponse {
  a: Side
  b: Side
  files: CompareRow[]
  /** A folder has more files than are compared. */
  capped: boolean
  /** With `hash`: every copy of that duplicate group. */
  copies?: Copy[] | null
}

const FILTERS: CompareText['filters'] = [
  { id: 'problems', label: 'Differences', title: 'Only in one folder, another size or other content' },
  { id: 'missing', label: 'Only in A', title: 'In the first folder, not at the same path in the second' },
  { id: 'extra', label: 'Only in B', title: 'In the second folder, not at the same path in the first' },
  { id: 'differs', label: 'Other size', title: 'At the same path in both, with another size' },
  { id: 'corrupt', label: 'Other content', title: 'At the same path and size in both, with another content hash' },
  { id: 'matched', label: 'Same', title: 'Same path and size in both (same content hash where both are hashed)' },
  { id: 'all', label: 'All', title: 'Every file of both folders' },
]

function label(f: CompareRow) {
  switch (f.state) {
    case 'matched':
      return f.linked ? 'hard link (one file)' : f.crc === 'match' ? 'same content' : 'same size (not hashed)'
    case 'missing':
      return 'only in A'
    case 'extra':
      return 'only in B'
    case 'corrupt':
      return 'same size, other content'
    default:
      return 'other size'
  }
}

const folderName = (s: Side) => (s.relPath ? s.relPath.split('/').pop()! : (s.root ?? '/'))
const where = (s: { root?: string; relPath: string }) => `${s.root ?? '?'}/${s.relPath}`

/**
 * Two folders compared file by file with the extraction page's view — usually the parent folders of two copies of a duplicate, since
 * folders cannot be matched reliably by themselves: the duplicates show they belong together, the comparison what else differs.
 * `?a=&b=` are entry ids (a file stands for its folder), `?hash=` the duplicate group, to pick other copies.
 */
export default function FolderComparePage() {
  const [params, set] = useUrlParams()
  const dedupe = useUrlOverlay('dedupe')
  const a = Number(params.get('a'))
  const b = Number(params.get('b'))
  const hash = params.get('hash') ?? ''
  const data = useQuery({
    queryKey: ['folder-compare', a, b, hash],
    queryFn: () => api<CompareResponse>('/duplicates/compare', { query: { a, b, hash: hash || undefined } }),
    enabled: Number.isInteger(a) && Number.isInteger(b) && a > 0 && b > 0,
    placeholderData: keepPreviousData,
  })
  const d = data.data
  const files = useMemo(() => d?.files ?? [], [d])
  const stats = useMemo(() => {
    const s = { same: 0, sameBytes: 0, onlyA: 0, onlyABytes: 0, onlyB: 0, onlyBBytes: 0, other: 0, moved: 0, aBytes: 0 }
    for (const f of files) {
      if (f.state !== 'extra') s.aBytes += f.size
      if (f.state === 'matched') {
        s.same++
        s.sameBytes += f.size
      } else if (f.state === 'missing') {
        s.onlyA++
        s.onlyABytes += f.size
        if (f.elsewhere) s.moved++
      } else if (f.state === 'extra') {
        s.onlyB++
        s.onlyBBytes += f.size
      } else s.other++
    }
    return s
  }, [files])
  const capped = !!d?.capped
  const unhashed = useMemo(() => files.some((f) => f.state === 'matched' && f.crc !== 'match' && f.size > 0), [files])
  const hashing = useMutation({ mutationFn: () => api<{ queued: number }>('/duplicates/compare/hash', { method: 'POST', json: { a, b } }) })
  // Ticked files: only those deduped or merged, or any action for one side's.
  const [picked, setPicked] = useState<{ rows: CompareRow[]; action: 'dedupe' | 'a' | 'b' }>()
  const canDedupe = useMemo(() => !capped && (['a', 'b'] as const).some((keep) => folderPlan(files, keep, { moved: true, merge: true, differing: 'both' }).total > 0), [files, capped])
  const text = useMemo<CompareText>(
    () => ({
      tree: 'Folders in A and B',
      rootIcon: '📁',
      rootLabel: d ? folderName(d.a) : '/',
      a: 'In A',
      b: 'In B',
      filters: FILTERS,
      problems: ['missing', 'extra', 'differs', 'corrupt'],
      label,
      noProblems: 'Both folders hold the same files{where}.',
      footer: () => (
        <p className="mt-2 text-xs muted">
          Files are paired by their path below each folder and compared by size, and by content hash where both have one. “Same content at …” names a file at another path
          in the other folder with the same hash: moved or renamed.
          {capped && ' A folder has more files than are compared: only the first 50,000 of each are.'}
        </p>
      ),
    }),
    [d, capped],
  )

  if (!(a > 0 && b > 0)) return <Empty>Choose two copies of a duplicate to compare their folders.</Empty>
  if (data.isLoading) return <Loading />
  if (data.error) return <ErrorBox error={data.error} />
  if (!d) return <Empty>These files are no longer indexed.</Empty>

  // Another pair of folders: the chosen folder, filter and text belong to the old pair's paths.
  const go = (patch: { a?: number; b?: number }) => set({ ...patch, dir: null, show: null, q: null, dedupe: null })
  const canGoUp = d.a.parentId != null && d.b.parentId != null && d.a.parentId !== d.b.parentId && d.a.parentId !== d.b.id && d.b.parentId !== d.a.id
  const copies = d.copies ?? []
  const pick = (side: 'a' | 'b', value: string) => go({ [side]: Number(value) })
  const copyOf = (s: Side) => copies.find((c) => c.parentId === s.id)?.id ?? ''

  return (
    <>
      <div className="mb-2 text-sm">
        <Link to="/duplicates" className="muted hover:text-accent">
          ← Duplicates
        </Link>
      </div>
      <PageTitle
        subtitle="The folders two copies of a duplicate are in, file by file: whether the rest of the folder was copied along, and what changed since."
        actions={
          <>
            <button className="btn-secondary" onClick={() => go({ a: d.b.id, b: d.a.id })} title="Swap A and B">
              ⇄ Swap
            </button>
            <button
              className="btn-secondary"
              disabled={!canGoUp}
              onClick={() => go({ a: d.a.parentId!, b: d.b.parentId! })}
              title={canGoUp ? 'Compare the folders one level up on both sides' : 'One of the folders is a root, or both have the same parent'}
            >
              ↑ One level up
            </button>
            {unhashed && (
              <button
                className="btn-secondary"
                disabled={hashing.isPending || hashing.isSuccess}
                onClick={() => hashing.mutate()}
                title="Some files have the same size but no content hash yet: read them now, so the comparison knows whether they are the same"
              >
                {hashing.isSuccess ? 'Hashing…' : 'Hash now'}
              </button>
            )}
            <button
              className="btn-primary"
              disabled={!canDedupe}
              onClick={() => dedupe.open('1')}
              title={capped ? 'A folder has more than 50,000 files: compare smaller folders to plan from them' : canDedupe ? 'Keep the files of one folder; remove (or hard-link) their copies in the other, or merge the two' : 'No file is known to have the same content in both folders, and nothing can be moved from one to the other'}
            >
              Dedupe or merge…
            </button>
          </>
        }
      >
        Compare folders
      </PageTitle>
      {hashing.error && <ErrorBox error={hashing.error} />}

      <div className="mb-4 grid gap-2 md:grid-cols-2">
        {(['a', 'b'] as const).map((k) => {
          const s = d[k]
          return (
            <div key={k} className="card flex min-w-0 items-center gap-2 px-3 py-2 text-sm">
              <span className="pill-muted font-semibold">{k.toUpperCase()}</span>
              <Link to={`/browse/${s.id}`} className="min-w-0 flex-1 truncate font-mono text-xs hover:text-accent" title={where(s)}>
                📁 {where(s)}
              </Link>
              <span className="shrink-0 text-xs muted tabular">
                {count(s.files)} files · {bytes(s.size)}
              </span>
              {copies.length > 2 && (
                <select className="input w-auto max-w-40 py-0.5 text-xs" value={copyOf(s)} onChange={(e) => pick(k, e.target.value)} title="The folder of another copy">
                  <option value="" disabled>
                    another copy…
                  </option>
                  {copies
                    .filter((c) => c.parentId !== d[k === 'a' ? 'b' : 'a'].id)
                    .map((c) => (
                      <option key={c.id} value={c.id}>
                        {where(c)}
                      </option>
                    ))}
                </select>
              )}
            </div>
          )
        })}
      </div>

      <div className="mb-4 grid grid-cols-2 gap-3 lg:grid-cols-4">
        <div className="card px-4 py-3">
          <div className="text-xs font-medium tracking-wide text-muted uppercase">Same in B</div>
          <div className="mt-1 text-2xl font-bold tabular">{Math.floor((100 * stats.sameBytes) / Math.max(1, stats.aBytes))}%</div>
          <ShareBar value={stats.sameBytes} max={stats.aBytes} color="var(--success)" className="my-1" />
          <div className="text-xs muted">
            {count(stats.same)} files · {bytes(stats.sameBytes)} of A’s {bytes(stats.aBytes)}
          </div>
        </div>
        <Stat label="Only in A" value={count(stats.onlyA)} hint={stats.onlyA ? `${bytes(stats.onlyABytes)}${stats.moved ? ` · ${count(stats.moved)} elsewhere in B` : ''}` : 'nothing'} tone={stats.onlyA ? 'amber' : undefined} />
        <Stat label="Only in B" value={count(stats.onlyB)} hint={stats.onlyB ? bytes(stats.onlyBBytes) : 'nothing'} tone={stats.onlyB ? 'amber' : undefined} />
        <Stat label="Same path, different" value={count(stats.other)} hint={stats.other ? 'another size or content' : 'none'} />
      </div>

      <FolderCompare
        files={files}
        text={text}
        defaultShow="all"
        sources={(f) => ({
          a: f.sourceId != null ? { label: 'A', url: fileUrl(f.sourceId, 'content'), size: f.size } : undefined,
          b: f.entryId != null ? { label: 'B', url: fileUrl(f.entryId, 'content'), size: f.diskSize ?? 0 } : undefined,
        })}
        actions={(rows) => {
          const inA = rows.filter((f) => f.sourceId != null).length
          const inB = rows.filter((f) => f.entryId != null).length
          return (
            <>
              {!capped && (
                <button className="btn-primary px-2.5 py-1 text-xs" onClick={() => setPicked({ rows, action: 'dedupe' })}>
                  Dedupe or merge…
                </button>
              )}
              {inA > 0 && (
                <button className="btn-secondary px-2.5 py-1 text-xs" onClick={() => setPicked({ rows, action: 'a' })} title="Trash, move or delete these files in A">
                  Files in A ({count(inA)})…
                </button>
              )}
              {inB > 0 && (
                <button className="btn-secondary px-2.5 py-1 text-xs" onClick={() => setPicked({ rows, action: 'b' })} title="Trash, move or delete these files in B">
                  Files in B ({count(inB)})…
                </button>
              )}
            </>
          )
        }}
      />
      {picked && picked.action !== 'dedupe' && (
        <PlanDialog
          open
          onClose={() => setPicked(undefined)}
          entryIds={picked.rows.map((f) => (picked.action === 'a' ? f.sourceId : f.entryId)).filter((id): id is number => id != null)}
          title={`Plan an action for files in ${picked.action.toUpperCase()}`}
        />
      )}
      {picked?.action === 'dedupe' && (
        <FolderDedupeDialog files={files} only={picked.rows} a={{ id: d.a.id, rootId: d.a.rootId, name: where(d.a) }} b={{ id: d.b.id, rootId: d.b.rootId, name: where(d.b) }} dir="" onClose={() => setPicked(undefined)} />
      )}
      {dedupe.value !== null && (
        <FolderDedupeDialog files={files} a={{ id: d.a.id, rootId: d.a.rootId, name: where(d.a) }} b={{ id: d.b.id, rootId: d.b.rootId, name: where(d.b) }} dir={params.get('dir') ?? ''} onClose={dedupe.close} />
      )}
    </>
  )
}
