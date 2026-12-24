import { describe, expect, it } from 'vitest'
import type { CompareRow } from '../components/FolderCompare'
import { folderPlan, type Differing } from './folderDedupe'

const row = (path: string, state: CompareRow['state'], more: Partial<CompareRow> = {}): CompareRow => ({ path, size: 10, state, checkable: true, ...more })

const files = [
  row('x/same.jpg', 'matched', { crc: 'match' }),
  row('x/unhashed.jpg', 'matched', { crc: 'unchecked' }),
  row('linked.jpg', 'matched', { crc: 'match', linked: true }),
  row('changed.jpg', 'corrupt'),
  row('only-a.jpg', 'missing'),
  row('renamed-a.jpg', 'missing', { elsewhereId: 5 }),
  row('x/renamed-b.jpg', 'extra', { elsewhereId: 6, size: 30 }),
]

describe('folderPlan', () => {
  it('takes proven copies from the folder that is not kept', () => {
    expect(folderPlan(files, 'a', { moved: true })).toMatchObject({ copies: 2, copyBytes: 40, renamed: 1, moves: 0, unproven: 1, stay: 2 })
    expect(folderPlan(files, 'b', { moved: true })).toMatchObject({ copies: 2, copyBytes: 20, renamed: 1, moves: 0, unproven: 1, stay: 3 })
  })

  it('leaves renamed files on request', () => {
    expect(folderPlan(files, 'a', { moved: false })).toMatchObject({ copies: 1, copyBytes: 10, renamed: 0, unproven: 1, stay: 3 })
  })

  it('moves what only the other folder has when merging', () => {
    expect(folderPlan(files, 'b', { moved: true, merge: true })).toMatchObject({ copies: 2, moves: 1, moveBytes: 10, total: 3, stay: 2 })
    expect(folderPlan(files, 'a', { moved: true, merge: true })).toMatchObject({ copies: 2, moves: 0, total: 2 })
  })

  it('can be limited to a subfolder', () => {
    expect(folderPlan(files, 'b', { moved: true, dir: 'x' })).toMatchObject({ copies: 1, copyBytes: 10, unproven: 1, stay: 0 })
  })

  it('chooses between two versions from either side', () => {
    // A's is newer, B's is larger.
    const two = [row('v.bin', 'differs', { size: 10, sourceMTime: 200, diskSize: 20, diskMTime: 100 }), row('w.bin', 'missing')]
    const plan = (keep: 'a' | 'b', differing: Differing) => folderPlan(two, keep, { moved: true, differing })
    expect(plan('a', 'leave')).toMatchObject({ versions: 1, total: 0, stay: 1 })
    expect(plan('a', 'newer')).toMatchObject({ dropped: 1, replacing: 0, total: 1 })
    expect(plan('b', 'newer')).toMatchObject({ dropped: 0, replacing: 1 })
    expect(plan('a', 'larger')).toMatchObject({ dropped: 0, replacing: 1 })
    expect(plan('b', 'larger')).toMatchObject({ dropped: 1, replacing: 0 })
    expect(plan('a', 'both')).toMatchObject({ both: 1, total: 1 })
    expect(folderPlan(two, 'a', { moved: true, differing: 'keep', only: new Set(['w.bin']) })).toMatchObject({ total: 0, versions: 0 })
  })
})
