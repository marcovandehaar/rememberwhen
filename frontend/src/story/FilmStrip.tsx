import { useEffect, useMemo, useRef, useState } from 'react'
import {
  animate,
  AnimatePresence,
  motion,
  useMotionValue,
  useMotionValueEvent,
  useTransform,
  type AnimationPlaybackControls,
  type MotionValue,
  type Variants,
} from 'framer-motion'
import type { PlanEntry } from './plan'
import { scrollProgress, setScrollProgress } from './scrollProgress'
import { layoutFrames, nearestIndex, offsetToProgress, progressToOffset, snapAnchors } from './stripGeometry'

// The Story's film strip (#83), replacing the fast-scroll bar (#50): one
// frame per Media Item under a fixed centre playhead. Every value below was
// tuned on the iPad in the #81 prototype — see the comment there before
// changing one.
//
// One MotionValue, `offset`, is the strip's position under the playhead, in
// layout px. While a finger (or the snap that follows it) is driving, offset
// drives the Story (setScrollProgress). Otherwise the Story drives offset, so
// the strip follows a normal scroll — open or not, so it always opens on the
// right frame.

const FRAME = 64 // px, a frame's edge
const CENTRE_SCALE = 1.4 // the frame under the playhead grows to ~90 px
const RADIUS = 8
const GAP = 6
const CHAPTER_GAP = 22 // a Chapter's first frame: only a wider gap, no label
const EDGE_FADE = 16 // % of the track faded out at each end
const TRACK_WIDTH = 94 // vw
const SCRIM = 0.5 // the gradient behind the strip, for legibility over a bright photo
const PROJECTION = 0.25 // flick momentum: px travelled per px/s of release velocity
const SNAP_SPRING = { stiffness: 420, damping: 42 }
const TAP_GLIDE_MS = 260
const OPEN_MS = 200 // quick, not leisurely (ui-polish-taste)
const OPEN_STAGGER_MS = 18 // per frame, from the centre outward
const CLOSE_MS = 130 // closing is snappier than opening
const CLOSE_STAGGER_MS = 5 // per frame, outermost first
const DISMISS_PX = 40 // a swipe down this far (or fast) closes the strip
const DISMISS_VELOCITY = 600 // px/s

const BUTTON_SIZE = 34 // matches PinChooser's NavArrow buttons
const DIRECTION_LOCK_PX = 8
const TAP_SLOP_PX = 6
const RUBBER = 0.35 // resistance past either end of the strip
const PIN_GLOW = 'rgba(120,180,255,.5)' // Globe.tsx's pin glow — an existing accent (ui-polish-taste)
const EASE_OUT: [number, number, number, number] = [0.22, 1, 0.36, 1]

const STRIP_HEIGHT = FRAME * CENTRE_SCALE + 20 // + room for the playhead's glow
const STRIP_BOTTOM = 12 // px above the safe area
const MAGNIFY_REACH = FRAME + GAP // how far from the playhead a frame still grows
const MAGNIFY_EXTRA = FRAME * (CENTRE_SCALE - 1) // how much the centre frame grows

export function FilmStrip({
  open,
  onOpenChange,
  plan,
}: {
  open: boolean
  onOpenChange: (open: boolean) => void
  plan: PlanEntry[]
}) {
  const anchors = useMemo(() => snapAnchors(plan), [plan])
  const xs = useMemo(() => layoutFrames(plan, FRAME, GAP, CHAPTER_GAP), [plan])
  const offset = useMotionValue(0)
  const drivingRef = useRef(false)

  useEffect(() => {
    const follow = () => {
      if (!drivingRef.current) offset.set(progressToOffset(scrollProgress(), anchors, xs))
    }
    follow()
    window.addEventListener('scroll', follow, { passive: true })
    window.addEventListener('resize', follow, { passive: true })
    return () => {
      window.removeEventListener('scroll', follow)
      window.removeEventListener('resize', follow)
    }
  }, [offset, anchors, xs])

  return (
    <div style={{ position: 'fixed', left: 0, right: 0, bottom: 0, zIndex: 25, pointerEvents: 'none' }}>
      <AnimatePresence>
        {open && (
          <OpenStrip key="strip" plan={plan} anchors={anchors} xs={xs} offset={offset} drivingRef={drivingRef} onClose={() => onOpenChange(false)} />
        )}
      </AnimatePresence>

      <button
        type="button"
        onClick={() => onOpenChange(!open)}
        aria-label={open ? 'Snel scrollen sluiten' : 'Snel scrollen'}
        style={{
          position: 'absolute',
          left: '50%',
          bottom: `calc(env(safe-area-inset-bottom, 0px) + ${STRIP_BOTTOM + STRIP_HEIGHT / 2 - BUTTON_SIZE / 2}px)`,
          transform: `translateX(-50%) scale(${open ? 0.6 : 1})`,
          width: BUTTON_SIZE,
          height: BUTTON_SIZE,
          borderRadius: '50%',
          border: 'none',
          background: 'rgba(0,0,0,.5)',
          color: '#fff',
          display: 'flex',
          alignItems: 'center',
          justifyContent: 'center',
          cursor: 'pointer',
          opacity: open ? 0 : 1,
          pointerEvents: open ? 'none' : 'auto',
          transition: `opacity ${OPEN_MS * 0.6}ms ease-out, transform ${OPEN_MS}ms cubic-bezier(.22,1,.36,1)`,
          // Opening: out of the way at once. Closing: back only as the frames
          // finish folding into it, not on top of the centre frame mid-fold.
          transitionDelay: open ? '0ms' : `${CLOSE_MS * 0.6}ms`,
        }}
      >
        <StripIcon />
      </button>
    </div>
  )
}

type Gesture = {
  id: number
  x0: number
  y0: number
  offset0: number
  mode: 'pending' | 'scrub' | 'dismiss'
  samples: { t: number; x: number; y: number }[]
}

function OpenStrip({
  plan,
  anchors,
  xs,
  offset,
  drivingRef,
  onClose,
}: {
  plan: PlanEntry[]
  anchors: number[]
  xs: number[]
  offset: MotionValue<number>
  drivingRef: React.RefObject<boolean>
  onClose: () => void
}) {
  const trackRef = useRef<HTMLDivElement | null>(null)
  const dismissY = useMotionValue(0)
  const anim = useRef<AnimationPlaybackControls | null>(null)
  const gesture = useRef<Gesture | null>(null)

  // --- which frames are mounted -----------------------------------------
  // Only those near the playhead: a long Memory has hundreds of Media Items.
  const reach = Math.ceil((window.innerWidth * TRACK_WIDTH) / 200 / (FRAME + GAP)) + 2
  const [centre, setCentre] = useState(() => nearestIndex(offset.get(), xs))
  useMotionValueEvent(offset, 'change', (v) => {
    const c = nearestIndex(v, xs)
    if (c !== centre) setCentre(c)
  })
  // Each frame's unfold rank is fixed at the moment of opening; a frame that
  // scrolls into view later just appears — it doesn't unfold on its own.
  const [openCentre] = useState(centre)
  const [settled, setSettled] = useState(false)
  useEffect(() => {
    const id = setTimeout(() => setSettled(true), OPEN_MS + reach * OPEN_STAGGER_MS)
    return () => clearTimeout(id)
  }, [reach])

  // --- Story <- strip ----------------------------------------------------
  useMotionValueEvent(offset, 'change', (v) => {
    if (drivingRef.current) setScrollProgress(offsetToProgress(v, anchors, xs))
  })

  const release = () => {
    // Two rAFs: let the 'scroll' events our own last setScrollProgress
    // caused arrive while still driving, so they don't bounce back into
    // offset as a "follow".
    requestAnimationFrame(() => requestAnimationFrame(() => (drivingRef.current = false)))
  }

  // A real scroll on the photo while a snap is still settling: the person
  // took over, so the snap yields instead of fighting their finger.
  useEffect(() => {
    const onScroll = () => {
      if (!drivingRef.current || !anim.current || gesture.current) return
      const max = document.documentElement.scrollHeight - window.innerHeight
      const expected = offsetToProgress(offset.get(), anchors, xs) * max
      if (Math.abs(window.scrollY - expected) > 3) {
        anim.current.stop()
        anim.current = null
        drivingRef.current = false
      }
    }
    window.addEventListener('scroll', onScroll, { passive: true })
    return () => window.removeEventListener('scroll', onScroll)
  }, [drivingRef, offset, anchors, xs])

  const glideTo = (target: number, velocity?: number) => {
    anim.current?.stop()
    drivingRef.current = true
    const done = () => {
      anim.current = null
      release()
    }
    anim.current = animate(
      offset,
      target,
      velocity === undefined
        ? { duration: TAP_GLIDE_MS / 1000, ease: EASE_OUT, onComplete: done }
        : { type: 'spring', velocity, ...SNAP_SPRING, onComplete: done },
    )
  }

  // --- gestures ----------------------------------------------------------
  const lo = xs[0] ?? 0
  const hi = xs[xs.length - 1] ?? 0
  const rubber = (v: number) => (v < lo ? lo - (lo - v) * RUBBER : v > hi ? hi + (v - hi) * RUBBER : v)

  const onPointerDown = (e: React.PointerEvent) => {
    e.currentTarget.setPointerCapture?.(e.pointerId)
    anim.current?.stop()
    anim.current = null
    drivingRef.current = true
    gesture.current = { id: e.pointerId, x0: e.clientX, y0: e.clientY, offset0: offset.get(), mode: 'pending', samples: [{ t: e.timeStamp, x: e.clientX, y: e.clientY }] }
  }

  const onPointerMove = (e: React.PointerEvent) => {
    const g = gesture.current
    if (!g || g.id !== e.pointerId) return
    const dx = e.clientX - g.x0
    const dy = e.clientY - g.y0
    g.samples.push({ t: e.timeStamp, x: e.clientX, y: e.clientY })
    if (g.samples.length > 8) g.samples.shift()
    if (g.mode === 'pending' && Math.hypot(dx, dy) > DIRECTION_LOCK_PX) g.mode = Math.abs(dy) > Math.abs(dx) ? 'dismiss' : 'scrub'
    if (g.mode === 'scrub') offset.set(rubber(g.offset0 - dx))
    if (g.mode === 'dismiss') dismissY.set(dy > 0 ? dy : dy * 0.2)
  }

  const onPointerUp = (e: React.PointerEvent) => {
    const g = gesture.current
    if (!g || g.id !== e.pointerId) return
    gesture.current = null
    const dx = e.clientX - g.x0
    const dy = e.clientY - g.y0

    if (g.mode === 'scrub') {
      const v = -velocityOf(g, 'x', e.timeStamp) // the strip moves against the finger
      const projected = Math.min(hi, Math.max(lo, offset.get() + v * PROJECTION))
      glideTo(xs[nearestIndex(projected, xs)], v)
      return
    }

    if (g.mode === 'dismiss') {
      release()
      if (dy > DISMISS_PX || velocityOf(g, 'y', e.timeStamp) > DISMISS_VELOCITY) {
        animate(dismissY, dismissY.get() + 40, { duration: 0.15, ease: 'easeOut' })
        onClose()
      } else {
        animate(dismissY, 0, { type: 'spring', stiffness: 600, damping: 40 })
      }
      return
    }

    // A tap: glide the tapped frame to the playhead.
    if (Math.hypot(dx, dy) <= TAP_SLOP_PX && trackRef.current) {
      const rect = trackRef.current.getBoundingClientRect()
      const local = e.clientX - (rect.left + rect.width / 2)
      // Neighbours sit pushed out by half the centre frame's growth.
      const pushed = MAGNIFY_EXTRA / 2
      const i = nearestIndex(offset.get() + (Math.abs(local) > pushed ? local - Math.sign(local) * pushed : 0), xs)
      if (xs[i] !== offset.get()) {
        glideTo(xs[i])
        return
      }
    }
    release()
  }

  const onPointerCancel = (e: React.PointerEvent) => {
    const g = gesture.current
    if (!g || g.id !== e.pointerId) return
    gesture.current = null
    if (g.mode === 'scrub') {
      glideTo(xs[nearestIndex(offset.get(), xs)])
    } else {
      animate(dismissY, 0, { type: 'spring', stiffness: 600, damping: 40 })
      release()
    }
  }

  // --- render ------------------------------------------------------------
  const from = Math.max(0, centre - reach)
  const to = Math.min(plan.length - 1, centre + reach)
  const mask = `linear-gradient(to right, transparent 0%, #000 ${EDGE_FADE}%, #000 ${100 - EDGE_FADE}%, transparent 100%)`

  const panel: Variants = {
    closed: { opacity: 0, y: 28 },
    open: { opacity: 1, y: 0, transition: { duration: OPEN_MS / 1000, ease: EASE_OUT } },
    exit: { opacity: 0, y: 20, transition: { duration: CLOSE_MS / 1000, ease: 'easeIn', delay: (reach * CLOSE_STAGGER_MS) / 2000 } },
  }

  return (
    <motion.div variants={panel} initial="closed" animate="open" exit="exit" style={{ position: 'absolute', left: 0, right: 0, bottom: 0 }}>
      {/* Legibility over a bright photo — a gradient, never a backdrop blur (ui-polish-taste). */}
      <div
        style={{
          position: 'absolute',
          left: 0,
          right: 0,
          bottom: 0,
          height: `calc(env(safe-area-inset-bottom, 0px) + ${STRIP_HEIGHT + 70}px)`,
          background: `linear-gradient(to top, rgba(0,0,0,${SCRIM}), rgba(0,0,0,0))`,
        }}
      />
      <motion.div style={{ y: dismissY }}>
        <div
          ref={trackRef}
          data-testid="film-strip"
          onPointerDown={onPointerDown}
          onPointerMove={onPointerMove}
          onPointerUp={onPointerUp}
          onPointerCancel={onPointerCancel}
          style={{
            position: 'absolute',
            left: '50%',
            bottom: `calc(env(safe-area-inset-bottom, 0px) + ${STRIP_BOTTOM}px)`,
            width: `${TRACK_WIDTH}vw`,
            height: STRIP_HEIGHT,
            transform: 'translateX(-50%)',
            pointerEvents: 'auto',
            // This control owns every drag on it: horizontal scrubs, vertical dismisses.
            touchAction: 'none',
            WebkitMaskImage: mask,
            maskImage: mask,
            cursor: 'grab',
          }}
        >
          {plan.slice(from, to + 1).map((entry, k) => {
            const i = from + k
            return (
              <Frame
                key={entry.b.item.id}
                entry={entry}
                x={xs[i]}
                offset={offset}
                rank={Math.min(reach, Math.abs(i - openCentre))}
                maxRank={reach}
                unfold={!settled}
              />
            )
          })}
        </div>
      </motion.div>
    </motion.div>
  )
}

function velocityOf(g: Gesture, axis: 'x' | 'y', now: number): number {
  const recent = g.samples.filter((s) => now - s.t < 100)
  if (recent.length < 2) return 0
  const a = recent[0]
  const b = recent[recent.length - 1]
  const dt = (b.t - a.t) / 1000
  return dt > 0 ? (b[axis] - a[axis]) / dt : 0
}

function Frame({
  entry,
  x,
  offset,
  rank,
  maxRank,
  unfold,
}: {
  entry: PlanEntry
  x: number
  offset: MotionValue<number>
  rank: number
  maxRank: number
  unfold: boolean
}) {
  // 1 under the playhead, 0 a whole frame away or further.
  const nearness = useTransform(offset, (o) => Math.max(0, 1 - Math.abs(x - o) / MAGNIFY_REACH))
  // Neighbours move aside by half the centre frame's growth, so the enlarged
  // frame never overlaps them — continuously, so nothing jumps while scrubbing.
  const tx = useTransform(offset, (o) => {
    const d = x - o
    const k = Math.max(0, 1 - Math.abs(d) / MAGNIFY_REACH)
    return d + Math.sign(d) * (MAGNIFY_EXTRA / 2) * (1 - k)
  })
  const scale = useTransform(nearness, (k) => 1 + (CENTRE_SCALE - 1) * k)
  const zIndex = useTransform(nearness, (k) => (k > 0.5 ? 2 : 1))

  // Folded: stacked on the playhead, small, invisible. It unfolds from the
  // centre outward and folds back outermost first.
  const fold: Variants = {
    closed: () => ({ x: -tx.get(), scale: 0.5, opacity: 0 }),
    open: { x: 0, scale: 1, opacity: 1, transition: { duration: OPEN_MS / 1000, ease: EASE_OUT, delay: (rank * OPEN_STAGGER_MS) / 1000 } },
    exit: () => ({
      x: -tx.get(),
      scale: 0.5,
      opacity: 0,
      transition: { duration: CLOSE_MS / 1000, ease: 'easeIn', delay: ((maxRank - rank) * CLOSE_STAGGER_MS) / 1000 },
    }),
  }

  const { item } = entry.b

  return (
    <motion.div
      style={{
        position: 'absolute',
        left: '50%',
        top: '50%',
        width: FRAME,
        height: FRAME,
        marginLeft: -FRAME / 2,
        marginTop: -FRAME / 2,
        x: tx,
        scale,
        zIndex,
      }}
    >
      {/* Its own initial label makes this a controlling component, so it must name animate and exit itself. */}
      <motion.div variants={fold} initial={unfold ? 'closed' : false} animate="open" exit="exit" style={{ width: '100%', height: '100%', position: 'relative' }}>
        <div style={{ width: '100%', height: '100%', borderRadius: RADIUS, overflow: 'hidden', background: '#0a0d14', boxShadow: '0 2px 10px rgba(0,0,0,.45)' }}>
          {/* No strip image (not backfilled yet, or a video indexed without
              ffmpeg): the dark tile, never the full-size image. */}
          {item.stripImage && (
            <img
              src={item.stripImage}
              alt=""
              draggable={false}
              decoding="async"
              style={{ width: '100%', height: '100%', objectFit: 'cover', display: 'block', pointerEvents: 'none', userSelect: 'none' }}
            />
          )}
          {item.type === 'video' && <VideoBadge large={!item.stripImage} />}
        </div>
        {/* The playhead: the existing pin ring and glow, on whichever frame is under it. */}
        <motion.div
          style={{
            position: 'absolute',
            inset: 0,
            borderRadius: RADIUS,
            border: '2px solid #fff',
            boxShadow: `0 0 14px ${PIN_GLOW}`,
            opacity: nearness,
            pointerEvents: 'none',
          }}
        />
      </motion.div>
    </motion.div>
  )
}

function VideoBadge({ large }: { large: boolean }) {
  const size = large ? 22 : 12
  return (
    <svg
      width={size}
      height={size}
      viewBox="0 0 24 24"
      aria-hidden
      style={{
        position: 'absolute',
        ...(large ? { left: '50%', top: '50%', transform: 'translate(-50%, -50%)' } : { left: 5, bottom: 5 }),
        filter: 'drop-shadow(0 1px 2px rgba(0,0,0,.6))',
      }}
    >
      <path d="M7 4.5v15l13-7.5z" fill="#fff" />
    </svg>
  )
}

function StripIcon() {
  return (
    <svg width={18} height={18} viewBox="0 0 24 24" fill="none" stroke="currentColor" strokeWidth="2" strokeLinecap="round" strokeLinejoin="round" aria-hidden>
      <rect x="2" y="7" width="5" height="10" rx="1" />
      <rect x="9.5" y="5.5" width="5" height="13" rx="1" />
      <rect x="17" y="7" width="5" height="10" rx="1" />
    </svg>
  )
}
