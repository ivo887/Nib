//! Finds which outline a drawn one resembles most: every start point, both directions, and the best turn and stretch for each.
//! Only + - * / and sqrt on f64, so src/Nib.Core/Ink/ShapeMatch.cs gives exactly the same numbers.

/// Points of every outline.
pub const N: usize = 64;

#[repr(C)]
#[derive(Clone, Copy)]
pub struct Match {
    /// Mean squared distance as a share of the size of the drawing, or 2 when nothing fits.
    pub err: f64,
    /// The direction the template's x axis is turned to.
    pub ux: f64,
    pub uy: f64,
    /// Stretch along the template's own axes.
    pub sx: f64,
    pub sy: f64,
}

/// `p` and each template: N points as x, y, around their mean. `closed` outlines may start anywhere.
/// `min_cos`: how far each template may be turned (-1: freely).
pub fn best(p: &[f64], t: &[f64], closed: bool, min_cos: f64) -> Match {
    let mut out = Match { err: 2.0, ux: 1.0, uy: 0.0, sx: 1.0, sy: 1.0 };
    let (mut pp, mut t11, mut t22) = (0.0f64, 0.0f64, 0.0f64);
    for i in 0..N {
        pp += p[2 * i] * p[2 * i] + p[2 * i + 1] * p[2 * i + 1];
        t11 += t[2 * i] * t[2 * i];
        t22 += t[2 * i + 1] * t[2 * i + 1];
    }
    if !(pp > 0.0) || !(t11 > 0.0) || !(t22 > 0.0) {
        return out;
    }
    let shifts = if closed { N } else { 1 };
    for dir in 0..2 {
        for shift in 0..shifts {
            let (mut m11, mut m21, mut m12, mut m22) = (0.0f64, 0.0f64, 0.0f64, 0.0f64);
            for i in 0..N {
                let k = if dir == 0 { (i + shift) % N } else { (2 * N - 1 - i - shift) % N };
                let (x, y, a, b) = (p[2 * i], p[2 * i + 1], t[2 * k], t[2 * k + 1]);
                m11 += x * a;
                m21 += y * a;
                m12 += x * b;
                m22 += y * b;
            }
            // The turn u that explains most: the main axis of a 2x2 matrix.
            let a = m11 * m11 / t11 + m22 * m22 / t22;
            let b = m11 * m21 / t11 - m22 * m12 / t22;
            let d = m21 * m21 / t11 + m12 * m12 / t22;
            let half = (a - d) * 0.5;
            let root = (half * half + b * b).sqrt();
            let gain = (a + d) * 0.5 + root;
            let err = 1.0 - gain / pp;
            if !(err < out.err) {
                continue;
            }
            let (mut ux, mut uy) = if half >= 0.0 { (half + root, b) } else { (b, root - half) };
            let len = (ux * ux + uy * uy).sqrt();
            if !(len > 0.0) {
                continue;
            }
            ux /= len;
            uy /= len;
            let mut sx = (ux * m11 + uy * m21) / t11;
            let mut sy = (ux * m22 - uy * m12) / t22;
            if sx < 0.0 && sy < 0.0 {
                ux = -ux;
                uy = -uy;
                sx = -sx;
                sy = -sy;
            }
            // Mirrored, or stretched beyond recognition.
            if !(sx > 0.0) || !(sy > 0.0) || sx > 2.6 * sy || sy > 2.6 * sx || ux < min_cos {
                continue;
            }
            out = Match { err, ux, uy, sx, sy };
        }
    }
    out
}

/// The best fit of each of `count` templates.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn nib_shape_match(p: *const f64, templates: *const f64, min_cos: *const f64, count: i32, closed: u8, out: *mut Match) -> i32 {
    if count <= 0 {
        return 0;
    }
    unsafe {
        let p = std::slice::from_raw_parts(p, 2 * N);
        for i in 0..count as usize {
            let t = std::slice::from_raw_parts(templates.add(i * 2 * N), 2 * N);
            *out.add(i) = best(p, t, closed != 0, *min_cos.add(i));
        }
    }
    count
}
