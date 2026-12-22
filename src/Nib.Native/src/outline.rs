//! Joins the many small figures of a stroke run into a few outlines and hands them to Direct2D as finished paths.
//! `Merger` is a line-for-line port of OutlineMerger.cs, which stays as the fallback and explains the method:
//! change both together (NativeParityTests compares them).

use crate::region_fill::InkPoint;
use crate::stroke_geom::*;
use std::cell::RefCell;
use std::ffi::c_void;
use std::ptr::null_mut;

#[repr(C)]
#[derive(Clone, Copy, PartialEq, Default)]
struct V {
    x: f32,
    y: f32,
}

#[inline(always)]
fn v(x: f32, y: f32) -> V {
    V { x, y }
}

#[inline(always)]
fn sub(a: V, b: V) -> V {
    v(a.x - b.x, a.y - b.y)
}

#[inline(always)]
fn cross(u: V, w: V) -> f32 {
    u.x * w.y - u.y * w.x
}

#[inline(always)]
fn dist2(a: V, b: V) -> f32 {
    let d = sub(a, b);
    d.x * d.x + d.y * d.y
}

#[inline(always)]
fn dist(a: V, b: V) -> f32 {
    dist2(a, b).sqrt()
}

/// The point is on the outer side of an edge of a positively oriented figure.
#[inline(always)]
fn outside(from: V, to: V, p: V) -> bool {
    cross(sub(to, from), sub(p, from)) < 0.0
}

#[inline(always)]
fn inside(a: V, d: V, c: V, b: V, p: V) -> bool {
    !outside(a, d, p) && !outside(d, c, p) && !outside(c, b, p) && !outside(b, a, p)
}

/// How far outside of the edge the point is, in page units (negative: inside).
#[inline(always)]
fn beyond(from: V, to: V, p: V) -> f32 {
    let length = dist(from, to);
    if length < 1e-6 { 0.0 } else { -cross(sub(to, from), sub(p, from)) / length }
}

const ARC_TOLERANCE: f32 = 0.02;
const OPEN_JOINT: f32 = 0.04;
const SAME: f32 = 1e-4;
const SLACK: f32 = 0.02;
const REACH: usize = 12;

#[derive(Clone, Copy)]
struct Quad {
    a: V,
    d: V,
    c: V,
    b: V,
}

impl Quad {
    #[inline(always)]
    fn covers(&self, p: V) -> bool {
        beyond(self.a, self.d, p) <= SLACK
            && beyond(self.d, self.c, p) <= SLACK
            && beyond(self.c, self.b, p) <= SLACK
            && beyond(self.b, self.a, p) <= SLACK
    }
}

fn covers(polygon: &[V], p: V) -> bool {
    let n = polygon.len();
    (0..n).all(|i| beyond(polygon[i], polygon[if i + 1 == n { 0 } else { i + 1 }], p) <= SLACK)
}

#[inline(always)]
fn add(side: &mut Vec<V>, p: V) {
    if side.last() != Some(&p) {
        side.push(p);
    }
}

/// Takes the joined outlines of a run.
trait Out {
    /// A closed figure: the points of `first`, then those of `rest`.
    fn figure(&mut self, first: &[V], rest: &[V]);
    fn circle(&mut self, center: V, radius: f32);
}

/// Left-out footprint: its points in `left_out`, and the quad it lies before.
#[derive(Clone, Copy)]
struct LeftOut {
    first: usize,
    count: usize,
    quad: usize,
}

#[derive(Default)]
struct Nib {
    points: Vec<V>,
    is_circle: bool,
    center: V,
    radius: f32,
}

impl Nib {
    fn has(&self, p: V) -> bool {
        if self.is_circle { (dist(p, self.center) - self.radius).abs() <= 2e-3 } else { self.points.contains(&p) }
    }

    /// The footprint's edge between two of its points in the positive direction, without the points themselves.
    fn arc(&self, from: V, to: V, into: &mut Vec<V>) {
        if !self.is_circle {
            let n = self.points.len();
            let (Some(i), Some(end)) = (self.points.iter().position(|q| *q == from), self.points.iter().position(|q| *q == to)) else {
                return;
            };
            let mut k = (i + 1) % n;
            while k != end && i != end {
                add(into, self.points[k]);
                k = (k + 1) % n;
            }
            return;
        }
        let angle = |p: V| (p.y - self.center.y).atan2(p.x - self.center.x);
        let start = angle(from);
        let mut sweep = angle(to) - start;
        if sweep < 0.0 {
            sweep += 2.0 * std::f32::consts::PI;
        }
        let step = if self.radius <= ARC_TOLERANCE { 1.5 } else { 2.0 * (1.0 - ARC_TOLERANCE / self.radius).acos() };
        let steps = ((sweep / step.min(1.0)).ceil() as i32).max(1);
        for k in 1..steps {
            let (s, c) = (start + sweep * k as f32 / steps as f32).sin_cos();
            add(into, v(self.center.x + self.radius * c, self.center.y + self.radius * s));
        }
    }
}

#[derive(Default)]
struct Merger {
    figure: Vec<V>,
    right: Vec<V>,
    left: Vec<V>,
    chain: bool,
    last: Option<Quad>,
    quads: Vec<Quad>,
    left_out: Vec<V>,
    left_out_at: Vec<LeftOut>,
    ends: Vec<V>,
    start_count: usize,
    nib: Nib,
    has_nib: bool,
    whole: bool,
}

impl Merger {
    fn begin(&mut self) {
        self.figure.clear();
        self.clear_nib();
        self.clear_chain();
        self.whole = false;
    }

    fn finish<O: Out>(&mut self, out: &mut O) {
        if self.chain {
            if self.at_chain_end() {
                self.cap();
                self.has_nib = false;
            }
            self.flush_chain(out);
        }
        self.flush_nib(out);
    }

    fn add_circle<O: Out>(&mut self, cx: f32, cy: f32, r: f32, out: &mut O) {
        self.take_nib(out);
        self.nib.center = v(cx, cy);
        self.nib.radius = r;
        self.nib.is_circle = true;
        self.has_nib = true;
    }

    fn end_figure<O: Out>(&mut self, out: &mut O) {
        if self.figure.len() == 4 && (self.has_nib || self.chain) && self.try_quad(out) {
            return;
        }
        self.take_nib(out);
        self.nib.points.extend_from_slice(&self.figure);
        self.nib.is_circle = false;
        self.has_nib = true;
    }

    /// The footprint in hand touches both ends of the chain's last quad.
    fn at_chain_end(&self) -> bool {
        self.has_nib && self.last.is_some_and(|q| self.nib.has(q.c) && self.nib.has(q.b))
    }

    /// Makes room for the next footprint.
    fn take_nib<O: Out>(&mut self, out: &mut O) {
        if !self.has_nib {
            return;
        }
        if self.chain {
            if self.at_chain_end() {
                self.cap();
                self.clear_nib();
                self.flush_chain(out);
                return;
            }
            self.flush_chain(out);
        }
        self.flush_nib(out);
    }

    fn try_quad<O: Out>(&mut self, out: &mut O) -> bool {
        let q = Quad { a: self.figure[0], d: self.figure[1], c: self.figure[2], b: self.figure[3] };
        if self.chain
            && let Some(p) = self.last
        {
            let on = self.at_chain_end() && self.nib.has(q.a) && self.nib.has(q.d);
            let (u, w) = (sub(p.c, p.b), sub(q.d, q.a));
            let onward = u.x * w.x + u.y * w.y > 0.0;
            let near = |s: V, t: V| dist2(s, t) <= OPEN_JOINT * OPEN_JOINT;
            let joins = if on {
                side(&p, &q, p.c, q.d) && side(&p, &q, p.b, q.a)
            } else {
                !self.has_nib && near(p.c, q.d) && near(p.b, q.a)
            };
            if onward && joins {
                if on {
                    if outside(p.c, p.b, q.d) {
                        self.nib.arc(p.c, q.d, &mut self.right);
                    }
                    if outside(p.c, p.b, q.a) {
                        let first = self.left.len();
                        self.nib.arc(q.a, p.b, &mut self.left);
                        self.left[first..].reverse();
                    }
                    if !self.nib.is_circle {
                        self.leave_out(self.quads.len());
                    }
                }
                self.clear_nib();
                self.extend(q);
                return true;
            }
            self.flush_chain(out);
            if !self.has_nib {
                self.chain = true;
                self.extend(q);
                return true;
            }
        }
        if !self.nib.has(q.a) || !self.nib.has(q.d) || outside(q.a, q.d, q.c) || outside(q.a, q.d, q.b) {
            return false;
        }
        if self.whole {
            self.emit_nib(out);
        } else {
            self.nib.arc(q.a, q.d, &mut self.right);
            if !self.nib.is_circle {
                self.leave_out(0);
                self.ends.extend_from_slice(&self.nib.points);
                self.start_count = self.nib.points.len();
            }
        }
        self.whole = false;
        self.clear_nib();
        self.chain = true;
        self.extend(q);
        true
    }

    fn leave_out(&mut self, quad: usize) {
        self.left_out_at.push(LeftOut { first: self.left_out.len(), count: self.nib.points.len(), quad });
        self.left_out.extend_from_slice(&self.nib.points);
    }

    /// The footprint's far side closes the chain.
    fn cap(&mut self) {
        let Some(q) = self.last else { return };
        self.nib.arc(q.c, q.b, &mut self.right);
        if !self.nib.is_circle {
            self.leave_out(self.quads.len());
            self.ends.extend_from_slice(&self.nib.points);
        }
    }

    #[inline(always)]
    fn extend(&mut self, q: Quad) {
        add(&mut self.right, q.d);
        add(&mut self.right, q.c);
        add(&mut self.left, q.a);
        add(&mut self.left, q.b);
        self.last = Some(q);
        self.quads.push(q);
    }

    fn flush_chain<O: Out>(&mut self, out: &mut O) {
        if self.chain && self.right.len() + self.left.len() >= 3 {
            self.left.reverse();
            out.figure(&self.right, &self.left);
            for l in &self.left_out_at {
                let points = &self.left_out[l.first..l.first + l.count];
                if self.sticks_out(points, l.quad) {
                    out.figure(points, &[]);
                }
            }
        }
        self.clear_chain();
        self.whole = self.has_nib;
    }

    fn clear_chain(&mut self) {
        self.right.clear();
        self.left.clear();
        self.quads.clear();
        self.left_out.clear();
        self.left_out_at.clear();
        self.ends.clear();
        self.start_count = 0;
        self.last = None;
        self.chain = false;
    }

    fn clear_nib(&mut self) {
        self.nib.points.clear();
        self.has_nib = false;
    }

    fn sticks_out(&self, points: &[V], quad: usize) -> bool {
        let n = points.len();
        (0..n).any(|k| {
            let (p, e) = (points[k], points[if k + 1 == n { 0 } else { k + 1 }]);
            !self.covered(p, quad) || !self.covered(v((p.x + e.x) * 0.5, (p.y + e.y) * 0.5), quad)
        })
    }

    fn covered(&self, p: V, quad: usize) -> bool {
        let quads = &self.quads[..];
        let n = quads.len();
        let ahead = quad == 0 || beyond(quads[quad - 1].c, quads[quad - 1].b, p) >= -SLACK;
        let behind = quad == n || beyond(quads[quad].a, quads[quad].d, p) >= -SLACK;
        if ahead && behind {
            return true;
        }
        for r in 0..REACH {
            if quad + r < n && quads[quad + r].covers(p) || quad > r && quads[quad - 1 - r].covers(p) {
                return true;
            }
        }
        if quad > 0
            && quad <= REACH
            && self.start_count > 0
            && beyond(quads[0].a, quads[0].d, p) >= -SLACK
            && covers(&self.ends[..self.start_count], p)
        {
            return true;
        }
        quad < n
            && n - quad <= REACH
            && self.ends.len() > self.start_count
            && beyond(quads[n - 1].c, quads[n - 1].b, p) >= -SLACK
            && covers(&self.ends[self.start_count..], p)
    }

    fn flush_nib<O: Out>(&mut self, out: &mut O) {
        if self.has_nib {
            self.emit_nib(out);
        }
        self.whole = false;
        self.clear_nib();
    }

    fn emit_nib<O: Out>(&self, out: &mut O) {
        if self.nib.is_circle {
            out.circle(self.nib.center, self.nib.radius);
        } else {
            out.figure(&self.nib.points, &[]);
        }
    }

    /// Sends one run of `built` through the merger. `at` is the run's place in the coordinates and moves past it.
    unsafe fn run<O: Out>(&mut self, built: &NativeGeomResult, run: &NativeStrokeRun, at: &mut usize, out: &mut O) {
        self.begin();
        for i in run.cmd_start..run.cmd_start + run.cmd_count {
            unsafe {
                let c = built.coords.add(*at);
                match *built.cmds.add(i as usize) {
                    CMD_BEGIN_FIGURE => {
                        self.figure.clear();
                        self.figure.push(v(*c, *c.add(1)));
                        *at += 2;
                    }
                    CMD_LINE_TO => {
                        self.figure.push(v(*c, *c.add(1)));
                        *at += 2;
                    }
                    CMD_END_FIGURE => self.end_figure(out),
                    _ => {
                        self.add_circle(*c, *c.add(1), *c.add(2), out);
                        *at += 3;
                    }
                }
            }
        }
        self.finish(out);
    }
}

/// One side of a joint between two quads of a chain: from the end of the last one to the start of the next.
#[inline(always)]
fn side(last: &Quad, next: &Quad, end: V, start: V) -> bool {
    if dist2(end, start) <= SAME * SAME {
        return true;
    }
    if outside(last.c, last.b, start) {
        return outside(next.a, next.d, end);
    }
    inside(last.a, last.d, last.c, last.b, start) && inside(next.a, next.d, next.c, next.b, end)
}

type Com = *mut c_void;

/// The method in slot `$slot` of a COM object, as d2d1.h lists them.
macro_rules! method {
    ($object:expr, $slot:expr, fn($($arg:ty),*) $(-> $ret:ty)?) => {
        std::mem::transmute::<*const c_void, unsafe extern "system" fn(Com $(, $arg)*) $(-> $ret)?>(
            *(*($object as *const *const *const c_void)).add($slot),
        )
    };
}

const RELEASE: usize = 2;
const FACTORY_CREATE_PATH_GEOMETRY: usize = 10;
const PATH_OPEN: usize = 17;
const SINK_SET_FILL_MODE: usize = 3;
const SINK_BEGIN_FIGURE: usize = 5;
const SINK_ADD_LINES: usize = 6;
const SINK_END_FIGURE: usize = 8;
const SINK_CLOSE: usize = 9;
const SINK_ADD_ARC: usize = 14;
const FILL_MODE_WINDING: i32 = 1;
const FIGURE_BEGIN_FILLED: i32 = 0;
const FIGURE_END_CLOSED: i32 = 1;

/// D2D1_ARC_SEGMENT
#[repr(C)]
struct ArcSegment {
    point: V,
    width: f32,
    height: f32,
    rotation: f32,
    clockwise: i32,
    large: i32,
}

/// An open ID2D1GeometrySink.
struct PathWriter(Com);

impl Out for PathWriter {
    #[inline(always)]
    fn figure(&mut self, first: &[V], rest: &[V]) {
        let Some((start, first)) = first.split_first() else { return };
        unsafe {
            method!(self.0, SINK_BEGIN_FIGURE, fn(V, i32))(self.0, *start, FIGURE_BEGIN_FILLED);
            let add_lines = method!(self.0, SINK_ADD_LINES, fn(*const V, u32));
            for lines in [first, rest] {
                if !lines.is_empty() {
                    add_lines(self.0, lines.as_ptr(), lines.len() as u32);
                }
            }
            method!(self.0, SINK_END_FIGURE, fn(i32))(self.0, FIGURE_END_CLOSED);
        }
    }

    /// Two half circles, clockwise on screen: the same orientation as the figures.
    fn circle(&mut self, c: V, r: f32) {
        let half = |x: f32| ArcSegment { point: v(x, c.y), width: r, height: r, rotation: 0.0, clockwise: 1, large: 0 };
        unsafe {
            method!(self.0, SINK_BEGIN_FIGURE, fn(V, i32))(self.0, v(c.x + r, c.y), FIGURE_BEGIN_FILLED);
            let add_arc = method!(self.0, SINK_ADD_ARC, fn(*const ArcSegment));
            add_arc(self.0, &half(c.x - r));
            add_arc(self.0, &half(c.x + r));
            method!(self.0, SINK_END_FIGURE, fn(i32))(self.0, FIGURE_END_CLOSED);
        }
    }
}

/// The outlines as drawing commands, to compare with OutlineMerger.cs.
#[derive(Default)]
struct Recorder {
    cmds: Vec<u8>,
    coords: Vec<f32>,
}

impl Out for Recorder {
    fn figure(&mut self, first: &[V], rest: &[V]) {
        for (i, p) in first.iter().chain(rest).enumerate() {
            self.cmds.push(if i == 0 { CMD_BEGIN_FIGURE } else { CMD_LINE_TO });
            self.coords.extend_from_slice(&[p.x, p.y]);
        }
        self.cmds.push(CMD_END_FIGURE);
    }

    fn circle(&mut self, c: V, r: f32) {
        self.cmds.push(CMD_ADD_CIRCLE);
        self.coords.extend_from_slice(&[c.x, c.y, r]);
    }
}

#[derive(Default)]
struct Scratch {
    merger: Merger,
    paths: Vec<Com>,
    recorder: Recorder,
    runs: Vec<NativeStrokeRun>,
}

thread_local! {
    static SCRATCH: RefCell<Scratch> = RefCell::new(Scratch::default());
}

#[repr(C)]
pub struct NativePathResult {
    /// One per path.
    pub runs: *const NativeStrokeRun,
    /// ID2D1PathGeometry pointers. The caller owns them and must release each one.
    pub paths: *const *mut c_void,
    /// Below 0 when Direct2D refused, and then there is nothing to release.
    pub count: i32,
}

unsafe fn new_path(factory: Com, write: impl FnOnce(&mut PathWriter)) -> Option<Com> {
    unsafe {
        let (mut path, mut sink): (Com, Com) = (null_mut(), null_mut());
        if method!(factory, FACTORY_CREATE_PATH_GEOMETRY, fn(*mut Com) -> i32)(factory, &mut path) < 0 {
            return None;
        }
        if method!(path, PATH_OPEN, fn(*mut Com) -> i32)(path, &mut sink) < 0 {
            release(path);
            return None;
        }
        method!(sink, SINK_SET_FILL_MODE, fn(i32))(sink, FILL_MODE_WINDING);
        write(&mut PathWriter(sink));
        let closed = method!(sink, SINK_CLOSE, fn() -> i32)(sink);
        release(sink);
        if closed < 0 {
            release(path);
            return None;
        }
        Some(path)
    }
}

unsafe fn release(object: Com) {
    unsafe {
        method!(object, RELEASE, fn() -> u32)(object);
    }
}

/// Builds a stroke as one finished ID2D1PathGeometry for every run, with the ID2D1Factory `factory` (a multithreaded one, as
/// Win2D's is). The arrays of the result belong to this thread and are valid until its next call.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn nib_build_paths(
    params: *const NativePenParams,
    points: *const InkPoint,
    count: i32,
    factory: *mut c_void,
) -> NativePathResult {
    let failed = NativePathResult { runs: std::ptr::null(), paths: std::ptr::null(), count: -1 };
    if params.is_null() || points.is_null() || count <= 0 || factory.is_null() {
        return failed;
    }
    SCRATCH.with_borrow_mut(|s| unsafe {
        let built = nib_build_stroke_geometry(params, points, count);
        s.paths.clear();
        let mut at = 0;
        for i in 0..built.run_count.max(0) as usize {
            let run = &*built.runs.add(i);
            match new_path(factory, |out| s.merger.run(&built, run, &mut at, out)) {
                Some(path) => s.paths.push(path),
                None => {
                    s.paths.drain(..).for_each(|p| release(p));
                    return failed;
                }
            }
        }
        NativePathResult { runs: built.runs, paths: s.paths.as_ptr(), count: s.paths.len() as i32 }
    })
}

/// The same outlines as commands instead of Direct2D paths, for the tests.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn nib_build_joined(params: *const NativePenParams, points: *const InkPoint, count: i32) -> NativeGeomResult {
    SCRATCH.with_borrow_mut(|s| unsafe {
        let built = nib_build_stroke_geometry(params, points, count);
        s.recorder.cmds.clear();
        s.recorder.coords.clear();
        s.runs.clear();
        let mut at = 0;
        for i in 0..built.run_count.max(0) as usize {
            let run = &*built.runs.add(i);
            let start = s.recorder.cmds.len() as u32;
            s.merger.run(&built, run, &mut at, &mut s.recorder);
            s.runs.push(NativeStrokeRun { cmd_start: start, cmd_count: s.recorder.cmds.len() as u32 - start, ..*run });
        }
        NativeGeomResult {
            runs: s.runs.as_ptr(),
            run_count: s.runs.len() as i32,
            cmds: s.recorder.cmds.as_ptr(),
            cmd_count: s.recorder.cmds.len() as i32,
            coords: s.recorder.coords.as_ptr(),
            coord_count: s.recorder.coords.len() as i32,
        }
    })
}
