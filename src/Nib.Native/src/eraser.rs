use std::cell::RefCell;

use crate::region_fill::InkPoint;

#[repr(C)]
#[derive(Clone, Copy)]
pub struct NativeCutPiece {
    pub start: i32,
    pub count: i32,
}

#[repr(C)]
pub struct NativeCutResult {
    pub untouched: u8,
    pub piece_count: i32,
    pub pieces: *const NativeCutPiece,
    pub points: *const InkPoint,
}

struct EraserScratch {
    cur_piece: Vec<InkPoint>,
    out_pts: Vec<InkPoint>,
    pieces: Vec<NativeCutPiece>,
}

impl EraserScratch {
    fn new() -> Self {
        Self {
            cur_piece: Vec::with_capacity(256),
            out_pts: Vec::with_capacity(512),
            pieces: Vec::with_capacity(16),
        }
    }
}

thread_local! {
    static ERASER_SCRATCH: RefCell<EraserScratch> = RefCell::new(EraserScratch::new());
}

struct Capsule {
    ax: f64,
    ay: f64,
    vx: f64,
    vy: f64,
    inv_len2: f64,
    reach2: f64,
    ax_f: f32,
    ay_f: f32,
    bx_f: f32,
    by_f: f32,
    min_x: f32,
    min_y: f32,
    max_x: f32,
    max_y: f32,
}

impl Capsule {
    #[inline(always)]
    fn new(ax: f32, ay: f32, bx: f32, by: f32, reach: f32) -> Self {
        let vx = (bx as f64) - (ax as f64);
        let vy = (by as f64) - (ay as f64);
        let len2 = vx * vx + vy * vy;
        Self {
            ax: ax as f64,
            ay: ay as f64,
            vx,
            vy,
            inv_len2: if len2 > 0.0 { 1.0 / len2 } else { 0.0 },
            reach2: (reach as f64) * (reach as f64),
            ax_f: ax,
            ay_f: ay,
            bx_f: bx,
            by_f: by,
            min_x: ax.min(bx) - reach,
            min_y: ay.min(by) - reach,
            max_x: ax.max(bx) + reach,
            max_y: ay.max(by) + reach,
        }
    }

    #[inline(always)]
    fn overlaps_seg_aabb(&self, x0: f32, y0: f32, x1: f32, y1: f32) -> bool {
        let (sx0, sx1) = if x0 < x1 { (x0, x1) } else { (x1, x0) };
        if sx1 < self.min_x || sx0 > self.max_x {
            return false;
        }
        let (sy0, sy1) = if y0 < y1 { (y0, y1) } else { (y1, y0) };
        sy1 >= self.min_y && sy0 <= self.max_y
    }

    #[inline(always)]
    fn dist_sq(&self, px: f64, py: f64) -> f64 {
        let mut t = if self.inv_len2 > 0.0 {
            ((px - self.ax) * self.vx + (py - self.ay) * self.vy) * self.inv_len2
        } else {
            0.0
        };
        t = t.clamp(0.0, 1.0);
        let dx = self.ax + t * self.vx - px;
        let dy = self.ay + t * self.vy - py;
        dx * dx + dy * dy
    }

    #[inline(always)]
    fn contains_point(&self, px: f32, py: f32) -> bool {
        px >= self.min_x
            && px <= self.max_x
            && py >= self.min_y
            && py <= self.max_y
            && self.dist_sq(px as f64, py as f64) <= self.reach2
    }
}

#[inline(always)]
fn seg_dist_sq_f64(px: f32, py: f32, ax: f32, ay: f32, bx: f32, by: f32) -> f64 {
    let vx = bx - ax;
    let vy = by - ay;
    let wx = px - ax;
    let wy = py - ay;
    let len2 = vx * vx + vy * vy;
    if len2 <= 1e-12 {
        return (wx * wx + wy * wy) as f64;
    }
    let t = ((wx * vx + wy * vy) / len2).clamp(0.0, 1.0);
    let dx = px - (ax + t * vx);
    let dy = py - (ay + t * vy);
    (dx * dx + dy * dy) as f64
}

#[inline(always)]
fn orient(ax: f32, ay: f32, bx: f32, by: f32, cx: f32, cy: f32) -> f32 {
    (bx - ax) * (cy - ay) - (by - ay) * (cx - ax)
}

#[inline(always)]
fn segments_intersect(ax: f32, ay: f32, bx: f32, by: f32, cx: f32, cy: f32, dx: f32, dy: f32) -> bool {
    let d1 = orient(cx, cy, dx, dy, ax, ay);
    let d2 = orient(cx, cy, dx, dy, bx, by);
    let d3 = orient(ax, ay, bx, by, cx, cy);
    let d4 = orient(ax, ay, bx, by, dx, dy);
    ((d1 > 0.0 && d2 < 0.0) || (d1 < 0.0 && d2 > 0.0))
        && ((d3 > 0.0 && d4 < 0.0) || (d3 < 0.0 && d4 > 0.0))
}

#[inline(always)]
fn seg_capsule_dist_sq(p1x: f32, p1y: f32, p2x: f32, p2y: f32, cap: &Capsule) -> f64 {
    if segments_intersect(p1x, p1y, p2x, p2y, cap.ax_f, cap.ay_f, cap.bx_f, cap.by_f) {
        return 0.0;
    }
    let mut d = cap.dist_sq(p1x as f64, p1y as f64).min(cap.dist_sq(p2x as f64, p2y as f64));
    d = d.min(seg_dist_sq_f64(cap.ax_f, cap.ay_f, p1x, p1y, p2x, p2y));
    d = d.min(seg_dist_sq_f64(cap.bx_f, cap.by_f, p1x, p1y, p2x, p2y));
    d
}

fn closest_param_on_first(p0x: f32, p0y: f32, p1x: f32, p1y: f32, cap: &Capsule) -> f32 {
    let vx = (p1x as f64) - (p0x as f64);
    let vy = (p1y as f64) - (p0y as f64);
    let len2 = vx * vx + vy * vy;
    if len2 <= 1e-12 {
        return 0.0;
    }
    let denom = vx * cap.vy - vy * cap.vx;
    if denom.abs() > 1e-12 {
        let rx = cap.ax - (p0x as f64);
        let ry = cap.ay - (p0y as f64);
        let t = (rx * cap.vy - ry * cap.vx) / denom;
        let u = (rx * vy - ry * vx) / denom;
        if (0.0..=1.0).contains(&t) && (0.0..=1.0).contains(&u) {
            return t as f32;
        }
    }
    let mut best_t = 0.0f32;
    let mut best_d = cap.dist_sq(p0x as f64, p0y as f64);
    let d1 = cap.dist_sq(p1x as f64, p1y as f64);
    if d1 < best_d {
        best_d = d1;
        best_t = 1.0;
    }
    let ta = (((cap.ax - (p0x as f64)) * vx + (cap.ay - (p0y as f64)) * vy) / len2).clamp(0.0, 1.0);
    let da = cap.dist_sq((p0x as f64) + ta * vx, (p0y as f64) + ta * vy);
    if da < best_d {
        best_d = da;
        best_t = ta as f32;
    }
    let tb = (((cap.bx_f as f64 - p0x as f64) * vx + (cap.by_f as f64 - p0y as f64) * vy) / len2).clamp(0.0, 1.0);
    let db = cap.dist_sq((p0x as f64) + tb * vx, (p0y as f64) + tb * vy);
    if db < best_d {
        best_t = tb as f32;
    }
    best_t
}

fn find_boundary(p0: &InkPoint, p1: &InkPoint, cap: &Capsule, entering: bool) -> f32 {
    let mut lo = 0.0f32;
    let mut hi = 1.0f32;
    let mut start_inside = cap.dist_sq(p0.x as f64, p0.y as f64) <= cap.reach2;
    let end_inside = cap.dist_sq(p1.x as f64, p1.y as f64) <= cap.reach2;
    if !start_inside && !end_inside {
        let best = closest_param_on_first(p0.x, p0.y, p1.x, p1.y, cap);
        if entering {
            hi = best;
        } else {
            lo = best;
        }
        start_inside = !entering;
    }
    let dx = p1.x - p0.x;
    let dy = p1.y - p0.y;
    for _ in 0..14 {
        let mid = (lo + hi) * 0.5;
        let x = p0.x + dx * mid;
        let y = p0.y + dy * mid;
        let mi = cap.dist_sq(x as f64, y as f64) <= cap.reach2;
        if mi == start_inside {
            lo = mid;
        } else {
            hi = mid;
        }
    }
    if entering { lo } else { hi }
}

#[inline(always)]
fn lerp_point(a: &InkPoint, b: &InkPoint, t: f32) -> InkPoint {
    let twist = if a.twist < 0.0 || b.twist < 0.0 {
        if t < 0.5 { a.twist } else { b.twist }
    } else {
        let d = ((b.twist - a.twist) % 360.0 + 540.0) % 360.0 - 180.0;
        (a.twist + d * t + 360.0) % 360.0
    };
    InkPoint {
        x: a.x + (b.x - a.x) * t,
        y: a.y + (b.y - a.y) * t,
        pressure: a.pressure + (b.pressure - a.pressure) * t,
        tilt_x: a.tilt_x + (b.tilt_x - a.tilt_x) * t,
        tilt_y: a.tilt_y + (b.tilt_y - a.tilt_y) * t,
        twist,
        time_ms: a.time_ms + (((b.time_ms - a.time_ms) as f32) * t) as i32,
    }
}

#[unsafe(no_mangle)]
pub unsafe extern "C" fn nib_eraser_touches(
    pts_ptr: *const InkPoint,
    point_count: i32,
    stroke_width: f32,
    ax: f32,
    ay: f32,
    bx: f32,
    by: f32,
    radius: f32,
) -> u8 {
    if pts_ptr.is_null() || point_count <= 0 || !(radius >= 0.0) || !radius.is_finite() {
        return 0;
    }
    let pts = unsafe { std::slice::from_raw_parts(pts_ptr, point_count as usize) };
    let reach = radius + stroke_width * 0.5;
    let cap = Capsule::new(ax, ay, bx, by, reach);
    if pts.len() == 1 {
        return if cap.contains_point(pts[0].x, pts[0].y) { 1 } else { 0 };
    }
    for i in 1..pts.len() {
        let p0 = &pts[i - 1];
        let p1 = &pts[i];
        if cap.overlaps_seg_aabb(p0.x, p0.y, p1.x, p1.y)
            && seg_capsule_dist_sq(p0.x, p0.y, p1.x, p1.y, &cap) <= cap.reach2
        {
            return 1;
        }
    }
    0
}

fn flush_piece(sc: &mut EraserScratch, min_len: f32) {
    if sc.cur_piece.len() >= 2 {
        let mut len = 0.0f32;
        let mut long_enough = min_len <= 0.0;
        if !long_enough {
            for i in 1..sc.cur_piece.len() {
                let dx = sc.cur_piece[i].x - sc.cur_piece[i - 1].x;
                let dy = sc.cur_piece[i].y - sc.cur_piece[i - 1].y;
                len += (dx * dx + dy * dy).sqrt();
                if len >= min_len {
                    long_enough = true;
                    break;
                }
            }
        }
        if long_enough {
            let start = sc.out_pts.len() as i32;
            let count = sc.cur_piece.len() as i32;
            sc.out_pts.extend_from_slice(&sc.cur_piece);
            sc.pieces.push(NativeCutPiece { start, count });
        }
    }
    sc.cur_piece.clear();
}

#[unsafe(no_mangle)]
pub unsafe extern "C" fn nib_eraser_cut(
    pts_ptr: *const InkPoint,
    point_count: i32,
    stroke_width: f32,
    ax: f32,
    ay: f32,
    bx: f32,
    by: f32,
    radius: f32,
) -> NativeCutResult {
    if pts_ptr.is_null() || point_count <= 0 || !(radius >= 0.0) || !radius.is_finite() {
        return NativeCutResult {
            untouched: 1,
            piece_count: 0,
            pieces: std::ptr::null(),
            points: std::ptr::null(),
        };
    }
    let pts = unsafe { std::slice::from_raw_parts(pts_ptr, point_count as usize) };
    let cap = Capsule::new(ax, ay, bx, by, radius);
    let mut any = false;
    for p in pts {
        if cap.contains_point(p.x, p.y) {
            any = true;
            break;
        }
    }
    if !any {
        let mut crosses = false;
        for i in 1..pts.len() {
            let p0 = &pts[i - 1];
            let p1 = &pts[i];
            if cap.overlaps_seg_aabb(p0.x, p0.y, p1.x, p1.y)
                && seg_capsule_dist_sq(p0.x, p0.y, p1.x, p1.y, &cap) <= cap.reach2
            {
                crosses = true;
                break;
            }
        }
        if !crosses {
            return NativeCutResult {
                untouched: 1,
                piece_count: 0,
                pieces: std::ptr::null(),
                points: std::ptr::null(),
            };
        }
    }

    let min_len = stroke_width * 0.25;
    ERASER_SCRATCH.with(|cell| {
        let mut sc = cell.borrow_mut();
        sc.cur_piece.clear();
        sc.out_pts.clear();
        sc.pieces.clear();

        let mut prev_inside = cap.contains_point(pts[0].x, pts[0].y);
        if !prev_inside {
            sc.cur_piece.push(pts[0]);
        }
        for i in 1..pts.len() {
            let p0 = &pts[i - 1];
            let p1 = &pts[i];
            let inside = cap.contains_point(p1.x, p1.y);
            if !prev_inside && !inside {
                if cap.overlaps_seg_aabb(p0.x, p0.y, p1.x, p1.y)
                    && seg_capsule_dist_sq(p0.x, p0.y, p1.x, p1.y, &cap) <= cap.reach2
                {
                    let t_in = find_boundary(p0, p1, &cap, true);
                    let t_out = find_boundary(p0, p1, &cap, false);
                    sc.cur_piece.push(lerp_point(p0, p1, t_in));
                    flush_piece(&mut sc, min_len);
                    sc.cur_piece.push(lerp_point(p0, p1, t_out));
                }
                sc.cur_piece.push(*p1);
            } else if !prev_inside && inside {
                let t_in = find_boundary(p0, p1, &cap, true);
                sc.cur_piece.push(lerp_point(p0, p1, t_in));
                flush_piece(&mut sc, min_len);
            } else if prev_inside && !inside {
                let t_out = find_boundary(p0, p1, &cap, false);
                sc.cur_piece.push(lerp_point(p0, p1, t_out));
                sc.cur_piece.push(*p1);
            }
            prev_inside = inside;
        }
        flush_piece(&mut sc, min_len);

        NativeCutResult {
            untouched: 0,
            piece_count: sc.pieces.len() as i32,
            pieces: sc.pieces.as_ptr(),
            points: sc.out_pts.as_ptr(),
        }
    })
}
