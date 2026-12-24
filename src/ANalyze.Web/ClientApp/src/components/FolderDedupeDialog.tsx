import { useMemo, useState } from 'react'
import { useNavigate } from 'react-router'
import { useMutation } from '@tanstack/react-query'
import { api } from '../api/client'
import { leaveOverlay } from '../hooks/useUrlState'
import { bytes, count } from '../lib/format'
import { folderPlan } from '../lib/folderDedupe'
import type { CompareRow } from './FolderCompare'
import { DedupeOpField, usePlanAdded, usePlanChoice, type DedupeOp } from './PlanDialog'
import { ErrorBox, Field, Modal } from './ui'

interface Side {
  id: number
  rootId: number
  name: string
}

const OP_DONE: Record<DedupeOp, string> = { trash: 'moved to the trash', hardlink: 'replaced with hard links', delete: 'deleted permanently' }

/**
 * Deduplicates two compared folders: one keeps its files, their copies in the other go (or become hard links); merging also moves the
 * files only the other one has into the kept one. Creates a draft plan for review, or adds to one. `dir` is the folder chosen in the comparison.
 */
export function FolderDedupeDialog({ files, a, b, dir, onClose }: { files: CompareRow[]; a: Side; b: Side; dir: string; onClose: () => void }) {
  const navigate = useNavigate()
  const added = usePlanAdded()
  const { existing, field } = usePlanChoice()
  const [keep, setKeep] = useState<'a' | 'b'>('a')
  const [op, setOp] = useState<DedupeOp>('trash')
  const [moved, setMoved] = useState(true)
  const [merge, setMerge] = useState(false)
  const [onlyDir, setOnlyDir] = useState(dir !== '')
  const scope = onlyDir ? dir : ''
  const result = useMemo(() => folderPlan(files, keep, { dir: scope, moved, merge }), [files, keep, scope, moved, merge])
  const all = useMemo(() => folderPlan(files, keep, { dir: scope, moved: true, merge: true }), [files, keep, scope])
  const sameRoot = a.rootId === b.rootId
  const [kept, other] = keep === 'a' ? [a, b] : [b, a]
  const create = useMutation({
    mutationFn: () => api<{ id: number }>('/duplicates/compare/plan', { method: 'POST', json: { keep: kept.id, other: other.id, op, dir: scope || undefined, moved, merge, planId: existing?.id } }),
    onSuccess: (p) => {
      added(p)
      leaveOverlay(navigate, `/actions/${p.id}`)
    },
  })

  return (
    <Modal open onClose={onClose} title="Dedupe or merge these folders">
      <div className="space-y-4">
        {field}
        <Field label="Keep the files in">
          <div className="space-y-1.5">
            {([['a', a], ['b', b]] as const).map(([k, s]) => (
              <label key={k} className="flex cursor-pointer items-center gap-2 text-sm">
                <input type="radio" name="keep" className="accent-accent" checked={keep === k} onChange={() => setKeep(k)} />
                <span className="pill-muted font-semibold">{k.toUpperCase()}</span>
                <span className="min-w-0 truncate font-mono text-xs" title={s.name}>
                  {s.name}
                </span>
              </label>
            ))}
          </div>
        </Field>
        <DedupeOpField op={op} setOp={setOp} label={`Their copies in ${keep === 'a' ? 'B' : 'A'}`} />
        {(dir || all.renamed > 0 || all.moves > 0) && (
          <div className="space-y-1.5 text-sm">
            {dir && (
              <label className="flex items-center gap-2">
                <input type="checkbox" className="accent-accent" checked={onlyDir} onChange={(e) => setOnlyDir(e.target.checked)} />
                <span className="min-w-0 truncate">
                  Only in the chosen folder <span className="font-mono text-xs">{dir}/</span>
                </span>
              </label>
            )}
            {all.renamed > 0 && (
              <label className="flex items-center gap-2">
                <input type="checkbox" className="accent-accent" checked={moved} onChange={(e) => setMoved(e.target.checked)} />
                Also {count(all.renamed)} file{all.renamed === 1 ? '' : 's'} kept under another name or path
              </label>
            )}
            {all.moves > 0 && (
              <label className="flex items-center gap-2" title={sameRoot ? undefined : 'Files can only be moved within one root'}>
                <input type="checkbox" className="accent-accent" checked={merge} disabled={!sameRoot} onChange={(e) => setMerge(e.target.checked)} />
                <span className={sameRoot ? '' : 'muted'}>
                  Merge: move the {count(all.moves)} file{all.moves === 1 ? '' : 's'} ({bytes(all.moveBytes)}) only {keep === 'a' ? 'B' : 'A'} has into {keep === 'a' ? 'A' : 'B'}, at the same path
                  {!sameRoot && ' — only within one root'}
                </span>
              </label>
            )}
          </div>
        )}
        <div className="rounded-md bg-surface-2 p-3 text-sm">
          {result.copies > 0 && (
            <p>
              <b>
                {count(result.copies)} cop{result.copies === 1 ? 'y' : 'ies'} · {bytes(result.copyBytes)}
              </b>{' '}
              in <span className="font-mono text-xs break-all">{other.name}</span> will be {OP_DONE[op]}.
            </p>
          )}
          {result.moves > 0 && (
            <p>
              <b>
                {count(result.moves)} file{result.moves === 1 ? '' : 's'} · {bytes(result.moveBytes)}
              </b>{' '}
              will move into <span className="font-mono text-xs break-all">{kept.name}</span>.
            </p>
          )}
          {result.total === 0 && <p>Nothing to do with these choices.</p>}
          {result.stay > 0 && <p className="mt-1 text-xs muted">{result.stay === 1 ? '1 other file there stays' : `${count(result.stay)} other files there stay`}: different, not in the kept folder, empty, or a hard link to it.</p>}
          {result.unproven > 0 && (
            <p className="mt-1 text-xs text-amber">
              {count(result.unproven)} with the same name and size left out: without a content hash nothing proves the content is the same.
            </p>
          )}
        </div>
        <p className="text-sm muted">You review the plan before anything happens. Both copies are read again right before one is removed, so files changed since the scan are skipped.</p>
        {create.error && <ErrorBox error={create.error} />}
        <div className="flex justify-end gap-2">
          <button className="btn-secondary" onClick={onClose}>
            Cancel
          </button>
          <button className="btn-primary" onClick={() => create.mutate()} disabled={create.isPending || result.total === 0}>
            {existing ? `Add to “${existing.name}”` : 'Create plan for review'}
          </button>
        </div>
      </div>
    </Modal>
  )
}
