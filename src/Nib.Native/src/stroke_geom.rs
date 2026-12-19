use std::cell::RefCell;
use std::f32::consts::PI;

use crate::region_fill::InkPoint;

#[repr(C)]
#[derive(Clone, Copy)]
pub struct NativePenParams {
    pub kind: u8,
    pub flags: u8,
    pub pressure_enabled: u8,
    pub pad: u8,
    pub color: u32,
    pub width: f32,
    pub min_width_ratio: f32,
    pub tilt_sensitivity: f32,
    pub speed_sensitivity: f32,
    pub input_min: f32,
    pub inv_span: f32,
    pub lut: *const f32,
}

#[repr(C)]
#[derive(Clone, Copy)]
pub struct NativeStrokeRun {
    pub base_color: u32,
    pub strength: f32,
    pub fill_color: u32,
    pub multiply: u8,
    pub pad0: u8,
    pub pad1: u8,
    pub pad2: u8,
    pub cmd_start: u32,
    pub cmd_count: u32,
}

#[repr(C)]
pub struct NativeGeomResult {
    pub runs: *const NativeStrokeRun,
    pub run_count: i32,
    pub cmds: *const u8,
    pub cmd_count: i32,
    pub coords: *const f32,
    pub coord_count: i32,
}

pub(crate) const CMD_BEGIN_FIGURE: u8 = 0;
pub(crate) const CMD_LINE_TO: u8 = 1;
pub(crate) const CMD_END_FIGURE: u8 = 2;
pub(crate) const CMD_ADD_CIRCLE: u8 = 3;

const PEN_BALLPOINT: u8 = 0;
const PEN_FOUNTAIN: u8 = 1;
const PEN_PENCIL: u8 = 2;
const PEN_HIGHLIGHTER: u8 = 3;
const PEN_BRUSH: u8 = 4;
const PEN_CALLIGRAPHY: u8 = 5;
const PEN_MARKER: u8 = 6;
const PEN_WATERCOLOR: u8 = 7;

const FLAG_HAS_PRESSURE: u8 = 1;
const FLAG_HAS_TILT: u8 = 2;
const FLAG_HAS_TWIST: u8 = 4;
const FLAG_SPEED_WIDTH: u8 = 8;

const SHAPE_CIRCLE: u8 = 0;
const SHAPE_ELLIPSE: u8 = 1;
const SHAPE_RECT: u8 = 2;

const DEG2RAD: f32 = PI / 180.0;
const TILT_SATURATION: f32 = 88.0 * DEG2RAD;
const FOUNTAIN_BASE_ANGLE: f32 = -PI / 4.0;
const HIGHLIGHTER_BASE_ANGLE: f32 = PI / 2.0;
const CALLIGRAPHY_BASE_ANGLE: f32 = -40.0 * DEG2RAD;
const FAST_SPEED: f32 = 3.0;
const STRENGTH_LEVELS: f32 = 24.0;
const JOINT_TOLERANCE_SQ: f32 = 0.015 * 0.015;
const MAX_POLYGON: usize = 32;

#[derive(Clone, Copy, Default)]
struct Footprint {
    shape: u8,
    rx: f32,
    ry: f32,
    angle: f32,
    strength: f32,
}

struct GeomTables {
    broaden_lut: [f32; 257],
    shade_fade_lut: [f32; 257],
    unit_cos: [[f32; MAX_POLYGON]; MAX_POLYGON + 1],
    unit_sin: [[f32; MAX_POLYGON]; MAX_POLYGON + 1],
    fountain_cos2: f32,
    fountain_sin2: f32,
    highlighter_cos2: f32,
    highlighter_sin2: f32,
    calligraphy_cos2: f32,
    calligraphy_sin2: f32,
}

fn build_tables() -> GeomTables {
    let mut broaden_lut = [0.0f32; 257];
    let mut shade_fade_lut = [0.0f32; 257];
    for i in 0..=256 {
        let x = i as f32 / 256.0;
        broaden_lut[i] = x.powf(1.85);
        shade_fade_lut[i] = x.powf(0.75);
    }
    let mut unit_cos = [[0.0f32; MAX_POLYGON]; MAX_POLYGON + 1];
    let mut unit_sin = [[0.0f32; MAX_POLYGON]; MAX_POLYGON + 1];
    for k in 3..=MAX_POLYGON {
        for i in 0..k {
            let a = 2.0 * std::f64::consts::PI * (i as f64) / (k as f64);
            unit_cos[k][i] = a.cos() as f32;
            unit_sin[k][i] = a.sin() as f32;
        }
    }
    GeomTables {
        broaden_lut,
        shade_fade_lut,
        unit_cos,
        unit_sin,
        fountain_cos2: (2.0 * FOUNTAIN_BASE_ANGLE).cos(),
        fountain_sin2: (2.0 * FOUNTAIN_BASE_ANGLE).sin(),
        highlighter_cos2: (2.0 * HIGHLIGHTER_BASE_ANGLE).cos(),
        highlighter_sin2: (2.0 * HIGHLIGHTER_BASE_ANGLE).sin(),
        calligraphy_cos2: (2.0 * CALLIGRAPHY_BASE_ANGLE).cos(),
        calligraphy_sin2: (2.0 * CALLIGRAPHY_BASE_ANGLE).sin(),
    }
}

pub(crate) struct GeomScratch {
    tables: GeomTables,
    fp: Vec<Footprint>,
    cx: Vec<f32>,
    cy: Vec<f32>,
    kept: Vec<usize>,
    poly_a: [f32; 2 * MAX_POLYGON],
    poly_b: [f32; 2 * MAX_POLYGON],
    pub(crate) runs: Vec<NativeStrokeRun>,
    pub(crate) cmds: Vec<u8>,
    pub(crate) coords: Vec<f32>,
}

impl GeomScratch {
    fn new() -> Self {
        Self {
            tables: build_tables(),
            fp: Vec::with_capacity(512),
            cx: Vec::with_capacity(512),
            cy: Vec::with_capacity(512),
            kept: Vec::with_capacity(512),
            poly_a: [0.0; 2 * MAX_POLYGON],
            poly_b: [0.0; 2 * MAX_POLYGON],
            runs: Vec::with_capacity(16),
            cmds: Vec::with_capacity(4096),
            coords: Vec::with_capacity(16384),
        }
    }

    #[inline(always)]
    fn begin_figure(&mut self, x: f32, y: f32) {
        self.cmds.push(CMD_BEGIN_FIGURE);
        self.coords.push(x);
        self.coords.push(y);
    }

    #[inline(always)]
    fn line_to(&mut self, x: f32, y: f32) {
        self.cmds.push(CMD_LINE_TO);
        self.coords.push(x);
        self.coords.push(y);
    }

    #[inline(always)]
    fn end_figure(&mut self) {
        self.cmds.push(CMD_END_FIGURE);
    }

    #[inline(always)]
    fn add_circle(&mut self, cx: f32, cy: f32, r: f32) {
        self.cmds.push(CMD_ADD_CIRCLE);
        self.coords.push(cx);
        self.coords.push(cy);
        self.coords.push(r);
    }
}

thread_local! {
    pub(crate) static GEOM_SCRATCH: RefCell<GeomScratch> = RefCell::new(GeomScratch::new());
}

#[inline(always)]
fn eval_lut(lut: &[f32; 257], x: f32) -> f32 {
    if !(x > 0.0) {
        return 0.0;
    }
    if x >= 1.0 {
        return 1.0;
    }
    let f = x * 256.0;
    let i = f as usize;
    lut[i] + (lut[i + 1] - lut[i]) * (f - (i as f32))
}

#[inline(always)]
fn eval_pressure(lut: &[f32; 257], input_min: f32, inv_span: f32, pressure: f32) -> f32 {
    let t = (pressure - input_min) * inv_span;
    if !(t > 0.0) {
        return lut[0];
    }
    if t >= 1.0 {
        return lut[256];
    }
    let f = t * 256.0;
    let i = f as usize;
    lut[i] + (lut[i + 1] - lut[i]) * (f - (i as f32))
}

#[inline(always)]
fn blend_oriented_contact(
    a0: f32,
    b0: f32,
    base_angle: f32,
    cos2_base: f32,
    sin2_base: f32,
    a_target: f32,
    b_target: f32,
    cos2_tilt: f32,
    sin2_tilt: f32,
) -> (f32, f32, f32) {
    let d_upright = ((a0 * a0 - b0 * b0) * 0.5).max(0.0);
    let m_target = (a_target * a_target + b_target * b_target) * 0.5;
    let d_target = ((a_target * a_target - b_target * b_target) * 0.5).max(0.0);

    if d_target <= d_upright + 1e-6 || d_upright <= 1e-7 {
        let angle = if d_target > d_upright + 1e-6 {
            0.5 * sin2_tilt.atan2(cos2_tilt)
        } else {
            base_angle
        };
        return (a_target, b_target, angle);
    }

    let ratio = d_target / d_upright;
    let w0 = if ratio <= 2.0 {
        1.0
    } else if ratio >= 4.5 {
        0.0
    } else {
        let u = (ratio - 2.0) * 0.4;
        1.0 - u * u * (3.0 - 2.0 * u)
    };

    let d0 = d_upright * w0;
    let d1 = (d_target - d0).max(0.0);
    let ux = d0 * cos2_base + d1 * cos2_tilt;
    let vy = d0 * sin2_base + d1 * sin2_tilt;
    let d = (ux * ux + vy * vy).sqrt();

    let rx = (m_target + d).max(a0 * a0).sqrt();
    let ry = (m_target - d).max(b0 * b0).sqrt();
    let angle = if d > 1e-6 {
        0.5 * vy.atan2(ux)
    } else {
        base_angle
    };
    (rx, ry, angle)
}

#[inline(always)]
fn over_white(argb: u32, opacity: f32) -> u32 {
    // Same formula and rounding as ColorUtil.OverWhite, so an exported color matches the one on screen.
    let op = if opacity.is_nan() { 0.0 } else { opacity.clamp(0.0, 1.0) };
    let mix = |c: u32| (255.0 - op * (255 - (c & 0xFF)) as f32).round_ties_even() as u32;
    0xFF00_0000 | (mix(argb >> 16) << 16) | (mix(argb >> 8) << 8) | mix(argb)
}

#[inline(always)]
fn quantize(strength: f32) -> f32 {
    (strength * STRENGTH_LEVELS).round_ties_even().clamp(1.0, STRENGTH_LEVELS) / STRENGTH_LEVELS
}

#[inline(always)]
fn angle_changed(a: f32, b: f32) -> bool {
    let mut d = (b - a).abs();
    if d <= 0.03 {
        return false;
    }
    if d < PI - 0.03 {
        return true;
    }
    d -= PI * (d * (1.0 / PI)).round();
    d.abs() > 0.03
}

/// How far a left-out sample's nib may lie from the one drawn in its place, page units.
const THIN_TOLERANCE: f32 = 0.02;
/// Most samples one segment may stand in for.
const THIN_SPAN: usize = 24;

/// A nib looks the same after half a turn: the difference between two angles, -90 to 90 degrees.
#[inline(always)]
fn half_turn(d: f32) -> f32 {
    d - PI * (d * (1.0 / PI)).round_ties_even()
}

/// Whether one segment between two kept samples passes within THIN_TOLERANCE of those between, in place, size and rotation.
fn straight_between(fp: &[Footprint], cx: &[f32], cy: &[f32], kept: &[usize], multiply: bool) -> bool {
    let a = kept[0];
    let b = kept[kept.len() - 1];
    let (fa, fb) = (&fp[a], &fp[b]);
    if fa.shape != fb.shape {
        return false;
    }
    let turn = half_turn(fb.angle - fa.angle);
    if fa.rx.max(fb.rx) * turn * turn > 8.0 * THIN_TOLERANCE {
        return false;
    }
    let (ax, ay) = (cx[a], cy[a]);
    let (dx, dy) = (cx[b] - ax, cy[b] - ay);
    let len2 = dx * dx + dy * dy;
    if len2 < 1e-8 {
        return false;
    }
    let inv = 1.0 / len2;
    let qa = if multiply { quantize(fa.strength) } else { 1.0 };
    if multiply && quantize(fb.strength) != qa {
        return false;
    }
    for &i in &kept[1..kept.len() - 1] {
        let f = &fp[i];
        if f.shape != fa.shape {
            return false;
        }
        let (px, py) = (cx[i] - ax, cy[i] - ay);
        let t = (px * dx + py * dy) * inv;
        if t < 0.0 || t > 1.0 {
            return false;
        }
        let (ex, ey) = (px - dx * t, py - dy * t);
        if ex * ex + ey * ey > THIN_TOLERANCE * THIN_TOLERANCE
            || (f.rx - (fa.rx + (fb.rx - fa.rx) * t)).abs() > THIN_TOLERANCE
            || (f.ry - (fa.ry + (fb.ry - fa.ry) * t)).abs() > THIN_TOLERANCE
            || (half_turn(f.angle - fa.angle) - turn * t).abs() * f.rx > THIN_TOLERANCE
            || (multiply && quantize(f.strength) != qa)
        {
            return false;
        }
    }
    true
}

/// Leaves out the samples a straight segment stands in for. StrokeGeometryBuilder.Thin does exactly the same.
fn thin(fp: &[Footprint], cx: &[f32], cy: &[f32], kept: &mut Vec<usize>, multiply: bool) {
    let count = kept.len();
    if count < 3 {
        return;
    }
    let mut write = 1usize;
    let mut from = 0usize;
    while from < count - 1 {
        let mut to = from + 1;
        while to + 1 < count && to + 1 - from <= THIN_SPAN && straight_between(fp, cx, cy, &kept[from..=to + 1], multiply) {
            to += 1;
        }
        let next = kept[to];
        // Written at or before `to`, so nothing still to be read is lost; the next segment starts at `to` again.
        kept[write] = next;
        write += 1;
        kept[to] = next;
        from = to;
    }
    kept.truncate(write);
}

#[inline(always)]
fn same_footprint(a: &Footprint, b: &Footprint, multiply: bool) -> bool {
    (a.rx - b.rx).abs() <= 0.04 * a.rx.min(b.rx).max(0.1)
        && (a.ry - b.ry).abs() <= 0.04 * a.ry.min(b.ry).max(0.1)
        && !angle_changed(b.angle, a.angle)
        && (!multiply || quantize(a.strength) == quantize(b.strength))
}

#[inline(always)]
fn tangent_normals(ax: f32, ay: f32, r0: f32, bx: f32, by: f32, r1: f32) -> (bool, f32, f32, f32, f32) {
    let dx = bx - ax;
    let dy = by - ay;
    let d = (dx * dx + dy * dy).sqrt();
    if d <= (r1 - r0).abs() + 1e-5 {
        return (false, 0.0, 0.0, 0.0, 0.0);
    }
    let inv_d = 1.0 / d;
    let ux = dx * inv_d;
    let uy = dy * inv_d;
    let s = (r0 - r1) * inv_d;
    let c = (1.0 - s * s).max(0.0).sqrt();
    (true, s * ux - c * uy, s * uy + c * ux, s * ux + c * uy, s * uy - c * ux)
}

#[inline(always)]
fn needs_joint(
    rp: f32,
    ra: f32,
    rn: f32,
    has_in: bool,
    n1x: f32,
    n1y: f32,
    n2x: f32,
    n2y: f32,
    has_out: bool,
    m1x: f32,
    m1y: f32,
    m2x: f32,
    m2y: f32,
) -> bool {
    if !has_in || !has_out {
        return true;
    }
    if ra >= rp && ra >= rn && (ra > rp || ra > rn) {
        return true;
    }
    let cross1 = n1x * m1y - n1y * m1x;
    let cross2 = n2x * m2y - n2y * m2x;
    if cross1 < 0.0 && cross2 > 0.0 {
        return true;
    }
    let dot = (n1x * m1x + n1y * m1y).min(n2x * m2x + n2y * m2y);
    let d2 = 2.0 - 2.0 * dot;
    d2 > 0.0 && ra * ra * d2 > JOINT_TOLERANCE_SQ
}

#[inline(always)]
fn footprint_polygon(tables: &GeomTables, f: &Footprint, x: f32, y: f32, dst: &mut [f32; 2 * MAX_POLYGON]) -> usize {
    let (s, c) = f.angle.sin_cos();
    if f.shape == SHAPE_RECT {
        let rx_c = f.rx * c;
        let rx_s = f.rx * s;
        let ry_c = f.ry * c;
        let ry_s = f.ry * s;
        dst[0] = x + rx_c - ry_s;
        dst[1] = y + rx_s + ry_c;
        dst[2] = x - rx_c - ry_s;
        dst[3] = y - rx_s + ry_c;
        dst[4] = x - rx_c + ry_s;
        dst[5] = y - rx_s - ry_c;
        dst[6] = x + rx_c + ry_s;
        dst[7] = y + rx_s - ry_c;
        return 4;
    }
    let max_r = f.rx.max(f.ry).min(100.0);
    let k = (((max_r * 3.0).ceil() as i32) + 8).clamp(10, MAX_POLYGON as i32) as usize;
    let ux = &tables.unit_cos[k];
    let uy = &tables.unit_sin[k];
    let m00 = f.rx * c;
    let m01 = -f.ry * s;
    let m10 = f.rx * s;
    let m11 = f.ry * c;
    for i in 0..k {
        let vx = ux[i];
        let vy = uy[i];
        dst[2 * i] = x + m00 * vx + m01 * vy;
        dst[2 * i + 1] = y + m10 * vx + m11 * vy;
    }
    k
}

#[inline(always)]
fn support(poly: &[f32; 2 * MAX_POLYGON], k: usize, nx: f32, ny: f32, hint: i32) -> usize {
    if k == 4 {
        let d0 = poly[0] * nx + poly[1] * ny;
        let d1 = poly[2] * nx + poly[3] * ny;
        let d2 = poly[4] * nx + poly[5] * ny;
        let d3 = poly[6] * nx + poly[7] * ny;
        let mut best = 0;
        let mut bd = d0;
        if d1 > bd { bd = d1; best = 1; }
        if d2 > bd { bd = d2; best = 2; }
        if d3 > bd { best = 3; }
        return best;
    }
    let (mut cur, mut cur_dot) = if (hint as u32) < (k as u32) {
        let h = hint as usize;
        (h, poly[2 * h] * nx + poly[2 * h + 1] * ny)
    } else {
        let mut c = 0;
        let mut cd = poly[0] * nx + poly[1] * ny;
        for q in [k >> 2, k >> 1, (3 * k) >> 2] {
            let d = poly[2 * q] * nx + poly[2 * q + 1] * ny;
            if d > cd {
                cd = d;
                c = q;
            }
        }
        (c, cd)
    };

    let mut next = if cur + 1 == k { 0 } else { cur + 1 };
    let mut next_dot = poly[2 * next] * nx + poly[2 * next + 1] * ny;
    if next_dot > cur_dot {
        loop {
            cur = next;
            cur_dot = next_dot;
            next = if next + 1 == k { 0 } else { next + 1 };
            next_dot = poly[2 * next] * nx + poly[2 * next + 1] * ny;
            if !(next_dot > cur_dot) {
                return cur;
            }
        }
    }

    let mut prev = if cur == 0 { k - 1 } else { cur - 1 };
    let mut prev_dot = poly[2 * prev] * nx + poly[2 * prev + 1] * ny;
    while prev_dot > cur_dot {
        cur = prev;
        cur_dot = prev_dot;
        prev = if prev == 0 { k - 1 } else { prev - 1 };
        prev_dot = poly[2 * prev] * nx + poly[2 * prev + 1] * ny;
    }
    cur
}

#[inline(always)]
fn bitangent(
    poly_a: &[f32; 2 * MAX_POLYGON],
    ka: usize,
    poly_b: &[f32; 2 * MAX_POLYGON],
    kb: usize,
    nx: f32,
    ny: f32,
    hint_a: i32,
) -> (usize, usize) {
    let mut ia = support(poly_a, ka, nx, ny, hint_a);
    let hint_b = if ka == kb { ia as i32 } else { -1 };
    let mut ib = support(poly_b, kb, nx, ny, hint_b);
    for _ in 0..2 {
        let ex = poly_b[2 * ib] - poly_a[2 * ia];
        let ey = poly_b[2 * ib + 1] - poly_a[2 * ia + 1];
        let mut mx = -ey;
        let mut my = ex;
        if mx * nx + my * ny < 0.0 {
            mx = -mx;
            my = -my;
        }
        if mx * mx + my * my < 1e-12 {
            return (ia, ib);
        }
        let na = support(poly_a, ka, mx, my, ia as i32);
        let nb = support(poly_b, kb, mx, my, ib as i32);
        if na == ia && nb == ib {
            return (ia, ib);
        }
        ia = na;
        ib = nb;
    }
    (ia, ib)
}

#[inline(always)]
fn cross(ox: f32, oy: f32, ax: f32, ay: f32, bx: f32, by: f32) -> f32 {
    (ax - ox) * (by - oy) - (ay - oy) * (bx - ox)
}

#[inline(always)]
fn emit_polygon(sc: &mut GeomScratch, use_b: bool, k: usize) {
    let poly = if use_b { &sc.poly_b } else { &sc.poly_a };
    let x0 = poly[0];
    let y0 = poly[1];
    sc.cmds.push(CMD_BEGIN_FIGURE);
    sc.coords.push(x0);
    sc.coords.push(y0);
    for i in 1..k {
        let px = if use_b { sc.poly_b[2 * i] } else { sc.poly_a[2 * i] };
        let py = if use_b { sc.poly_b[2 * i + 1] } else { sc.poly_a[2 * i + 1] };
        sc.cmds.push(CMD_LINE_TO);
        sc.coords.push(px);
        sc.coords.push(py);
    }
    sc.cmds.push(CMD_END_FIGURE);
}

#[inline(always)]
fn emit_positive_quad_or_hull(
    sc: &mut GeomScratch,
    ax: f32,
    ay: f32,
    bx: f32,
    by: f32,
    cx: f32,
    cy: f32,
    qx: f32,
    qy: f32,
) {
    let c0 = cross(ax, ay, bx, by, cx, cy);
    let c1 = cross(bx, by, cx, cy, qx, qy);
    let c2 = cross(cx, cy, qx, qy, ax, ay);
    let c3 = cross(qx, qy, ax, ay, bx, by);
    let all_pos = c0 >= -1e-6 && c1 >= -1e-6 && c2 >= -1e-6 && c3 >= -1e-6;
    let all_neg = c0 <= 1e-6 && c1 <= 1e-6 && c2 <= 1e-6 && c3 <= 1e-6;
    if all_pos || all_neg {
        let area = (ax * by - bx * ay) + (bx * cy - cx * by) + (cx * qy - qx * cy) + (qx * ay - ax * qy);
        if area.abs() <= 1e-6 {
            return;
        }
        sc.begin_figure(ax, ay);
        if area > 0.0 {
            sc.line_to(bx, by);
            sc.line_to(cx, cy);
            sc.line_to(qx, qy);
        } else {
            sc.line_to(qx, qy);
            sc.line_to(cx, cy);
            sc.line_to(bx, by);
        }
        sc.end_figure();
        return;
    }

    let mut px = [ax, bx, cx, qx];
    let mut py = [ay, by, cy, qy];
    for i in 1..4 {
        let tx = px[i];
        let ty = py[i];
        let mut j = i;
        while j > 0 && (px[j - 1] > tx || (px[j - 1] == tx && py[j - 1] > ty)) {
            px[j] = px[j - 1];
            py[j] = py[j - 1];
            j -= 1;
        }
        px[j] = tx;
        py[j] = ty;
    }
    let mut hx = [0.0f32; 8];
    let mut hy = [0.0f32; 8];
    let mut m = 0usize;
    for i in 0..4 {
        while m >= 2 && cross(hx[m - 2], hy[m - 2], hx[m - 1], hy[m - 1], px[i], py[i]) <= 0.0 {
            m -= 1;
        }
        hx[m] = px[i];
        hy[m] = py[i];
        m += 1;
    }
    let lower = m + 1;
    for i in (0..=2).rev() {
        while m >= lower && cross(hx[m - 2], hy[m - 2], hx[m - 1], hy[m - 1], px[i], py[i]) <= 0.0 {
            m -= 1;
        }
        hx[m] = px[i];
        hy[m] = py[i];
        m += 1;
    }
    let h_count = m - 1;
    if h_count < 3 {
        return;
    }
    sc.begin_figure(hx[0], hy[0]);
    for i in 1..h_count {
        sc.line_to(hx[i], hy[i]);
    }
    sc.end_figure();
}

#[unsafe(no_mangle)]
pub unsafe extern "C" fn nib_build_stroke_geometry(
    params: *const NativePenParams,
    points_ptr: *const InkPoint,
    point_count: i32,
) -> NativeGeomResult {
    if params.is_null() || points_ptr.is_null() || point_count <= 0 {
        return NativeGeomResult {
            runs: std::ptr::null(),
            run_count: 0,
            cmds: std::ptr::null(),
            cmd_count: 0,
            coords: std::ptr::null(),
            coord_count: 0,
        };
    }

    let p = unsafe { &*params };
    let pts = unsafe { std::slice::from_raw_parts(points_ptr, point_count as usize) };
    let lut = if !p.lut.is_null() {
        unsafe { &*(p.lut as *const [f32; 257]) }
    } else {
        return NativeGeomResult {
            runs: std::ptr::null(),
            run_count: 0,
            cmds: std::ptr::null(),
            cmd_count: 0,
            coords: std::ptr::null(),
            coord_count: 0,
        };
    };

    let n = pts.len();
    let kind = p.kind;
    let flags = p.flags;
    let base_r = p.width * 0.5;
    let min_ratio = if kind == PEN_HIGHLIGHTER {
        p.min_width_ratio.max(0.6)
    } else {
        p.min_width_ratio
    };
    let clamped_sens = p.tilt_sensitivity.clamp(0.0, 1.0);
    let sqrt_sens = if clamped_sens >= 1.0 {
        1.0
    } else if clamped_sens <= 0.0 {
        0.0
    } else {
        clamped_sens.sqrt()
    };
    let pressure_enabled = p.pressure_enabled != 0;
    let has_pressure = (flags & FLAG_HAS_PRESSURE) != 0;
    let speed_width = (flags & FLAG_SPEED_WIDTH) != 0;
    let need_speed = pressure_enabled && !has_pressure && speed_width;
    let tilt_active = kind != PEN_BALLPOINT && (flags & FLAG_HAS_TILT) != 0 && sqrt_sens > 0.0;
    let need_azimuth = tilt_active && !matches!(kind, PEN_FOUNTAIN | PEN_HIGHLIGHTER | PEN_CALLIGRAPHY);
    let has_twist = (flags & FLAG_HAS_TWIST) != 0;
    let ss = if p.speed_sensitivity.is_finite() {
        p.speed_sensitivity.clamp(0.0, 1.0)
    } else {
        0.0
    };
    let speed_sens_factor = ss * 0.65;

    GEOM_SCRATCH.with(|cell| {
        let mut sc = cell.borrow_mut();
        sc.fp.clear();
        sc.cx.clear();
        sc.cy.clear();
        sc.kept.clear();
        sc.runs.clear();
        sc.cmds.clear();
        sc.coords.clear();

        sc.fp.reserve(n);
        sc.cx.reserve(n);
        sc.cy.reserve(n);

        let mut sp_speed = 0.0f32;
        let mut sp_has_prev = false;
        let mut sp_px = 0.0f32;
        let mut sp_py = 0.0f32;
        let mut sp_pt = 0i32;

        let mut last_tx = f32::NAN;
        let mut last_ty = f32::NAN;
        let mut cached_t = 0.0f32;
        let mut cached_cos2 = 1.0f32;
        let mut cached_sin2 = 0.0f32;
        let mut cached_az = 0.0f32;

        for pt in pts {
            let spd = if need_speed {
                if !sp_has_prev {
                    sp_has_prev = true;
                    sp_px = pt.x;
                    sp_py = pt.y;
                    sp_pt = pt.time_ms;
                    sp_speed = 0.0;
                    0.0
                } else {
                    let dx = pt.x - sp_px;
                    let dy = pt.y - sp_py;
                    let dt = ((pt.time_ms as i64) - (sp_pt as i64)).max(1) as f32;
                    let inst = (dx * dx + dy * dy).sqrt() / dt;
                    sp_speed += (inst - sp_speed) * 0.3;
                    sp_px = pt.x;
                    sp_py = pt.y;
                    sp_pt = pt.time_ms;
                    sp_speed
                }
            } else {
                0.0
            };

            let (t, cos2_az, sin2_az, az) = if tilt_active {
                if pt.tilt_x != last_tx || pt.tilt_y != last_ty {
                    last_tx = pt.tilt_x;
                    last_ty = pt.tilt_y;
                    if last_tx != 0.0 || last_ty != 0.0 {
                        let tx = (last_tx.clamp(-89.0, 89.0) * DEG2RAD).tan();
                        let ty = (last_ty.clamp(-89.0, 89.0) * DEG2RAD).tan();
                        let mag2 = tx * tx + ty * ty;
                        if mag2 > 1e-8 {
                            let lean = mag2.sqrt().atan();
                            let raw_lean = (lean * (1.0 / TILT_SATURATION)).min(1.0);
                            cached_t = eval_lut(&sc.tables.broaden_lut, raw_lean) * sqrt_sens;
                            let inv_mag2 = 1.0 / mag2;
                            cached_cos2 = (tx * tx - ty * ty) * inv_mag2;
                            cached_sin2 = (2.0 * tx * ty) * inv_mag2;
                            cached_az = if need_azimuth { ty.atan2(tx) } else { 0.0 };
                        } else {
                            cached_t = 0.0;
                            cached_cos2 = 1.0;
                            cached_sin2 = 0.0;
                            cached_az = 0.0;
                        }
                    } else {
                        cached_t = 0.0;
                        cached_cos2 = 1.0;
                        cached_sin2 = 0.0;
                        cached_az = 0.0;
                    }
                }
                (cached_t, cached_cos2, cached_sin2, cached_az)
            } else {
                (0.0, 1.0, 0.0, 0.0)
            };

            let response = if !pressure_enabled {
                1.0
            } else if has_pressure {
                eval_pressure(lut, p.input_min, p.inv_span, pt.pressure)
            } else if speed_width {
                let s = if spd.is_finite() && spd > 0.0 {
                    (spd / FAST_SPEED).min(1.0)
                } else {
                    0.0
                };
                1.0 - speed_sens_factor * s
            } else {
                1.0
            };

            let width_factor = if pressure_enabled {
                min_ratio + (1.0 - min_ratio) * response
            } else {
                1.0
            };
            let r = base_r * width_factor;
            let recover = if t > 0.0 { 1.0 - (1.0 - t) * (1.0 - t) } else { 0.0 };
            let r_lean = r + (base_r - r).max(0.0) * recover;

            let fp = match kind {
                PEN_FOUNTAIN => {
                    let a0 = r_lean.max(0.15);
                    let b0 = (r_lean * 0.22).max(0.12);
                    let (rx, ry, mut angle) = if t <= 0.0 {
                        (a0, b0, FOUNTAIN_BASE_ANGLE)
                    } else {
                        let a_target = (r_lean + base_r * 5.6 * t).max(0.15);
                        let b_target = (r_lean * 0.22 + base_r * 1.30 * t).max(0.12);
                        blend_oriented_contact(
                            a0, b0, FOUNTAIN_BASE_ANGLE, sc.tables.fountain_cos2, sc.tables.fountain_sin2,
                            a_target, b_target, cos2_az, sin2_az,
                        )
                    };
                    if has_twist && pt.twist >= 0.0 {
                        angle += pt.twist * DEG2RAD;
                    }
                    Footprint { shape: SHAPE_ELLIPSE, rx: rx.max(0.15), ry: ry.max(0.12), angle, strength: 1.0 }
                }
                PEN_PENCIL => {
                    let shape = if t > 0.005 { SHAPE_ELLIPSE } else { SHAPE_CIRCLE };
                    let rx = (r_lean * (1.0 + 1.4 * t) + base_r * 8.0 * t).max(0.15);
                    let ry = (r_lean * (1.0 + 0.5 * t) + base_r * 1.15 * t).max(0.15);
                    let strength = if pressure_enabled { 0.3 + 0.7 * response } else { 0.85 };
                    let shade_fade = if t > 0.0 { eval_lut(&sc.tables.shade_fade_lut, t) } else { 0.0 };
                    Footprint {
                        shape,
                        rx,
                        ry,
                        angle: az,
                        strength: (strength * (1.0 - 0.82 * shade_fade)).clamp(0.16, 1.0),
                    }
                }
                PEN_HIGHLIGHTER => {
                    let half_short = p.width * 0.16 * width_factor;
                    let a0 = r_lean.max(0.5);
                    let b0 = half_short.max(0.3);
                    let (rx, ry, angle) = if t <= 0.0 {
                        (a0, b0, HIGHLIGHTER_BASE_ANGLE)
                    } else {
                        let a_target = (r_lean + base_r * 2.0 * t).max(0.5);
                        let b_target = (half_short * (1.0 + 2.4 * t) + base_r * 0.45 * t).max(0.3);
                        blend_oriented_contact(
                            a0, b0, HIGHLIGHTER_BASE_ANGLE, sc.tables.highlighter_cos2, sc.tables.highlighter_sin2,
                            a_target, b_target, -cos2_az, -sin2_az,
                        )
                    };
                    Footprint {
                        shape: SHAPE_RECT,
                        rx: rx.max(0.5),
                        ry: ry.max(0.3),
                        angle,
                        strength: if pressure_enabled { 0.45 + 0.55 * response } else { 0.8 },
                    }
                }
                PEN_BRUSH => {
                    let bristle_engage = (width_factor + (1.0 - width_factor) * (t * 2.2).min(1.0)).min(1.0);
                    let brush_r = r + (base_r - r).max(0.0) * (t * t);
                    let shape = if t > 0.005 { SHAPE_ELLIPSE } else { SHAPE_CIRCLE };
                    let rx = (brush_r + base_r * 5.2 * t * bristle_engage).max(0.15);
                    let flat_belly = base_r * 0.45 * t * t;
                    let ry = (r * (1.0 - 0.30 * t)).max(flat_belly).max(0.15);
                    Footprint { shape, rx, ry, angle: az, strength: 1.0 }
                }
                PEN_CALLIGRAPHY => {
                    let a0 = r_lean.max(0.3);
                    let b0 = (r_lean * 0.12).max(0.15);
                    let (rx, ry, mut angle) = if t <= 0.0 {
                        (a0, b0, CALLIGRAPHY_BASE_ANGLE)
                    } else {
                        let a_target = (r_lean + base_r * 3.8 * t).max(0.3);
                        let b_target = (r_lean * 0.12 + base_r * 0.22 * t).max(0.15);
                        blend_oriented_contact(
                            a0, b0, CALLIGRAPHY_BASE_ANGLE, sc.tables.calligraphy_cos2, sc.tables.calligraphy_sin2,
                            a_target, b_target, -cos2_az, -sin2_az,
                        )
                    };
                    if has_twist && pt.twist >= 0.0 {
                        angle += pt.twist * DEG2RAD;
                    }
                    Footprint { shape: SHAPE_RECT, rx: rx.max(0.3), ry: ry.max(0.15), angle, strength: 1.0 }
                }
                PEN_MARKER => {
                    let shape = if t > 0.005 { SHAPE_ELLIPSE } else { SHAPE_CIRCLE };
                    let rx = (r_lean + base_r * 4.0 * t).max(0.3);
                    let ry = (r_lean * (1.0 - 0.15 * t) + base_r * 0.45 * t).max(0.25);
                    Footprint {
                        shape,
                        rx,
                        ry,
                        angle: az,
                        strength: if pressure_enabled { 0.7 + 0.3 * response } else { 0.85 },
                    }
                }
                PEN_WATERCOLOR => {
                    let shape = if t > 0.005 { SHAPE_ELLIPSE } else { SHAPE_CIRCLE };
                    let rx = (r_lean + base_r * 4.8 * t).max(0.5);
                    let ry = (r_lean * (1.0 - 0.10 * t) + base_r * 0.65 * t).max(0.4);
                    let pigment = if pressure_enabled { 0.15 + 0.5 * response } else { 0.4 };
                    Footprint {
                        shape,
                        rx,
                        ry,
                        angle: az,
                        strength: (pigment * (1.0 - 0.35 * t)).clamp(0.08, 1.0),
                    }
                }
                _ => {
                    let rr = r.max(0.12);
                    Footprint { shape: SHAPE_CIRCLE, rx: rr, ry: rr, angle: 0.0, strength: 1.0 }
                }
            };

            sc.fp.push(fp);
            sc.cx.push(pt.x);
            sc.cy.push(pt.y);
        }

        let multiply = matches!(kind, PEN_PENCIL | PEN_HIGHLIGHTER | PEN_MARKER | PEN_WATERCOLOR);

        // Decimate
        sc.kept.push(0);
        let mut last = 0usize;
        let mut last_q = if multiply { quantize(sc.fp[0].strength) } else { 1.0 };
        if n > 2 {
            for i in 1..(n - 1) {
                let lf = sc.fp[last];
                let f = sc.fp[i];
                let dx = sc.cx[i] - sc.cx[last];
                let dy = sc.cy[i] - sc.cy[last];
                let min_dist = (0.2 * f.ry.min(lf.ry)).max(0.04);
                let mut keep = dx * dx + dy * dy > min_dist * min_dist
                    || (f.rx - lf.rx).abs() > 0.04 * f.rx.min(lf.rx).max(0.1)
                    || (f.ry - lf.ry).abs() > 0.04 * f.ry.min(lf.ry).max(0.1)
                    || angle_changed(lf.angle, f.angle);
                if !keep && multiply {
                    let q = quantize(f.strength);
                    if q != last_q {
                        keep = true;
                        last_q = q;
                    }
                } else if keep && multiply {
                    last_q = quantize(f.strength);
                }
                if keep {
                    sc.kept.push(i);
                    last = i;
                }
            }
        }
        if n > 1 {
            let last_idx = n - 1;
            let dx = sc.cx[last_idx] - sc.cx[last];
            let dy = sc.cy[last_idx] - sc.cy[last];
            if sc.kept.len() > 1 && dx * dx + dy * dy < 1e-6 && same_footprint(&sc.fp[last_idx], &sc.fp[last], multiply) {
                let kl = sc.kept.len();
                sc.kept[kl - 1] = last_idx;
            } else {
                sc.kept.push(last_idx);
            }
        }

        {
            let GeomScratch { ref fp, ref cx, ref cy, ref mut kept, .. } = *sc;
            thin(fp, cx, cy, kept, multiply);
        }

        let kept_count = sc.kept.len();
        if kept_count == 1 {
            let k = sc.kept[0];
            let f = sc.fp[k];
            let str_val = if multiply { quantize(f.strength) } else { 1.0 };
            let cmd_start = sc.cmds.len() as u32;
            if f.shape == SHAPE_CIRCLE {
                let x = sc.cx[k];
                let y = sc.cy[k];
                sc.add_circle(x, y, f.rx);
            } else {
                let x = sc.cx[k];
                let y = sc.cy[k];
                let GeomScratch { ref tables, ref mut poly_a, .. } = *sc;
                let pk = footprint_polygon(tables, &f, x, y, poly_a);
                emit_polygon(&mut sc, false, pk);
            }
            let cmd_count = sc.cmds.len() as u32 - cmd_start;
            sc.runs.push(NativeStrokeRun {
                base_color: p.color,
                strength: str_val,
                fill_color: if multiply { over_white(p.color, str_val) } else { p.color },
                multiply: if multiply { 1 } else { 0 },
                pad0: 0,
                pad1: 0,
                pad2: 0,
                cmd_start,
                cmd_count,
            });
        } else {
            let seg_count = kept_count - 1;
            let mut run_start = 0usize;
            let mut cached_index: isize = -1;
            let mut ka = 0usize;
            let mut poly_a_is_b = false;
            let mut end_sup_plus = -1i32;
            let mut end_sup_minus = -1i32;

            while run_start < seg_count {
                let level = if multiply {
                    quantize(sc.fp[sc.kept[run_start]].strength.max(sc.fp[sc.kept[run_start + 1]].strength))
                } else {
                    1.0
                };
                let mut run_end = run_start;
                if multiply {
                    while run_end + 1 < seg_count {
                        let nxt = quantize(sc.fp[sc.kept[run_end + 1]].strength.max(sc.fp[sc.kept[run_end + 2]].strength));
                        if nxt == level {
                            run_end += 1;
                        } else {
                            break;
                        }
                    }
                } else {
                    run_end = seg_count - 1;
                }

                let cmd_start = sc.cmds.len() as u32;
                let mut prev_swept = false;
                let mut has_in_norm = false;
                let (mut p1x, mut p1y, mut p2x, mut p2y) = (0.0f32, 0.0f32, 0.0f32, 0.0f32);

                for s in run_start..=run_end {
                    let a = sc.kept[s];
                    let b = sc.kept[s + 1];
                    let fa = sc.fp[a];
                    let fb = sc.fp[b];
                    if fa.shape == SHAPE_CIRCLE && fb.shape == SHAPE_CIRCLE {
                        let ax = sc.cx[a];
                        let ay = sc.cy[a];
                        let ra = fa.rx;
                        let bx = sc.cx[b];
                        let by = sc.cy[b];
                        let rb = fb.rx;
                        let (has_out_norm, n1x, n1y, n2x, n2y) = tangent_normals(ax, ay, ra, bx, by, rb);
                        if s == 0 || s == run_start || prev_swept {
                            sc.add_circle(ax, ay, ra);
                        } else {
                            let prev = sc.kept[s - 1];
                            let rp = sc.fp[prev].rx;
                            if !has_in_norm {
                                (has_in_norm, p1x, p1y, p2x, p2y) = tangent_normals(sc.cx[prev], sc.cy[prev], rp, ax, ay, ra);
                            }
                            if needs_joint(rp, ra, rb, has_in_norm, p1x, p1y, p2x, p2y, has_out_norm, n1x, n1y, n2x, n2y) {
                                sc.add_circle(ax, ay, ra);
                            }
                        }
                        if !has_out_norm {
                            if ra >= rb { sc.add_circle(ax, ay, ra); } else { sc.add_circle(bx, by, rb); }
                        } else {
                            let pax = ax + ra * n1x; let pay = ay + ra * n1y;
                            let pbx = bx + rb * n1x; let pby = by + rb * n1y;
                            let pcx = bx + rb * n2x; let pcy = by + rb * n2y;
                            let pdx = ax + ra * n2x; let pdy = ay + ra * n2y;
                            let area = (pax * pby - pbx * pay) + (pbx * pcy - pcx * pby) + (pcx * pdy - pdx * pcy) + (pdx * pay - pax * pdy);
                            sc.begin_figure(pax, pay);
                            if area >= 0.0 {
                                sc.line_to(pbx, pby);
                                sc.line_to(pcx, pcy);
                                sc.line_to(pdx, pdy);
                            } else {
                                sc.line_to(pdx, pdy);
                                sc.line_to(pcx, pcy);
                                sc.line_to(pbx, pby);
                            }
                            sc.end_figure();
                        }
                        if s == run_end {
                            sc.add_circle(bx, by, rb);
                        }
                        has_in_norm = has_out_norm;
                        p1x = n1x; p1y = n1y; p2x = n2x; p2y = n2y;
                        prev_swept = false;
                    } else {
                        let mut start_of_chain = s == run_start || !prev_swept;
                        let ax = sc.cx[a];
                        let ay = sc.cy[a];
                        let bx = sc.cx[b];
                        let by = sc.cy[b];
                        if cached_index != a as isize {
                            let GeomScratch { ref tables, ref mut poly_a, ref mut poly_b, .. } = *sc;
                            let dst = if poly_a_is_b { poly_b } else { poly_a };
                            ka = footprint_polygon(tables, &fa, ax, ay, dst);
                            start_of_chain = true;
                        }
                        let kb = {
                            let GeomScratch { ref tables, ref mut poly_a, ref mut poly_b, .. } = *sc;
                            let dst = if poly_a_is_b { poly_a } else { poly_b };
                            footprint_polygon(tables, &fb, bx, by, dst)
                        };

                        let dx = bx - ax;
                        let dy = by - ay;
                        let len = (dx * dx + dy * dy).sqrt();
                        if len <= 1e-5 {
                            emit_polygon(&mut sc, poly_a_is_b, ka);
                            end_sup_plus = -1;
                            end_sup_minus = -1;
                        } else {
                            let inv_len = 1.0 / len;
                            let nx = -dy * inv_len;
                            let ny = dx * inv_len;
                            let hint_plus = if start_of_chain { -1 } else { end_sup_plus };
                            let mut hint_minus = if start_of_chain { -1 } else { end_sup_minus };
                            let (ia, ib, ja, jb, pax, pay, pbx, pby, pcx, pcy, pqx, pqy) = {
                                let (pa, pb) = if poly_a_is_b {
                                    (&sc.poly_b, &sc.poly_a)
                                } else {
                                    (&sc.poly_a, &sc.poly_b)
                                };
                                let (ia, ib) = bitangent(pa, ka, pb, kb, nx, ny, hint_plus);
                                if hint_minus < 0 {
                                    let opp = ia + (ka >> 1);
                                    hint_minus = (if opp >= ka { opp - ka } else { opp }) as i32;
                                }
                                let (ja, jb) = bitangent(pa, ka, pb, kb, -nx, -ny, hint_minus);
                                (
                                    ia, ib, ja, jb,
                                    pa[2 * ia], pa[2 * ia + 1],
                                    pb[2 * ib], pb[2 * ib + 1],
                                    pb[2 * jb], pb[2 * jb + 1],
                                    pa[2 * ja], pa[2 * ja + 1],
                                )
                            };
                            if start_of_chain || ia as i32 != end_sup_plus || ja as i32 != end_sup_minus {
                                emit_polygon(&mut sc, poly_a_is_b, ka);
                            }
                            emit_positive_quad_or_hull(&mut sc, pax, pay, pbx, pby, pcx, pcy, pqx, pqy);
                            end_sup_plus = ib as i32;
                            end_sup_minus = jb as i32;
                        }

                        poly_a_is_b = !poly_a_is_b;
                        ka = kb;
                        cached_index = b as isize;
                        prev_swept = true;
                        has_in_norm = false;
                    }
                }
                if prev_swept {
                    emit_polygon(&mut sc, poly_a_is_b, ka);
                }
                let cmd_count = sc.cmds.len() as u32 - cmd_start;
                sc.runs.push(NativeStrokeRun {
                    base_color: p.color,
                    strength: level,
                    fill_color: if multiply { over_white(p.color, level) } else { p.color },
                    multiply: if multiply { 1 } else { 0 },
                    pad0: 0,
                    pad1: 0,
                    pad2: 0,
                    cmd_start,
                    cmd_count,
                });
                run_start = run_end + 1;
            }
        }

        NativeGeomResult {
            runs: sc.runs.as_ptr(),
            run_count: sc.runs.len() as i32,
            cmds: sc.cmds.as_ptr(),
            cmd_count: sc.cmds.len() as i32,
            coords: sc.coords.as_ptr(),
            coord_count: sc.coords.len() as i32,
        }
    })
}
