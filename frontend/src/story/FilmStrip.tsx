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
import { layoutFrames, nearestIndex, offsetToProgress, progressToOffset, snapAnchors } from './stripGeometry'
import { useTuning, type Tuning } from './filmstripTuning'
import type { PlanEntry } from './plan'
import { scrollProgress, setScrollProgress } from './scrollProgress'

// #81 prototype: the film strip that replaces ScrubBar (#50).
//
// One MotionValue, `offset`, is the strip's position under the fixed centre
// playhead, in layout px. While a finger (or the snap that follows it) is
// drivingRef, offset drives the Story (setScrollProgress). Otherwise the Story
// drives offset, so the strip follows a normal scroll — open or not, so it
// opens already on the right frame.

const BUTTON_SIZE = 34 // matches ScrubBar / PinChooser's NavArrow buttons
const DIRECTION_LOCK_PX = 8
const TAP_SLOP_PX = 6
const RUBBER = 0.35 // resistance past either end of the strip
const PIN_GLOW = 'rgba(120,180,255,.5)' // Globe.tsx's pin glow — an existing accent (ui-polish-taste)
const EASE_OUT: [number, number, number, number] = [0.22, 1, 0.36, 1]

export function FilmStrip({
  open,
  onOpenChange,
  plan,
}: {
  open: boolean
  onOpenChange: (open: boolean) => void
  plan: PlanEntry[]
}) {
  const t = useTuning()
  const anchors = useMemo(() => snapAnchors(plan), [plan])
  const layout = useMemo(() => layoutFrames(plan, t.frame, t.gap, t.chapterGap), [plan, t.frame, t.gap, t.chapterGap])
  const offset = useMotionValue(0)
  const drivingRef = useRef(false)

  // Keep the strip on the Story's position whenever nothing on the strip is
  // drivingRef: on mount, when the geometry changes (tuning), and on every scroll.
  useEffect(() => {
    const follow = () => {
      if (!drivingRef.current) offset.set(progressToOffset(scrollProgress(), anchors, layout.xs))
    }
    follow()
    window.addEventListener('scroll', follow, { passive: true })
    window.addEventListener('resize', follow, { passive: true })
    return () => {
      window.removeEventListener('scroll', follow)
      window.removeEventListener('resize', follow)
    }
  }, [offset, anchors, layout])

  const stripHeight = t.frame * t.centreScale + 20 // + room for the playhead's glow
  const bottom = 'calc(env(safe-area-inset-bottom, 0px) + 12px)'

  return (
    <div style={{ position: 'fixed', left: 0, right: 0, bottom: 0, zIndex: 25, pointerEvents: 'none' }}>
      <AnimatePresence>
        {open && (
          <OpenStrip
            key="strip"
            plan={plan}
            anchors={anchors}
            xs={layout.xs}
            offset={offset}
            drivingRef={drivingRef}
            t={t}
            stripHeight={stripHeight}
            bottom={bottom}
            onClose={() => onOpenChange(false)}
          />
        )}
      </AnimatePresence>

      <button
        type="button"
        onClick={() => onOpenChange(!open)}
        aria-label={open ? 'Snel scrollen sluiten' : 'Snel scrollen'}
        style={{
          position: 'absolute',
          left: '50%',
          bottom: `calc(env(safe-area-inset-bottom, 0px) + ${12 + stripHeight / 2 - BUTTON_SIZE / 2}px)`,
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
          transition: `opacity ${t.openMs * 0.6}ms ease-out, transform ${t.openMs}ms cubic-bezier(.22,1,.36,1)`,
          // Opening: out of the way at once. Closing: back only as the frames
          // finish folding into it, not on top of the centre frame mid-fold.
          transitionDelay: open ? '0ms' : `${t.closeMs * 0.6}ms`,
        }}
      >
        <StripIcon />
      </button>
    </div>
  )
}

function OpenStrip({
  plan,
  anchors,
  xs,
  offset,
  drivingRef,
  t,
  stripHeight,
  bottom,
  onClose,
}: {
  plan: PlanEntry[]
  anchors: number[]
  xs: number[]
  offset: MotionValue<number>
  drivingRef: React.RefObject<boolean>
  t: Tuning
  stripHeight: number
  bottom: string
  onClose: () => void
}) {
  const trackRef = useRef<HTMLDivElement | null>(null)
  const dismissY = useMotionValue(0)
  const anim = useRef<AnimationPlaybackControls | null>(null)

  // --- which frames are mounted -----------------------------------------
  const halfWidth = (window.innerWidth * t.trackWidth) / 200
  const reach = Math.ceil(halfWidth / (t.frame + t.gap)) + 2
  const [centre, setCentre] = useState(() => nearestIndex(offset.get(), xs))
  useMotionValueEvent(offset, 'change', (v) => {
    const c = nearestIndex(v, xs)
    if (c !== centre) setCentre(c)
  })
  // The rank each frame unfolds with is fixed at the moment of opening — a
  // frame that scrolls into view later just appears, it doesn't unfold.
  const [openCentre] = useState(centre)
  const [settled, setSettled] = useState(false)
  useEffect(() => {
    const id = setTimeout(() => setSettled(true), t.openMs + reach * t.stagger)
    return () => clearTimeout(id)
  }, [t.openMs, t.stagger, reach])

  // --- Story <- strip ----------------------------------------------------
  const drive = (v: number) => {
    if (drivingRef.current) setScrollProgress(offsetToProgress(v, anchors, xs))
  }
  useMotionValueEvent(offset, 'change', drive)

  const release = () => {
    // Two rAFs, as in ScrubBar: let the 'scroll' events our own last
    // setScrollProgress caused arrive while still drivingRef, so they don't
    // bounce back into offset as a "follow".
    requestAnimationFrame(() => requestAnimationFrame(() => (drivingRef.current = false)))
  }

  // --- gestures ----------------------------------------------------------
  type Gesture = {
    id: number
    x0: number
    y0: number
    offset0: number
    mode: 'pending' | 'scrub' | 'dismiss'
    samples: { t: number; x: number; y: number }[]
  }
  const gesture = useRef<Gesture | null>(null)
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
  })

  const glideTo = (target: number, velocity?: number) => {
    anim.current?.stop()
    drivingRef.current = true
    anim.current = animate(
      offset,
      target,
      velocity === undefined
        ? { duration: t.tapGlideMs / 1000, ease: EASE_OUT, onComplete: done }
        : { type: 'spring', velocity, stiffness: t.stiffness, damping: t.damping, onComplete: done },
    )
    function done() {
      anim.current = null
      release()
    }
  }

  const lo = xs[0] ?? 0
  const hi = xs[xs.length - 1] ?? 0
  const rubber = (v: number) => (v < lo ? lo - (lo - v) * RUBBER : v > hi ? hi + (v - hi) * RUBBER : v)

  const onPointerDown = (e: React.PointerEvent) => {
    e.currentTarget.setPointerCapture(e.pointerId)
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

  const velocityOf = (g: Gesture, axis: 'x' | 'y', now: number) => {
    const recent = g.samples.filter((s) => now - s.t < 100)
    if (recent.length < 2) return 0
    const a = recent[0]
    const b = recent[recent.length - 1]
    const dt = (b.t - a.t) / 1000
    return dt > 0 ? (b[axis] - a[axis]) / dt : 0
  }

  const onPointerUp = (e: React.PointerEvent) => {
    const g = gesture.current
    if (!g || g.id !== e.pointerId) return
    gesture.current = null
    const dx = e.clientX - g.x0
    const dy = e.clientY - g.y0

    if (g.mode === 'scrub') {
      const v = -velocityOf(g, 'x', e.timeStamp) // offset moves against the finger
      const projected = Math.min(hi, Math.max(lo, offset.get() + v * t.projection))
      glideTo(xs[nearestIndex(projected, xs)], v)
      return
    }

    if (g.mode === 'dismiss') {
      const vy = velocityOf(g, 'y', e.timeStamp)
      release()
      if (dy > t.dismissPx || vy > 600) {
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
      const extra = (t.frame * (t.centreScale - 1)) / 2 // neighbours sit pushed out by this
      const layoutX = offset.get() + (Math.abs(local) > extra ? local - Math.sign(local) * extra : 0)
      const i = nearestIndex(layoutX, xs)
      if (xs[i] !== offset.get()) glideTo(xs[i])
      else release()
      return
    }
    release()
  }

  const onPointerCancel = (e: React.PointerEvent) => {
    if (gesture.current?.id !== e.pointerId) return
    const g = gesture.current
    gesture.current = null
    if (g.mode === 'scrub') glideTo(xs[nearestIndex(offset.get(), xs)])
    else {
      animate(dismissY, 0, { type: 'spring', stiffness: 600, damping: 40 })
      release()
    }
  }

  // --- render ------------------------------------------------------------
  const from = Math.max(0, centre - reach)
  const to = Math.min(plan.length - 1, centre + reach)
  const maxRank = reach
  const fade = t.edgeFade
  const mask = `linear-gradient(to right, transparent 0%, #000 ${fade}%, #000 ${100 - fade}%, transparent 100%)`

  const panel: Variants = {
    closed: { opacity: 0, y: 28 },
    open: { opacity: 1, y: 0, transition: { duration: t.openMs / 1000, ease: EASE_OUT } },
    exit: { opacity: 0, y: 20, transition: { duration: t.closeMs / 1000, ease: 'easeIn', delay: (maxRank * t.closeStagger) / 1000 / 2 } },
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
          height: `calc(env(safe-area-inset-bottom, 0px) + ${stripHeight + 70}px)`,
          background: `linear-gradient(to top, rgba(0,0,0,${t.scrim}), rgba(0,0,0,0))`,
        }}
      />
      <motion.div style={{ y: dismissY }}>
        <div
          ref={trackRef}
          onPointerDown={onPointerDown}
          onPointerMove={onPointerMove}
          onPointerUp={onPointerUp}
          onPointerCancel={onPointerCancel}
          style={{
            position: 'absolute',
            left: '50%',
            bottom,
            width: `${t.trackWidth}vw`,
            height: stripHeight,
            transform: 'translateX(-50%)',
            pointerEvents: 'auto',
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
                t={t}
                rank={Math.min(maxRank, Math.abs(i - openCentre))}
                maxRank={maxRank}
                unfold={!settled}
              />
            )
          })}
        </div>
      </motion.div>
    </motion.div>
  )
}

function Frame({
  entry,
  x,
  offset,
  t,
  rank,
  maxRank,
  unfold,
}: {
  entry: PlanEntry
  x: number
  offset: MotionValue<number>
  t: Tuning
  rank: number
  maxRank: number
  unfold: boolean
}) {
  const reach = t.frame + t.gap // how far from the playhead the magnification reaches
  const extra = t.frame * (t.centreScale - 1)
  // 1 under the playhead, 0 a whole frame away or further.
  const nearness = useTransform(offset, (o) => Math.max(0, 1 - Math.abs(x - o) / reach))
  // Neighbours move aside by half the centre frame's growth, so the enlarged
  // frame never overlaps them — continuous, so nothing jumps while scrubbing.
  const tx = useTransform(offset, (o) => {
    const d = x - o
    const k = Math.max(0, 1 - Math.abs(d) / reach)
    return d + Math.sign(d) * (extra / 2) * (1 - k)
  })
  const scale = useTransform(nearness, (k) => 1 + (t.centreScale - 1) * k)
  const zIndex = useTransform(nearness, (k) => (k > 0.5 ? 2 : 1))

  const fold: Variants = {
    // Folded: stacked on the playhead, small, invisible.
    closed: () => ({ x: -tx.get(), scale: 0.5, opacity: 0 }),
    open: { x: 0, scale: 1, opacity: 1, transition: { duration: t.openMs / 1000, ease: EASE_OUT, delay: (rank * t.stagger) / 1000 } },
    exit: () => ({
      x: -tx.get(),
      scale: 0.5,
      opacity: 0,
      transition: { duration: t.closeMs / 1000, ease: 'easeIn', delay: ((maxRank - rank) * t.closeStagger) / 1000 },
    }),
  }

  const { item } = entry.b
  const src = item.stripImage ?? null

  return (
    <motion.div
      style={{
        position: 'absolute',
        left: '50%',
        top: '50%',
        width: t.frame,
        height: t.frame,
        marginLeft: -t.frame / 2,
        marginTop: -t.frame / 2,
        x: tx,
        scale,
        zIndex,
      }}
    >
      <motion.div variants={fold} initial={unfold ? 'closed' : false} animate="open" exit="exit" style={{ width: '100%', height: '100%', position: 'relative' }}>
        <div
          style={{
            width: '100%',
            height: '100%',
            borderRadius: t.radius,
            overflow: 'hidden',
            background: '#0a0d14',
            boxShadow: '0 2px 10px rgba(0,0,0,.45)',
          }}
        >
          {src && (
            <img
              src={src}
              alt=""
              draggable={false}
              decoding="async"
              style={{ width: '100%', height: '100%', objectFit: 'cover', display: 'block', pointerEvents: 'none', userSelect: 'none' }}
            />
          )}
          {item.type === 'video' && <VideoBadge large={!src} />}
        </div>
        {/* The playhead: the existing pin ring + glow, on whichever frame is under it. */}
        <motion.div
          style={{
            position: 'absolute',
            inset: 0,
            borderRadius: t.radius,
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
