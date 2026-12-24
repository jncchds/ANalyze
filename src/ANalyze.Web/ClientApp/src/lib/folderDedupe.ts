import type { CompareRow } from '../components/FolderCompare'

export interface FolderPlan {
  /** Copies to remove, and their bytes. */
  copies: number
  copyBytes: number
  /** Of those: the kept copy is at another path. */
  renamed: number
  /** Files only the other folder has, which a merge moves into the kept one. */
  moves: number
  moveBytes: number
  /** Everything planned. */
  total: number
  /** Same path and size, but not both hashed: left out, because nothing shows that the content is the same. */
  unproven: number
  /** The rest of the folder: not in the kept folder, or different there. Stays. */
  stay: number
}

/**
 * What a folder plan does with the files of the folder that is not kept. The server decides by the same rules
 * (`FolderPicks` in DuplicateEndpoints.cs); this is for showing it beforehand.
 */
export function folderPlan(files: CompareRow[], keep: 'a' | 'b', { dir = '', moved, merge = false }: { dir?: string; moved: boolean; merge?: boolean }): FolderPlan {
  const r: FolderPlan = { copies: 0, copyBytes: 0, renamed: 0, moves: 0, moveBytes: 0, total: 0, unproven: 0, stay: 0 }
  // Files found only in the kept folder have nothing to do with it.
  const onlyKept = keep === 'a' ? 'missing' : 'extra'
  for (const f of files) {
    if (f.state === onlyKept || (dir && !f.path.startsWith(dir + '/'))) continue
    const alone = f.state === 'missing' || f.state === 'extra'
    if (f.linked) r.stay++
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
  r.total = r.copies + r.moves
  return r
}
