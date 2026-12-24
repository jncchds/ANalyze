import type { CompareRow } from '../components/FolderCompare'

/** What to do with two versions of a file (same path, other content): leave both, or which one the kept folder ends up with. */
export type Differing = 'leave' | 'keep' | 'other' | 'newer' | 'larger' | 'both'

export interface FolderPlan {
  /** Copies to remove, and their bytes. */
  copies: number
  copyBytes: number
  /** Of those: the kept copy is at another path. */
  renamed: number
  /** Files only the other folder has, which a merge moves into the kept one. */
  moves: number
  moveBytes: number
  /** Other versions: removed because the kept folder's is taken, moved over the kept folder's, or moved next to it. */
  dropped: number
  replacing: number
  both: number
  /** Files with two versions, whatever happens to them. */
  versions: number
  /** Everything planned. */
  total: number
  /** Same path and size, but not both hashed: left out, because nothing shows that the content is the same. */
  unproven: number
  /** The rest of the folder: not in the kept folder, or different there. Stays. */
  stay: number
}

function pickVersion(f: CompareRow, keep: 'a' | 'b', differing: Differing): 'keep' | 'other' | 'both' | 'leave' {
  if (differing !== 'newer' && differing !== 'larger') return differing
  const a = differing === 'newer' ? (f.sourceMTime ?? 0) : f.size
  const b = differing === 'newer' ? (f.diskMTime ?? 0) : (f.diskSize ?? 0)
  return a === b ? 'leave' : a > b === (keep === 'a') ? 'keep' : 'other'
}

/**
 * What a folder plan does with the files of the folder that is not kept. The server decides by the same rules
 * (`FolderPicks` in DuplicateEndpoints.cs); this is for showing it beforehand.
 */
export function folderPlan(files: CompareRow[], keep: 'a' | 'b', { dir = '', moved, merge = false, differing = 'leave', only }: { dir?: string; moved: boolean; merge?: boolean; differing?: Differing; only?: ReadonlySet<string> }): FolderPlan {
  const r: FolderPlan = { copies: 0, copyBytes: 0, renamed: 0, moves: 0, moveBytes: 0, dropped: 0, replacing: 0, both: 0, versions: 0, total: 0, unproven: 0, stay: 0 }
  // Files found only in the kept folder have nothing to do with it.
  const onlyKept = keep === 'a' ? 'missing' : 'extra'
  for (const f of files) {
    if (f.state === onlyKept || (dir && !f.path.startsWith(dir + '/')) || (only && !only.has(f.path))) continue
    const alone = f.state === 'missing' || f.state === 'extra'
    if (f.linked) r.stay++
    else if (f.state === 'differs' || f.state === 'corrupt' || f.state === 'smaller') {
      r.versions++
      const choice = pickVersion(f, keep, differing)
      if (choice === 'keep') r.dropped++
      else if (choice === 'other') r.replacing++
      else if (choice === 'both') r.both++
      else r.stay++
    }
    else if (alone && f.elsewhereId == null) {
      if (merge) {
        r.moves++
        r.moveBytes += f.size
      } else r.stay++
    } else if (f.size === 0) r.stay++
    else if (f.state === 'matched' && f.crc !== 'match') r.unproven++
    else if (f.state === 'matched' || (alone && moved)) {
      r.copies++
      r.copyBytes += f.size
      if (alone) r.renamed++
    } else r.stay++
  }
  r.total = r.copies + r.moves + r.dropped + r.replacing + r.both
  return r
}
