import type { Root } from '../api/types'

/**
 * Free space of the disks the roots are on, each disk counted once. `total` is left out for several disks, and for ZFS datasets of one
 * pool, whose totals differ.
 */
export function freeSpace(roots: Pick<Root, 'missing' | 'diskFree' | 'diskTotal' | 'disk'>[]): { free: number; total?: number; disks: number } | undefined {
  const disks = new Map<string, { free: number; totals: Set<number | undefined> }>()
  roots.forEach((r, i) => {
    if (r.missing || r.diskFree === undefined || r.diskFree === null) return
    const key = r.disk ?? `#${i}`
    const d = disks.get(key) ?? { free: 0, totals: new Set() }
    // A dataset with a quota has less free space than its pool.
    d.free = Math.max(d.free, r.diskFree)
    d.totals.add(r.diskTotal)
    disks.set(key, d)
  })
  if (!disks.size) return undefined
  const all = [...disks.values()]
  return { free: all.reduce((s, d) => s + d.free, 0), total: all.length === 1 && all[0].totals.size === 1 ? [...all[0].totals][0] : undefined, disks: all.length }
}
