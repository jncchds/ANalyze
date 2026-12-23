import { useMemo, useState } from 'react'
import { useNavigate } from 'react-router'
import { useMutation } from '@tanstack/react-query'
import { api } from '../api/client'
import { leaveOverlay } from '../hooks/useUrlState'
import { bytes, count } from '../lib/format'
import { duplicatesToRemove } from '../lib/folderDedupe'
import type { CompareRow } from './FolderCompare'
import { DedupeOpField, usePlanAdded, usePlanChoice, type DedupeOp } from './PlanDialog'
import { ErrorBox, Field, Modal } from './ui'

interface Side {
  id: number
  name: string
}

const OP_DONE: Record<DedupeOp, string> = { trash: 'moved to the trash', hardlink: 'replaced with hard links', delete: 'deleted permanently' }

/**
 * Deduplicates two compared folders: one keeps its files, their copies in the other go (or become hard links). Creates a draft plan
 * for review, or adds to one. `dir` is the folder chosen in the comparison.
 */
export function FolderDedupeDialog({ files, a, b, dir, onClose }: { files: CompareRow[]; a: Side; b: Side; dir: string; onClose: () => void }) {
  const navigate = useNavigate()
  const added = usePlanAdded()
  const { existing, field } = usePlanChoice()
  const [keep, setKeep] = useState<'a' | 'b'>('a')
  const [op, setOp] = useState<DedupeOp>('trash')
  const [moved, setMoved] = useState(true)
  const [onlyDir, setOnlyDir] = useState(dir !== '')
  const scope = onlyDir ? dir : ''
  const result = useMemo(() => duplicatesToRemove(files, keep, { dir: scope, moved }), [files, keep, scope, moved])
  const renamed = useMemo(() => duplicatesToRemove(files, keep, { dir: scope, moved: true }).moved, [files, keep, scope])
  const [kept, other] = keep === 'a' ? [a, b] : [b, a]
  const create = useMutation({
    mutationFn: () => api<{ id: number }>('/plans/dedupe-folders', { method: 'POST', json: { keep: kept.id, remove: other.id, op, dir: scope || undefined, moved, planId: existing?.id } }),
    onSuccess: (p) => {
      added(p)
      leaveOverlay(navigate, `/actions/${p.id}`)
    },
  })

  return (
    <Modal open onClose={onClose} title="Dedupe these folders">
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
        {(dir || renamed > 0) && (
          <div className="space-y-1.5 text-sm">
            {dir && (
              <label className="flex items-center gap-2">
                <input type="checkbox" className="accent-accent" checked={onlyDir} onChange={(e) => setOnlyDir(e.target.checked)} />
                <span className="min-w-0 truncate">
                  Only in the chosen folder <span className="font-mono text-xs">{dir}/</span>
                </span>
              </label>
            )}
            {renamed > 0 && (
              <label className="flex items-center gap-2">
                <input type="checkbox" className="accent-accent" checked={moved} onChange={(e) => setMoved(e.target.checked)} />
                Also {count(renamed)} file{renamed === 1 ? '' : 's'} kept under another name or path
              </label>
            )}
          </div>
        )}
        <div className="rounded-md bg-surface-2 p-3 text-sm">
          {result.files > 0 ? (
            <p>
              <b>
                {count(result.files)} file{result.files === 1 ? '' : 's'} · {bytes(result.bytes)}
              </b>{' '}
              in <span className="font-mono text-xs break-all">{other.name}</span> will be {OP_DONE[op]}.
            </p>
          ) : (
            <p>No copies to remove with these choices.</p>
          )}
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
          <button className="btn-primary" onClick={() => create.mutate()} disabled={create.isPending || result.files === 0}>
            {existing ? `Add to “${existing.name}”` : 'Create plan for review'}
          </button>
        </div>
      </div>
    </Modal>
  )
}
