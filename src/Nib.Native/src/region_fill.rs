use std::cell::RefCell;

#[repr(C)]
#[derive(Clone, Copy)]
pub struct InkPoint {
    pub x: f32,
    pub y: f32,
    pub pressure: f32,
    pub tilt_x: f32,
    pub tilt_y: f32,
    pub twist: f32,
    pub time_ms: i32,
}

#[repr(C)]
#[derive(Clone, Copy)]
pub struct NativeStrokeDesc {
    pub points: *const InkPoint,
    pub count: i32,
    pub width: f32,
    pub is_background: u8,
}

#[repr(C)]
pub struct NativeFillResult {
    pub outcome: u8,
    pub cell_size: f32,
    pub bounds_l: f32,
    pub bounds_t: f32,
    pub bounds_r: f32,
    pub bounds_b: f32,
    pub points: *const InkPoint,
    pub point_count: i32,
}

const MAX_CELLS: i64 = 2_500_000;
const MAX_GROW_CELLS: i32 = 16;

const INK: u8 = 1;
const CORE: u8 = 2;
const REGION: u8 = 4;
const GROW: u8 = 8;
const EDGE: u8 = 16;
const NIB: u8 = 32;

const DX: [i32; 4] = [1, 0, -1, 0];
const DY: [i32; 4] = [0, 1, 0, -1];

struct FillScratch {
    mask: Vec<u8>,
    queue: Vec<i32>,
    frontier: Vec<i32>,
    next: Vec<i32>,
    reached: Vec<i32>,
    out_bits: Vec<u8>,
    corners: Vec<i32>,
    loops_pts: Vec<(f32, f32)>,
    loops_meta: Vec<(usize, usize)>, // (start, len)
    areas: Vec<f64>,
    keep_loops: Vec<(usize, usize)>, // (start, len) in simplified_pts
    simplified_pts: Vec<(f32, f32)>,
    dp_ring: Vec<(f32, f32)>,
    dp_keep: Vec<u8>,
    dp_stack: Vec<(usize, usize)>,
    result_pts: Vec<InkPoint>,
}

impl FillScratch {
    fn new() -> Self {
        Self {
            mask: Vec::with_capacity(256 * 1024),
            queue: Vec::with_capacity(256 * 1024),
            frontier: Vec::with_capacity(16384),
            next: Vec::with_capacity(16384),
            reached: Vec::with_capacity(32768),
            out_bits: Vec::with_capacity(256 * 1024),
            corners: Vec::with_capacity(4096),
            loops_pts: Vec::with_capacity(16384),
            loops_meta: Vec::with_capacity(64),
            areas: Vec::with_capacity(64),
            keep_loops: Vec::with_capacity(32),
            simplified_pts: Vec::with_capacity(4096),
            dp_ring: Vec::with_capacity(4096),
            dp_keep: Vec::with_capacity(4096),
            dp_stack: Vec::with_capacity(256),
            result_pts: Vec::with_capacity(4096),
        }
    }
}

thread_local! {
    static SCRATCH: RefCell<FillScratch> = RefCell::new(FillScratch::new());
}

#[inline(always)]
fn fail(outcome: u8, cell: f32) -> NativeFillResult {
    NativeFillResult {
        outcome,
        cell_size: cell,
        bounds_l: 0.0,
        bounds_t: 0.0,
        bounds_r: 0.0,
        bounds_b: 0.0,
        points: std::ptr::null(),
        point_count: 0,
    }
}

#[inline(always)]
fn capsule(mask: &mut [u8], w: i32, h: i32, ax: f32, ay: f32, bx: f32, by: f32, r: f32, nib: f32, core_r: f32) {
    let i0 = 0.max((ax.min(bx) - r).floor() as i32);
    let i1 = (w - 1).min((ax.max(bx) + r).ceil() as i32);
    let j0 = 0.max((ay.min(by) - r).floor() as i32);
    let j1 = (h - 1).min((ay.max(by) + r).ceil() as i32);
    if i0 > i1 || j0 > j1 {
        return;
    }
    let vx = bx - ax;
    let vy = by - ay;
    let len2 = vx * vx + vy * vy;
    let inv = if len2 > 1e-12 { 1.0 / len2 } else { 0.0 };
    let r2 = r * r;
    let n2 = nib * nib;
    let c2 = core_r * core_r;
    let wu = w as usize;
    for j in j0..=j1 {
        let row = (j as usize) * wu;
        let fy = j as f32;
        let dy_a = fy - ay;
        for i in i0..=i1 {
            let fx = i as f32;
            let mut t = ((fx - ax) * vx + dy_a * vy) * inv;
            t = t.clamp(0.0, 1.0);
            let dx = ax + t * vx - fx;
            let dy = ay + t * vy - fy;
            let d2 = dx * dx + dy * dy;
            if d2 > r2 {
                continue;
            }
            let bits = if d2 <= c2 {
                INK | NIB | CORE
            } else if d2 <= n2 {
                INK | NIB
            } else {
                INK
            };
            unsafe {
                *mask.get_unchecked_mut(row + i as usize) |= bits;
            }
        }
    }
}

fn follow(out_bits: &mut [u8], vw: i32, v0: i32, budget: &mut i32, corners: &mut Vec<i32>) -> bool {
    corners.clear();
    let d0 = out_bits[v0 as usize].trailing_zeros() as i32;
    out_bits[v0 as usize] &= !(1u8 << d0);
    *budget -= 1;
    corners.push(v0);
    let mut d = d0;
    let mut cur = v0 + DX[d as usize] + DY[d as usize] * vw;
    let mut guard = *budget + 2;
    while cur != v0 {
        if guard <= 0 {
            return false;
        }
        guard -= 1;
        let bits = out_bits[cur as usize];
        let left = (d + 3) & 3;
        let right = (d + 1) & 3;
        let nd = if (bits & (1u8 << left)) != 0 {
            left
        } else if (bits & (1u8 << d)) != 0 {
            d
        } else if (bits & (1u8 << right)) != 0 {
            right
        } else {
            return false;
        };
        out_bits[cur as usize] &= !(1u8 << nd);
        *budget -= 1;
        if nd != d {
            corners.push(cur);
        }
        d = nd;
        cur += DX[d as usize] + DY[d as usize] * vw;
    }
    corners.len() >= 3
}

#[inline(always)]
fn seg_dist_sq(px: f32, py: f32, ax: f32, ay: f32, bx: f32, by: f32) -> f32 {
    let vx = bx - ax;
    let vy = by - ay;
    let wx = px - ax;
    let wy = py - ay;
    let len2 = vx * vx + vy * vy;
    if len2 <= 1e-12 {
        return wx * wx + wy * wy;
    }
    let t = ((wx * vx + wy * vy) / len2).clamp(0.0, 1.0);
    let dx = px - (ax + t * vx);
    let dy = py - (ay + t * vy);
    dx * dx + dy * dy
}

fn dp(p: &[(f32, f32)], a: usize, b: usize, eps2: f32, keep: &mut [u8], stack: &mut Vec<(usize, usize)>) {
    stack.clear();
    stack.push((a, b));
    while let Some((s, e)) = stack.pop() {
        if e - s < 2 {
            continue;
        }
        let mut best = -1.0f32;
        let mut idx = 0usize;
        let (ax, ay) = p[s];
        let (bx, by) = p[e];
        for i in (s + 1)..e {
            let d = seg_dist_sq(p[i].0, p[i].1, ax, ay, bx, by);
            if d > best {
                best = d;
                idx = i;
            }
        }
        if best > eps2 {
            keep[idx] = 1;
            stack.push((s, idx));
            stack.push((idx, e));
        }
    }
}

fn simplify_into(
    src: &[(f32, f32)],
    eps: f32,
    ring: &mut Vec<(f32, f32)>,
    keep: &mut Vec<u8>,
    stack: &mut Vec<(usize, usize)>,
    out_pts: &mut Vec<(f32, f32)>,
) -> (usize, usize) {
    let n = src.len();
    let out_start = out_pts.len();
    if n <= 4 {
        out_pts.extend_from_slice(src);
        return (out_start, n);
    }
    let mut far = 0usize;
    let mut best = -1.0f32;
    let (x0, y0) = src[0];
    for (i, &(xi, yi)) in src.iter().enumerate().skip(1) {
        let dx = xi - x0;
        let dy = yi - y0;
        let d = dx * dx + dy * dy;
        if d > best {
            best = d;
            far = i;
        }
    }
    keep.clear();
    keep.resize(n + 1, 0);
    keep[0] = 1;
    keep[far] = 1;
    keep[n] = 1;
    ring.clear();
    ring.extend_from_slice(src);
    ring.push(src[0]);
    let eps2 = eps * eps;
    dp(ring, 0, far, eps2, keep, stack);
    dp(ring, far, n, eps2, keep, stack);
    for i in 0..n {
        if keep[i] != 0 {
            out_pts.push(ring[i]);
        }
    }
    let count = out_pts.len() - out_start;
    if count >= 3 {
        (out_start, count)
    } else {
        out_pts.truncate(out_start);
        out_pts.extend_from_slice(src);
        (out_start, n)
    }
}

#[unsafe(no_mangle)]
pub unsafe extern "C" fn nib_region_fill(
    strokes_ptr: *const NativeStrokeDesc,
    stroke_count: i32,
    seed_x: f32,
    seed_y: f32,
    win_l: f32,
    win_t: f32,
    win_r: f32,
    win_b: f32,
    mut cell: f32,
    mut gap: f32,
) -> NativeFillResult {
    let win_w = win_r - win_l;
    let win_h = win_b - win_t;
    if win_w <= 0.0
        || win_h <= 0.0
        || !seed_x.is_finite()
        || !seed_y.is_finite()
        || seed_x < win_l
        || seed_x > win_r
        || seed_y < win_t
        || seed_y > win_b
        || !(cell > 0.0)
        || !cell.is_finite()
    {
        return fail(3, cell); // Outside
    }
    gap = if gap.is_finite() && gap > 0.0 { gap } else { 0.0 };
    cell = cell.max((win_w * win_h / (MAX_CELLS as f32)).sqrt());
    let ox = win_l;
    let oy = win_t;
    let mut w = 3.max((win_w / cell).ceil() as i32);
    let mut h = 3.max((win_h / cell).ceil() as i32);
    while (w as i64) * (h as i64) > MAX_CELLS {
        cell *= 1.05;
        w = 3.max((win_w / cell).ceil() as i32);
        h = 3.max((win_h / cell).ceil() as i32);
    }

    let total_cells = (w as usize) * (h as usize);
    let strokes = if stroke_count > 0 && !strokes_ptr.is_null() {
        unsafe { std::slice::from_raw_parts(strokes_ptr, stroke_count as usize) }
    } else {
        &[]
    };

    SCRATCH.with(|cell_ref| {
        let mut sc = cell_ref.borrow_mut();
        sc.mask.clear();
        sc.mask.resize(total_cells, 0);

        let inv = 1.0 / cell;
        let core_r = 0.75f32;
        let mut max_r = 0.0f32;

        for s in strokes {
            if s.is_background != 0 || s.count <= 0 || s.points.is_null() {
                continue;
            }
            let r = ((s.width * 0.5 + gap) * inv).max(core_r);
            let nib = (s.width * 0.5 * inv).max(core_r);
            if r > max_r {
                max_r = r;
            }
            let pts = unsafe { std::slice::from_raw_parts(s.points, s.count as usize) };
            let mut px = (pts[0].x - ox) * inv - 0.5;
            let mut py = (pts[0].y - oy) * inv - 0.5;
            if pts.len() == 1 {
                capsule(&mut sc.mask, w, h, px, py, px, py, r, nib, core_r);
                continue;
            }
            for i in 1..pts.len() {
                let qx = (pts[i].x - ox) * inv - 0.5;
                let qy = (pts[i].y - oy) * inv - 0.5;
                if i < pts.len() - 1 {
                    let dx = qx - px;
                    let dy = qy - py;
                    if dx * dx + dy * dy < 0.04 {
                        continue;
                    }
                }
                capsule(&mut sc.mask, w, h, px, py, qx, qy, r, nib, core_r);
                px = qx;
                py = qy;
            }
        }

        let si = (((seed_x - ox) * inv).floor() as i32).clamp(0, w - 1);
        let sj = (((seed_y - oy) * inv).floor() as i32).clamp(0, h - 1);
        if (sc.mask[(sj * w + si) as usize] & INK) != 0 {
            return fail(2, cell); // OnLine
        }

        if sc.queue.len() < total_cells {
            sc.queue.resize(total_cells, 0);
        }
        let mut head = 0usize;
        let mut tail = 0usize;
        let mut edge_count = 0usize;
        let (mut min_i, mut max_i, mut min_j, mut max_j) = (si, si, sj, sj);
        let seed_idx = sj * w + si;
        sc.mask[seed_idx as usize] |= REGION;
        sc.queue[tail] = seed_idx;
        tail += 1;

        while head < tail {
            let c = sc.queue[head];
            head += 1;
            let ci = c % w;
            let cj = c / w;
            if ci == 0 || cj == 0 || ci == w - 1 || cj == h - 1 {
                return fail(1, cell); // NotClosed
            }
            if ci < min_i { min_i = ci; }
            if ci > max_i { max_i = ci; }
            if cj < min_j { min_j = cj; }
            if cj > max_j { max_j = cj; }

            let n0 = c + 1;
            let n1 = c + w;
            let n2 = c - 1;
            let n3 = c - w;
            for n in [n0, n1, n2, n3] {
                let nu = n as usize;
                let m = unsafe { *sc.mask.get_unchecked(nu) };
                if (m & REGION) != 0 {
                    continue;
                }
                if (m & INK) != 0 {
                    let cu = c as usize;
                    if unsafe { *sc.mask.get_unchecked(cu) } & EDGE == 0 {
                        unsafe { *sc.mask.get_unchecked_mut(cu) |= EDGE };
                        edge_count += 1;
                    }
                    continue;
                }
                unsafe { *sc.mask.get_unchecked_mut(nu) = m | REGION };
                unsafe { *sc.queue.get_unchecked_mut(tail) = n };
                tail += 1;
            }
        }

        let mut grow = ((max_r * 1.5).ceil() as i32 + 2).clamp(2, MAX_GROW_CELLS);
        let halo_layers = (gap * 1.42 / cell).ceil() as i32 + 1;

        {
            let FillScratch {
                ref mut mask,
                ref mut queue,
                ref mut frontier,
                ref mut next,
                ref mut reached,
                ..
            } = *sc;

            frontier.clear();
            frontier.reserve(edge_count);
            for q in 0..tail {
                let c = queue[q];
                if (mask[c as usize] & EDGE) != 0 {
                    frontier.push(c);
                }
            }
            reached.clear();
            reached.extend_from_slice(frontier);

            for layer in 0..grow {
                if frontier.is_empty() {
                    break;
                }
                next.clear();
                for idx in 0..frontier.len() {
                    let c = frontier[idx];
                    let ci = c % w;
                    let cj = c / w;
                    for d in 0..4 {
                        let ni = ci + DX[d];
                        let nj = cj + DY[d];
                        if (ni as u32) >= (w as u32) || (nj as u32) >= (h as u32) {
                            continue;
                        }
                        let n = nj * w + ni;
                        let m = mask[n as usize];
                        if (m & (REGION | GROW | CORE)) != 0 || (m & INK) == 0 {
                            continue;
                        }
                        if (m & NIB) == 0 && layer >= halo_layers {
                            continue;
                        }
                        mask[n as usize] = m | GROW;
                        next.push(n);
                    }
                }
                reached.extend_from_slice(next);
                std::mem::swap(frontier, next);
            }
        }

        for idx in 0..sc.reached.len() {
            let c = sc.reached[idx];
            let ci = c % w;
            let cj = c / w;
            for d in 0..4 {
                let ni = ci + DX[d];
                let nj = cj + DY[d];
                if (ni as u32) >= (w as u32) || (nj as u32) >= (h as u32) {
                    continue;
                }
                let n = nj * w + ni;
                if (sc.mask[n as usize] & (CORE | REGION | GROW)) == CORE {
                    sc.mask[n as usize] |= GROW;
                }
            }
        }

        grow += 1;
        min_i = 0.max(min_i - grow);
        max_i = (w - 1).min(max_i + grow);
        min_j = 0.max(min_j - grow);
        max_j = (h - 1).min(max_j + grow);

        // 3. Trace
        let bw = max_i - min_i + 1;
        let bh = max_j - min_j + 1;
        let vw = bw + 1;
        let out_len = (vw as usize) * ((bh + 1) as usize);
        sc.out_bits.clear();
        sc.out_bits.resize(out_len, 0);
        let mut total = 0i32;

        #[inline(always)]
        fn is_filled(mask: &[u8], w: i32, h: i32, i: i32, j: i32) -> bool {
            (i as u32) < (w as u32) && (j as u32) < (h as u32) && (unsafe { *mask.get_unchecked((j * w + i) as usize) } & (REGION | GROW)) != 0
        }

        for j in min_j..=max_j {
            let lj = j - min_j;
            for i in min_i..=max_i {
                if !is_filled(&sc.mask, w, h, i, j) {
                    continue;
                }
                let li = i - min_i;
                if !is_filled(&sc.mask, w, h, i, j - 1) {
                    sc.out_bits[(lj * vw + li + 1) as usize] |= 1 << 2;
                    total += 1;
                }
                if !is_filled(&sc.mask, w, h, i, j + 1) {
                    sc.out_bits[((lj + 1) * vw + li) as usize] |= 1 << 0;
                    total += 1;
                }
                if !is_filled(&sc.mask, w, h, i - 1, j) {
                    sc.out_bits[(lj * vw + li) as usize] |= 1 << 1;
                    total += 1;
                }
                if !is_filled(&sc.mask, w, h, i + 1, j) {
                    sc.out_bits[((lj + 1) * vw + li + 1) as usize] |= 1 << 3;
                    total += 1;
                }
            }
        }

        sc.loops_pts.clear();
        sc.loops_meta.clear();
        let FillScratch {
            ref mut out_bits,
            ref mut corners,
            ref mut loops_pts,
            ref mut loops_meta,
            ref mut areas,
            ref mut keep_loops,
            ref mut simplified_pts,
            ref mut dp_ring,
            ref mut dp_keep,
            ref mut dp_stack,
            ref mut result_pts,
            ..
        } = *sc;

        for pass in 0..2 {
            for v in 0..out_bits.len() {
                let bits = out_bits[v];
                if bits == 0 || (pass == 0 && (bits & (bits - 1)) != 0) {
                    continue;
                }
                if follow(out_bits, vw, v as i32, &mut total, corners) {
                    let start = loops_pts.len();
                    for &lv in corners.iter() {
                        let px = ox + ((min_i + lv % vw) as f32) * cell;
                        let py = oy + ((min_j + lv / vw) as f32) * cell;
                        loops_pts.push((px, py));
                    }
                    loops_meta.push((start, corners.len()));
                }
            }
        }

        // 4. BuildContours
        let mut outer: isize = -1;
        let mut outer_area = 0.0f64;
        areas.clear();
        for (i, &(st, len)) in loops_meta.iter().enumerate() {
            let p = &loops_pts[st..st + len];
            let mut a = 0.0f64;
            let mut j = len - 1;
            for idx in 0..len {
                a += (p[j].0 as f64) * (p[idx].1 as f64) - (p[idx].0 as f64) * (p[j].1 as f64);
                j = idx;
            }
            a *= 0.5;
            areas.push(a);
            if a < outer_area {
                outer_area = a;
                outer = i as isize;
            }
        }
        if outer < 0 {
            return fail(1, cell);
        }

        let eps = cell * 0.6;
        keep_loops.clear();
        simplified_pts.clear();
        let (ost, olen) = loops_meta[outer as usize];
        keep_loops.push(simplify_into(&loops_pts[ost..ost + olen], eps, dp_ring, dp_keep, dp_stack, simplified_pts));

        for (i, &(st, len)) in loops_meta.iter().enumerate() {
            if i as isize == outer {
                continue;
            }
            let a = areas[i].abs();
            let p = &loops_pts[st..st + len];
            let mut perim = 0.0f64;
            let mut j = len - 1;
            for idx in 0..len {
                let dx = p[idx].0 - p[j].0;
                let dy = p[idx].1 - p[j].1;
                perim += ((dx * dx + dy * dy) as f64).sqrt();
                j = idx;
            }
            perim = perim.max(1e-9);
            if a < 6.0 * (cell as f64) * (cell as f64) || a / perim < (cell as f64) {
                continue;
            }
            if areas[i] < 0.0 && a < 0.01 * outer_area.abs() {
                continue;
            }
            keep_loops.push(simplify_into(p, eps, dp_ring, dp_keep, dp_stack, simplified_pts));
        }

        if keep_loops[0].1 < 3 {
            return fail(1, cell);
        }

        result_pts.clear();
        let mut contour = 0i32;
        let (mut l, mut t, mut r, mut b) = (f32::INFINITY, f32::INFINITY, f32::NEG_INFINITY, f32::NEG_INFINITY);
        for &(st, len) in keep_loops.iter() {
            if len < 3 {
                continue;
            }
            for i in (0..len).rev() {
                let (px, py) = simplified_pts[st + i];
                result_pts.push(InkPoint {
                    x: px,
                    y: py,
                    pressure: 1.0,
                    tilt_x: 0.0,
                    tilt_y: 0.0,
                    twist: -1.0,
                    time_ms: contour,
                });
                if contour == 0 {
                    if px < l { l = px; }
                    if px > r { r = px; }
                    if py < t { t = py; }
                    if py > b { b = py; }
                }
            }
            contour += 1;
        }

        NativeFillResult {
            outcome: 0, // Filled
            cell_size: cell,
            bounds_l: l,
            bounds_t: t,
            bounds_r: r,
            bounds_b: b,
            points: result_pts.as_ptr(),
            point_count: result_pts.len() as i32,
        }
    })
}
