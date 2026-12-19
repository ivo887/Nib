use crate::region_fill::InkPoint;

const POS_SCALE: f32 = 64.0;
const PRESSURE_SCALE: f32 = 65535.0;
const ANGLE_SCALE: f32 = 10.0;
const INV_POS_SCALE: f32 = 1.0 / POS_SCALE;
const INV_PRESSURE_SCALE: f32 = 1.0 / PRESSURE_SCALE;
const INV_ANGLE_SCALE: f32 = 1.0 / ANGLE_SCALE;

#[inline(always)]
unsafe fn read_uvar(data: &[u8], pos: &mut usize) -> Option<u64> {
    let p = *pos;
    if p >= data.len() {
        return None;
    }
    let b0 = unsafe { *data.get_unchecked(p) };
    if b0 < 0x80 {
        *pos = p + 1;
        return Some(b0 as u64);
    }
    if p + 1 < data.len() {
        let b1 = unsafe { *data.get_unchecked(p + 1) };
        if b1 < 0x80 {
            *pos = p + 2;
            return Some(((b0 & 0x7F) as u64) | ((b1 as u64) << 7));
        }
    }
    let mut val = 0u64;
    let mut shift = 0u32;
    let mut cur = p;
    loop {
        if cur >= data.len() || shift >= 64 {
            return None;
        }
        let b = unsafe { *data.get_unchecked(cur) };
        cur += 1;
        if shift == 63 && b > 1 {
            return None; // more than 64 bits: damaged data
        }
        val |= ((b & 0x7F) as u64) << shift;
        if b < 0x80 {
            *pos = cur;
            return Some(val);
        }
        shift += 7;
    }
}

#[inline(always)]
unsafe fn read_svar(data: &[u8], pos: &mut usize) -> Option<i64> {
    let v = unsafe { read_uvar(data, pos)? };
    Some(((v >> 1) as i64) ^ -((v & 1) as i64))
}

#[unsafe(no_mangle)]
pub unsafe extern "C" fn nib_ink_decode_points(
    data_ptr: *const u8,
    data_len: i32,
    start_pos: i32,
    point_count: i32,
    has_tilt: u8,
    has_twist: u8,
    out_pts_ptr: *mut InkPoint,
    out_min_x: *mut f32,
    out_min_y: *mut f32,
    out_max_x: *mut f32,
    out_max_y: *mut f32,
) -> i32 {
    if data_ptr.is_null() || out_pts_ptr.is_null() || data_len <= 0 || start_pos < 0 || point_count <= 0 {
        return -1;
    }
    let data = unsafe { std::slice::from_raw_parts(data_ptr, data_len as usize) };
    let pts = unsafe { std::slice::from_raw_parts_mut(out_pts_ptr, point_count as usize) };
    let mut pos = start_pos as usize;

    let mut px: i64 = 0;
    let mut py: i64 = 0;
    let mut pp: i64 = 0;
    let mut ptx: i64 = 0;
    let mut pty: i64 = 0;
    let mut ptw: i64 = 0;
    let mut pt: i64 = 0;

    let mut min_px = i64::MAX;
    let mut max_px = i64::MIN;
    let mut min_py = i64::MAX;
    let mut max_py = i64::MIN;

    let tilt = has_tilt != 0;
    let twist = has_twist != 0;

    for i in 0..(point_count as usize) {
        let Some(dx) = (unsafe { read_svar(data, &mut pos) }) else { return -1; };
        let Some(dy) = (unsafe { read_svar(data, &mut pos) }) else { return -1; };
        let Some(dp) = (unsafe { read_svar(data, &mut pos) }) else { return -1; };
        px += dx;
        py += dy;
        pp += dp;
        if px < min_px { min_px = px; }
        if px > max_px { max_px = px; }
        if py < min_py { min_py = py; }
        if py > max_py { max_py = py; }
        if tilt {
            let Some(dtx) = (unsafe { read_svar(data, &mut pos) }) else { return -1; };
            let Some(dty) = (unsafe { read_svar(data, &mut pos) }) else { return -1; };
            ptx += dtx;
            pty += dty;
        }
        if twist {
            let Some(dtw) = (unsafe { read_svar(data, &mut pos) }) else { return -1; };
            ptw += dtw;
        }
        let Some(dt) = (unsafe { read_uvar(data, &mut pos) }) else { return -1; };
        pt = if dt > (i32::MAX as i64 - pt) as u64 {
            i32::MAX as i64
        } else {
            pt + dt as i64
        };
        pts[i] = InkPoint {
            x: (px as f32) * INV_POS_SCALE,
            y: (py as f32) * INV_POS_SCALE,
            pressure: (pp as f32) * INV_PRESSURE_SCALE,
            tilt_x: if tilt { (ptx as f32) * INV_ANGLE_SCALE } else { 0.0 },
            tilt_y: if tilt { (pty as f32) * INV_ANGLE_SCALE } else { 0.0 },
            twist: if twist {
                if ptw < 0 { -1.0 } else { (ptw as f32) * INV_ANGLE_SCALE }
            } else {
                -1.0
            },
            time_ms: pt as i32,
        };
    }

    unsafe {
        *out_min_x = (min_px as f32) * INV_POS_SCALE;
        *out_min_y = (min_py as f32) * INV_POS_SCALE;
        *out_max_x = (max_px as f32) * INV_POS_SCALE;
        *out_max_y = (max_py as f32) * INV_POS_SCALE;
    }
    pos as i32
}

#[inline(always)]
fn q_round(v: f32, scale: f32) -> i64 {
    if v.is_finite() {
        (v * scale).round_ties_even() as i64
    } else {
        0
    }
}

#[inline(always)]
unsafe fn write_uvar(buf: *mut u8, pos: &mut usize, mut v: u64) {
    let mut p = *pos;
    if v < 0x80 {
        unsafe { *buf.add(p) = v as u8; }
        *pos = p + 1;
        return;
    }
    if v < 0x4000 {
        unsafe {
            *buf.add(p) = (v | 0x80) as u8;
            *buf.add(p + 1) = (v >> 7) as u8;
        }
        *pos = p + 2;
        return;
    }
    while v >= 0x80 {
        unsafe { *buf.add(p) = (v | 0x80) as u8; }
        p += 1;
        v >>= 7;
    }
    unsafe { *buf.add(p) = v as u8; }
    *pos = p + 1;
}

#[inline(always)]
unsafe fn write_svar(buf: *mut u8, pos: &mut usize, v: i64) {
    let uv = ((v << 1) ^ (v >> 63)) as u64;
    unsafe { write_uvar(buf, pos, uv); }
}

#[unsafe(no_mangle)]
pub unsafe extern "C" fn nib_ink_encode_points(
    pts_ptr: *const InkPoint,
    point_count: i32,
    has_tilt: u8,
    has_twist: u8,
    out_buf: *mut u8,
    out_cap: i32,
) -> i32 {
    if pts_ptr.is_null() || out_buf.is_null() || point_count <= 0 {
        return -1;
    }
    // Worst-case per point: 7 varints * 10 bytes = 70 bytes.
    if (out_cap as i64) < (point_count as i64) * 70 {
        return -1;
    }
    let pts = unsafe { std::slice::from_raw_parts(pts_ptr, point_count as usize) };
    let tilt = has_tilt != 0;
    let twist = has_twist != 0;

    let mut px: i64 = 0;
    let mut py: i64 = 0;
    let mut pp: i64 = 0;
    let mut ptx: i64 = 0;
    let mut pty: i64 = 0;
    let mut ptw: i64 = 0;
    let mut pt: i64 = 0;
    let mut pos: usize = 0;

    for p in pts {
        let x = q_round(p.x, POS_SCALE);
        let y = q_round(p.y, POS_SCALE);
        let pr = q_round(p.pressure.clamp(0.0, 1.0), PRESSURE_SCALE);
        unsafe {
            write_svar(out_buf, &mut pos, x - px);
            write_svar(out_buf, &mut pos, y - py);
            write_svar(out_buf, &mut pos, pr - pp);
        }
        px = x;
        py = y;
        pp = pr;
        if tilt {
            let tx = q_round(p.tilt_x, ANGLE_SCALE);
            let ty = q_round(p.tilt_y, ANGLE_SCALE);
            unsafe {
                write_svar(out_buf, &mut pos, tx - ptx);
                write_svar(out_buf, &mut pos, ty - pty);
            }
            ptx = tx;
            pty = ty;
        }
        if twist {
            let tw = if p.twist < 0.0 { -1 } else { q_round(p.twist, ANGLE_SCALE) };
            unsafe { write_svar(out_buf, &mut pos, tw - ptw); }
            ptw = tw;
        }
        let t = (p.time_ms as i64).max(pt);
        unsafe { write_uvar(out_buf, &mut pos, (t - pt) as u64); }
        pt = t;
    }
    pos as i32
}
