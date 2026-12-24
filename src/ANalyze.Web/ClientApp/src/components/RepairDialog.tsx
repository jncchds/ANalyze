import { useState } from 'react'
import { useNavigate } from 'react-router'
import { useMutation } from '@tanstack/react-query'
import { api } from '../api/client'
import { useConfig } from '../api/hooks'
import { leaveOverlay } from '../hooks/useUrlState'
import { bytes, count } from '../lib/format'
import { place, type Extraction } from './ExtractedArchives'
import type { CompareRow } from './FolderCompare'
import { useKeepLocal, usePlanAdded, usePlanChoice } from './PlanDialog'
import { ErrorBox, Field, Modal } from './ui'

export interface RepairCounts {
  damaged: number
  damagedBytes: number
  missing: number
  missingBytes: number
  /** Files that look right: replaced only when chosen one by one. */
  fine?: number
}

/** What a repair would extract again, as `POST /archives/extractions/repair` picks it: damaged copies on disk and missing files. */
export function repairCounts(files: CompareRow[]) {
  const c: RepairCounts = { damaged: 0, damagedBytes: 0, missing: 0, missingBytes: 0, fine: 0 }
  for (const f of files) {
    if (f.entryId != null && (f.state === 'smaller' || f.state === 'differs' || f.state === 'corrupt')) {
      c.damaged++
      c.damagedBytes += f.size
    } else if (f.state === 'missing') {
      c.missing++
      c.missingBytes += f.size
    } else if (f.state === 'matched') c.fine!++
  }
  return c
}

/**
 * Plans extracting files again from the archive, like replacing damaged files with the backup's copy: damaged copies (cut short,
 * another size, CRC32 differs) go to the trash or are kept (e.g. as `~name`), missing files are created; each file is checked against the
 * archive's size and CRC32 before it takes its place. With `paths` only those files, also the ones that look right.
 */
export function RepairDialog({ x, counts, checked, paths, onClose }: { x: Extraction; counts: RepairCounts; checked: boolean; paths?: string[]; onClose: () => void }) {
  const navigate = useNavigate()
  const added = usePlanAdded()
  const config = useConfig()
  const { existing, field } = usePlanChoice()
  const keep = useKeepLocal()
  const fine = paths ? (counts.fine ?? 0) : 0
  const [force, setForce] = useState(fine > 0 && counts.damaged + counts.missing === 0)
  const [damaged, setDamaged] = useState(counts.damaged > 0)
  const [missing, setMissing] = useState(counts.missing > 0)
  const create = useMutation({
    mutationFn: () =>
      api<{ id: number }>('/archives/extractions/repair', {
        method: 'POST',
        json: { ids: [x.id], damaged: damaged || force, missing, force, paths, keep: damaged || force ? (keep.keep ?? undefined) : undefined, planId: existing?.id },
      }),
    onSuccess: (p) => {
      added(p)
      leaveOverlay(navigate, `/actions/${p.id}`)
    },
  })
  const tokens = config.data?.pathTokens.map((t) => `{${t}}`).join(' ')
  return (
    <Modal open onClose={onClose} title={paths ? `Replace ${count(paths.length)} selected file${paths.length === 1 ? '' : 's'} with the archive’s version` : 'Repair from the archive'}>
      <div className="space-y-4">
        <p className="truncate text-sm muted" title={`${place(x.archive)} → ${place(x.folder)}`}>
          🗜 {place(x.archive)} → 📁 {place(x.folder)}
        </p>
        {field}
        <Field label="Extract again">
          <div className="space-y-2 text-sm">
            <label className="flex items-start gap-2">
              <input type="checkbox" className="mt-1" checked={damaged} disabled={!counts.damaged} onChange={(e) => setDamaged(e.target.checked)} />
              <span>
                <span className="font-semibold">Damaged files</span> — {count(counts.damaged)}
                {counts.damagedBytes > 0 && ` · ${bytes(counts.damagedBytes)}`}
                <span className="block text-xs muted">
                  Cut short, another size, or another CRC32 than the archive{checked ? '' : ' (run “Check against archive” first to find files with other content)'}.
                </span>
              </span>
            </label>
            <label className="flex items-start gap-2">
              <input type="checkbox" className="mt-1" checked={missing} disabled={!counts.missing} onChange={(e) => setMissing(e.target.checked)} />
              <span>
                <span className="font-semibold">Missing files</span> — {count(counts.missing)}
                {counts.missingBytes > 0 && ` · ${bytes(counts.missingBytes)}`}
                <span className="block text-xs muted">Created where the archive puts them, with any missing folders.</span>
              </span>
            </label>
            {fine > 0 && (
              <label className="flex items-start gap-2">
                <input type="checkbox" className="mt-1" checked={force} onChange={(e) => setForce(e.target.checked)} />
                <span>
                  <span className="font-semibold">Files that look right</span> — {count(fine)}
                  <span className="block text-xs muted">Same size as in the archive{checked ? '' : ', content not compared'}: replaced with the archive’s version anyway.</span>
                </span>
              </label>
            )}
          </div>
        </Field>
        {(damaged || force) && (
          <div className="space-y-2 rounded-md bg-surface-2 p-2 text-sm">
            <label className="flex items-center gap-2">
              <input type="radio" className="accent-accent" checked={keep.keep === null} onChange={() => keep.setKeep(false)} />
              The file on disk goes to the trash (the plan can be undone)
            </label>
            <label className="flex flex-wrap items-center gap-2">
              <input type="radio" className="accent-accent" checked={keep.keep !== null} onChange={() => keep.setKeep(true)} />
              Keep the file on disk as
              <input
                className="input w-64 py-1 font-mono"
                value={keep.template}
                onChange={(e) => keep.setKeep(true, e.target.value)}
                onFocus={() => keep.keep === null && keep.setKeep(true)}
                aria-label="Where the damaged file is kept"
              />
            </label>
            {keep.keep !== null && <p className="text-xs muted">Tokens: {tokens}. An existing name gets “(2)”. Undo puts the damaged file back.</p>}
          </div>
        )}
        <p className="text-sm muted">
          Each file is checked against the archive’s size and CRC32 before it takes its place; one that does not match is skipped and nothing changes for it. Undo
          removes the files created and puts the damaged ones back.
        </p>
        {create.error && <ErrorBox error={create.error} />}
        <div className="flex justify-end gap-2">
          <button className="btn-secondary" onClick={onClose}>
            Cancel
          </button>
          <button className="btn-primary" onClick={() => create.mutate()} disabled={create.isPending || (!damaged && !missing && !force)}>
            {existing ? `Add to “${existing.name}”` : 'Create plan for review'}
          </button>
        </div>
      </div>
    </Modal>
  )
}

