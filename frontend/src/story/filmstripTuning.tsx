import { useState, useSyncExternalStore } from 'react'

// #81 prototype only: every feel-and-look constant of the film strip, live
// tunable on the iPad via ?tune. The approved values go into #83 as plain
// constants; this file does not survive the prototype.

export type Tuning = {
  frame: number // px, base frame edge
  centreScale: number // the frame under the playhead grows to frame * this
  radius: number // px, frame corner radius
  gap: number // px between frames
  chapterGap: number // px before a Chapter's first frame
  edgeFade: number // % of the track's width faded out at each end
  trackWidth: number // vw
  scrim: number // 0..1 opacity of the dark gradient behind the strip
  projection: number // flick momentum: px travelled per px/s of release velocity
  stiffness: number // snap spring
  damping: number // snap spring
  tapGlideMs: number // tap a side frame -> glide to it
  openMs: number // panel rise
  stagger: number // ms per frame rank, from the centre outward
  closeMs: number // fold back in: frames and panel together
  closeStagger: number // ms per frame rank, outermost first
  dismissPx: number // swipe-down distance that closes
  storyBlur: number // px blur on the Story's strip-image stand-in
}

export const DEFAULTS: Tuning = {
  frame: 64,
  centreScale: 1.4,
  radius: 8,
  gap: 6,
  chapterGap: 22,
  edgeFade: 16,
  trackWidth: 94,
  scrim: 0.5,
  projection: 0.25,
  stiffness: 420,
  damping: 42,
  tapGlideMs: 260,
  openMs: 200,
  stagger: 18,
  closeMs: 130,
  closeStagger: 5,
  dismissPx: 40,
  storyBlur: 0,
}

const KEY = 'filmstrip-tuning'
const ENABLED = typeof location !== 'undefined' && new URLSearchParams(location.search).has('tune')

function load(): Tuning {
  if (!ENABLED) return DEFAULTS
  try {
    return { ...DEFAULTS, ...JSON.parse(localStorage.getItem(KEY) ?? '{}') }
  } catch {
    return DEFAULTS
  }
}

let current = load()
const listeners = new Set<() => void>()

const subscribe = (l: () => void) => {
  listeners.add(l)
  return () => {
    listeners.delete(l)
  }
}

export function useTuning(): Tuning {
  return useSyncExternalStore(subscribe, () => current)
}

function set(next: Tuning) {
  current = next
  try {
    localStorage.setItem(KEY, JSON.stringify(next))
  } catch {
    /* private mode: tuning just doesn't persist */
  }
  listeners.forEach((l) => l())
}

const RANGES: Record<keyof Tuning, [number, number, number]> = {
  frame: [40, 120, 2],
  centreScale: [1, 2, 0.05],
  radius: [0, 24, 1],
  gap: [0, 24, 1],
  chapterGap: [0, 80, 2],
  edgeFade: [0, 40, 1],
  trackWidth: [50, 100, 1],
  scrim: [0, 1, 0.05],
  projection: [0, 0.8, 0.01],
  stiffness: [100, 1200, 10],
  damping: [10, 100, 1],
  tapGlideMs: [100, 800, 10],
  openMs: [80, 600, 10],
  stagger: [0, 60, 1],
  closeMs: [60, 400, 10],
  closeStagger: [0, 30, 1],
  dismissPx: [10, 120, 2],
  storyBlur: [0, 30, 1],
}

export function TuningPanel() {
  const t = useTuning()
  const [open, setOpen] = useState(false)
  if (!ENABLED) return null

  return (
    <div style={{ position: 'fixed', top: 'calc(env(safe-area-inset-top, 0px) + 14px)', right: 16, zIndex: 60, font: '12px/1.3 -apple-system, system-ui, sans-serif', color: '#fff' }}>
      <button
        type="button"
        onClick={() => setOpen(!open)}
        style={{ float: 'right', border: 'none', borderRadius: 999, padding: '10px 16px', background: 'rgba(0,0,0,.6)', color: '#fff', font: 'inherit', fontWeight: 600 }}
      >
        {open ? 'Sluit tuning' : 'Tuning'}
      </button>
      {open && (
        <div
          style={{ clear: 'both', marginTop: 8, width: 300, maxHeight: '75svh', overflowY: 'auto', padding: 12, borderRadius: 12, background: 'rgba(10,13,20,.88)', touchAction: 'pan-y' }}
          onPointerDown={(e) => e.stopPropagation()}
        >
          {(Object.keys(RANGES) as (keyof Tuning)[]).map((k) => {
            const [min, max, step] = RANGES[k]
            return (
              <label key={k} style={{ display: 'block', marginBottom: 8 }}>
                <span style={{ display: 'flex', justifyContent: 'space-between' }}>
                  <span>{k}</span>
                  <span style={{ fontFamily: '"JetBrains Mono", monospace' }}>{t[k]}</span>
                </span>
                <input
                  type="range"
                  min={min}
                  max={max}
                  step={step}
                  value={t[k]}
                  onChange={(e) => set({ ...t, [k]: Number(e.target.value) })}
                  style={{ width: '100%' }}
                />
              </label>
            )
          })}
          <div style={{ display: 'flex', gap: 8, marginTop: 4 }}>
            <button type="button" onClick={() => set(DEFAULTS)} style={panelButton}>
              Standaard
            </button>
            <button type="button" onClick={() => navigator.clipboard?.writeText(JSON.stringify(t, null, 2)).catch(() => {})} style={panelButton}>
              Kopieer
            </button>
          </div>
          <pre style={{ marginTop: 8, whiteSpace: 'pre-wrap', fontSize: 10, opacity: 0.7, userSelect: 'text' }}>{JSON.stringify(t)}</pre>
        </div>
      )}
    </div>
  )
}

const panelButton: React.CSSProperties = {
  flex: 1,
  border: 'none',
  borderRadius: 8,
  padding: '8px 0',
  background: 'rgba(255,255,255,.15)',
  color: '#fff',
  font: 'inherit',
}
