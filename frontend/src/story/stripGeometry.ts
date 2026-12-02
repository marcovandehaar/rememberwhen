import type { PlanEntry } from './plan'

// The film strip's geometry (#83): where each frame sits along the strip,
// where the Story rests for each frame, and the mapping between the two.

/**
 * Where the Story rests when a frame is "the one under the playhead": the
 * middle of the stretch where only that shot is visible — between the
 * previous shot's fade-out ending and the next shot's fade-in starting.
 * The first frame rests at 0 (where a Story opens, title card and all) and
 * the last at 1, so both ends stay reachable by snapping.
 */
export function snapAnchors(plan: PlanEntry[]): number[] {
  const n = plan.length
  const raw = plan.map((_, i) => {
    if (i === 0) return 0
    if (i === n - 1) return 1
    const from = plan[i - 1].end
    const to = plan[i + 1].start
    return (from + to) / 2
  })
  // A long video next to a short photo can squeeze a clean window to nothing
  // (or invert it); keep the anchors strictly increasing regardless, since
  // the offset <-> progress mapping below must be monotonic both ways.
  for (let i = 1; i < raw.length; i++) {
    if (raw[i] <= raw[i - 1]) raw[i] = raw[i - 1] + 1e-6
  }
  return raw
}

/** Centre x of each frame along the strip, px, the first at 0; a Chapter's first frame gets the wider gap before it. */
export function layoutFrames(plan: PlanEntry[], frame: number, gap: number, chapterGap: number): number[] {
  const xs: number[] = []
  let x = 0
  plan.forEach((e, i) => {
    if (i > 0) x += frame + (e.b.chapterStart !== null ? chapterGap : gap)
    xs.push(x)
  })
  return xs
}

/** Piecewise-linear through (from[i], to[i]); both arrays strictly increasing. */
function interpolate(value: number, from: number[], to: number[]): number {
  const n = from.length
  if (n === 0) return 0
  if (n === 1 || value <= from[0]) return to[0]
  if (value >= from[n - 1]) return to[n - 1]
  let lo = 0
  let hi = n - 1
  while (hi - lo > 1) {
    const mid = (lo + hi) >> 1
    if (from[mid] <= value) lo = mid
    else hi = mid
  }
  const t = (value - from[lo]) / (from[hi] - from[lo])
  return to[lo] + t * (to[hi] - to[lo])
}

export function progressToOffset(progress: number, anchors: number[], xs: number[]): number {
  return interpolate(progress, anchors, xs)
}

export function offsetToProgress(offset: number, anchors: number[], xs: number[]): number {
  return interpolate(offset, xs, anchors)
}

export function nearestIndex(offset: number, xs: number[]): number {
  let best = 0
  let bestDist = Infinity
  for (let i = 0; i < xs.length; i++) {
    const d = Math.abs(xs[i] - offset)
    if (d < bestDist) {
      bestDist = d
      best = i
    }
  }
  return best
}
