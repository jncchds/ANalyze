import type { CompareRow } from '../components/FolderCompare'

export interface FolderDuplicates {
  /** Files to remove, and their bytes. */
  files: number
  bytes: number
  /** Of those: the kept copy is at another path. */
  moved: number
  /** Same path and size, but not both hashed: left out, because nothing shows that the content is the same. */
  unproven: number
  /** The rest of the folder: not in the kept folder, or different there. Stays. */
  stay: number
}

/**
 * What deduplicating two compared folders removes from the one that is not kept. The server decides by the same rules
 * (`Pairs` in DuplicateEndpoints.cs); this is for showing it beforehand.
 */
export function duplicatesToRemove(files: CompareRow[], keep: 'a' | 'b', { dir = '', moved }: { dir?: string; moved: boolean }): FolderDuplicates {
  const r: FolderDuplicates = { files: 0, bytes: 0, moved: 0, unproven: 0, stay: 0 }
  // Files found only in the kept folder have nothing to do with it.
  const onlyKept = keep === 'a' ? 'missing' : 'extra'
  for (const f of files) {
    if (f.state === onlyKept || (dir && !f.path.startsWith(dir + '/'))) continue
    const samePath = f.state === 'matched'
    const elsewhere = (f.state === 'missing' || f.state === 'extra') && f.elsewhereId != null
    if (f.linked || f.size === 0) r.stay++
    else if (samePath && f.crc !== 'match') r.unproven++
    else if (samePath || (elsewhere && moved)) {
      r.files++
      r.bytes += f.size
      if (elsewhere) r.moved++
    } else r.stay++
  }
  return r
}
