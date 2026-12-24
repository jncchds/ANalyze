import { useMemo, useState } from 'react'
import { Link, useSearchParams } from 'react-router'
import { useQuery } from '@tanstack/react-query'
import { api } from '../api/client'
import { archivePlace, ContainedDialog, TestedPill, useArchiveTest, type ArchiveSide } from '../components/ArchivePairs'
import { memberUrl } from '../components/ContentCompare'
import { ExtractDialog } from '../components/ExtractDialog'
import { FolderCompare, type CompareRow, type CompareText } from '../components/FolderCompare'
import { Empty, ErrorBox, Loading, PageTitle, Stat } from '../components/ui'
import { bytes, count } from '../lib/format'

interface Response {
  a: ArchiveSide
  b: ArchiveSide
  files: CompareRow[]
  aInB: boolean
  bInA: boolean
}

const LABEL: Record<CompareRow['state'], string> = {
  matched: 'same content',
  missing: 'only in A',
  extra: 'only in B',
  corrupt: 'same size, other content',
  differs: 'other size',
  smaller: 'other size',
}

const TEXT: CompareText = {
  tree: 'Folders in A and B',
  rootIcon: '🗜',
  rootLabel: 'Everything',
  a: 'In A',
  b: 'In B',
  filters: [
    { id: 'problems', label: 'Differences', title: 'Only in one archive, another size or other content' },
    { id: 'missing', label: 'Only in A', title: 'In the first archive, not at the same path in the second' },
    { id: 'extra', label: 'Only in B', title: 'In the second archive, not at the same path in the first' },
    { id: 'differs', label: 'Other size', title: 'At the same path in both, with another size' },
    { id: 'corrupt', label: 'Other content', title: 'At the same path and size in both, with another CRC32' },
    { id: 'matched', label: 'Same', title: 'Same path, size and CRC32 in both' },
    { id: 'all', label: 'All', title: 'Every file of both archives' },
  ],
  problems: ['missing', 'extra', 'differs', 'corrupt'],
  label: (f) => (f.state === 'matched' && f.crc !== 'match' ? 'same size (no CRC32)' : LABEL[f.state]),
  noProblems: 'Both archives hold the same files{where}.',
  footer: () => (
    <p className="mt-2 text-xs muted">
      Files are paired by path (a single folder around everything in one of the archives is ignored) and compared by the size and CRC32 the archives store. “Same content at …”
      names a file of the other archive with the same size and CRC32 at another path.
    </p>
  ),
}

/** Two archives file by file: what each has that the other lacks, and whether one makes the other unnecessary. */
export default function ArchiveComparePage() {
  const [params] = useSearchParams()
  const a = Number(params.get('a'))
  const b = Number(params.get('b'))
  const [removing, setRemoving] = useState<{ remove: ArchiveSide; keep: ArchiveSide }>()
  const [extract, setExtract] = useState<{ side: ArchiveSide; members: string[] }>()
  const test = useArchiveTest()
  const q = useQuery({ queryKey: ['archive-compare', a, b], queryFn: () => api<Response>('/archives/compare', { query: { a, b } }), enabled: a > 0 && b > 0 })
  const d = q.data
  const stats = useMemo(() => {
    const s = { same: 0, sameBytes: 0, missing: 0, extra: 0, other: 0 }
    for (const f of d?.files ?? [])
      if (f.state === 'matched') {
        s.same++
        s.sameBytes += f.size
      } else if (f.state === 'missing') s.missing++
      else if (f.state === 'extra') s.extra++
      else s.other++
    return s
  }, [d])
  if (!(a > 0 && b > 0)) return <Empty>Choose two archives to compare.</Empty>
  if (q.isLoading) return <Loading />
  if (q.error) return <ErrorBox error={q.error} />
  if (!d) return null

  const membersOf = (rows: CompareRow[], side: 'a' | 'b') =>
    side === 'a' ? rows.filter((f) => f.state !== 'extra').map((f) => f.path) : rows.filter((f) => f.target).map((f) => f.target!)
  return (
    <>
      <div className="mb-2 text-sm">
        <Link to="/duplicates?tab=pairs" className="muted hover:text-accent">
          ← Archives sharing files
        </Link>
      </div>
      <PageTitle
        subtitle={d.aInB && d.bInA ? 'Both archives hold the same content.' : d.aInB ? 'Everything in A is in B too.' : d.bInA ? 'Everything in B is in A too.' : 'Each archive has something the other lacks.'}
        actions={
          <>
            <button className="btn-secondary" disabled={test.isPending} onClick={() => test.mutate([d.a.id, d.b.id])} title="Read every file in both archives and compare it with its CRC32">
              Test both
            </button>
            {d.aInB && (
              <button className="btn-primary" onClick={() => setRemoving({ remove: d.a, keep: d.b })}>
                Remove A…
              </button>
            )}
            {d.bInA && (
              <button className="btn-primary" onClick={() => setRemoving({ remove: d.b, keep: d.a })}>
                Remove B…
              </button>
            )}
          </>
        }
      >
        Compare archives
      </PageTitle>
      {test.isSuccess && <p className="mb-3 text-sm muted">Testing the archives — progress is shown in the sidebar.</p>}
      {test.error && <ErrorBox error={test.error} />}
      <div className="mb-4 grid gap-2 md:grid-cols-2">
        {(['a', 'b'] as const).map((k) => (
          <div key={k} className="card flex min-w-0 flex-wrap items-center gap-2 px-3 py-2 text-sm">
            <span className="pill-muted font-semibold">{k.toUpperCase()}</span>
            <span className="min-w-0 flex-1 truncate font-mono text-xs" title={archivePlace(d[k])}>
              🗜 {archivePlace(d[k])}
            </span>
            <span className="text-xs muted tabular">
              {bytes(d[k].size)} · {count(d[k].files)} files
            </span>
            <TestedPill s={d[k]} />
          </div>
        ))}
      </div>
      <div className="mb-4 grid grid-cols-2 gap-3 lg:grid-cols-4">
        <Stat label="Same in both" value={count(stats.same)} hint={bytes(stats.sameBytes)} />
        <Stat label="Only in A" value={count(stats.missing)} tone={stats.missing ? 'amber' : undefined} />
        <Stat label="Only in B" value={count(stats.extra)} tone={stats.extra ? 'amber' : undefined} />
        <Stat label="Same path, different" value={count(stats.other)} />
      </div>
      <FolderCompare
        files={d.files}
        text={TEXT}
        defaultShow="all"
        sources={(f) => ({
          a: f.state === 'extra' ? undefined : { label: 'A', url: memberUrl(d.a.id, f.path), size: f.size },
          b: f.target ? { label: 'B', url: memberUrl(d.b.id, f.target), size: f.diskSize ?? 0 } : undefined,
        })}
        actions={(rows) =>
          (['a', 'b'] as const).map((k) => {
            const members = membersOf(rows, k)
            return (
              members.length > 0 && (
                <button key={k} className="btn-secondary px-2.5 py-1 text-xs" onClick={() => setExtract({ side: d[k], members })}>
                  Extract {count(members.length)} from {k.toUpperCase()}…
                </button>
              )
            )
          })
        }
      />
      {removing && <ContainedDialog {...removing} onClose={() => setRemoving(undefined)} />}
      {extract && <ExtractDialog archiveId={extract.side.id} name={extract.side.relPath.split('/').pop()!} members={extract.members} onClose={() => setExtract(undefined)} />}
    </>
  )
}
