use std::cell::RefCell;

use crate::region_fill::InkPoint;
use crate::stroke_geom::{
    nib_build_stroke_geometry, NativePenParams, CMD_ADD_CIRCLE, CMD_BEGIN_FIGURE, CMD_END_FIGURE,
    CMD_LINE_TO, GEOM_SCRATCH,
};

#[repr(C)]
#[derive(Clone, Copy)]
pub struct NativeExportRun {
    pub base_color: u32,
    pub strength: f32,
    pub fill_color: u32,
    pub multiply: u8,
    pub pad0: u8,
    pub pad1: u8,
    pub pad2: u8,
    pub byte_start: u32,
    pub byte_len: u32,
}

#[repr(C)]
pub struct NativeExportResult {
    pub runs: *const NativeExportRun,
    pub run_count: i32,
    pub bytes: *const u8,
    pub byte_len: i32,
}

const KAPPA: f32 = 0.55228475;

struct ExportScratch {
    runs: Vec<NativeExportRun>,
    bytes: Vec<u8>,
}

impl ExportScratch {
    fn new() -> Self {
        Self {
            runs: Vec::with_capacity(16),
            bytes: Vec::with_capacity(32768),
        }
    }
}

thread_local! {
    static EXPORT_SCRATCH: RefCell<ExportScratch> = RefCell::new(ExportScratch::new());
}

#[inline(always)]
fn push_num(out: &mut Vec<u8>, v: f32, trailing_space: bool) {
    if !v.is_finite() || v.abs() < 0.0005 {
        out.push(b'0');
        if trailing_space {
            out.push(b' ');
        }
        return;
    }
    let abs = v.abs();
    if abs < 1_000_000.0 {
        let scaled = ((abs as f64) * 1000.0 + 0.5) as u32;
        if scaled == 0 {
            out.push(b'0');
            if trailing_space {
                out.push(b' ');
            }
            return;
        }
        if v < 0.0 {
            out.push(b'-');
        }
        let mut int_part = scaled / 1000;
        let frac = scaled - int_part * 1000;
        if int_part == 0 {
            out.push(b'0');
        } else {
            let start = out.len();
            while int_part > 0 {
                let q = int_part / 10;
                out.push(b'0' + (int_part - q * 10) as u8);
                int_part = q;
            }
            out[start..].reverse();
        }
        if frac != 0 {
            out.push(b'.');
            let d1 = frac / 100;
            let rem = frac - d1 * 100;
            let d2 = rem / 10;
            let d3 = rem - d2 * 10;
            out.push(b'0' + d1 as u8);
            if d2 != 0 || d3 != 0 {
                out.push(b'0' + d2 as u8);
                if d3 != 0 {
                    out.push(b'0' + d3 as u8);
                }
            }
        }
        if trailing_space {
            out.push(b' ');
        }
        return;
    }
    // Fallback for huge numbers
    let mut s = format!("{:.3}", v);
    if s.contains('.') {
        while s.ends_with('0') {
            s.pop();
        }
        if s.ends_with('.') {
            s.pop();
        }
    }
    out.extend_from_slice(s.as_bytes());
    if trailing_space {
        out.push(b' ');
    }
}

#[unsafe(no_mangle)]
pub unsafe extern "C" fn nib_build_stroke_pdf(
    params: *const NativePenParams,
    points_ptr: *const InkPoint,
    point_count: i32,
) -> NativeExportResult {
    let geom = unsafe { nib_build_stroke_geometry(params, points_ptr, point_count) };
    if geom.run_count <= 0 {
        return NativeExportResult {
            runs: std::ptr::null(),
            run_count: 0,
            bytes: std::ptr::null(),
            byte_len: 0,
        };
    }

    GEOM_SCRATCH.with(|g_cell| {
        let g = g_cell.borrow();
        EXPORT_SCRATCH.with(|e_cell| {
            let mut ex = e_cell.borrow_mut();
            ex.runs.clear();
            ex.bytes.clear();

            let mut coord_idx = 0usize;
            for run in g.runs.iter() {
                let byte_start = ex.bytes.len() as u32;
                let end_cmd = (run.cmd_start + run.cmd_count) as usize;
                for c in (run.cmd_start as usize)..end_cmd {
                    match g.cmds[c] {
                        CMD_BEGIN_FIGURE => {
                            let x = g.coords[coord_idx];
                            let y = g.coords[coord_idx + 1];
                            coord_idx += 2;
                            push_num(&mut ex.bytes, x, true);
                            push_num(&mut ex.bytes, y, true);
                            ex.bytes.extend_from_slice(b"m\n");
                        }
                        CMD_LINE_TO => {
                            let x = g.coords[coord_idx];
                            let y = g.coords[coord_idx + 1];
                            coord_idx += 2;
                            push_num(&mut ex.bytes, x, true);
                            push_num(&mut ex.bytes, y, true);
                            ex.bytes.extend_from_slice(b"l\n");
                        }
                        CMD_END_FIGURE => {
                            ex.bytes.extend_from_slice(b"h\n");
                        }
                        CMD_ADD_CIRCLE => {
                            let cx = g.coords[coord_idx];
                            let cy = g.coords[coord_idx + 1];
                            let r = g.coords[coord_idx + 2];
                            coord_idx += 3;
                            let k = r * KAPPA;
                            push_num(&mut ex.bytes, cx + r, true);
                            push_num(&mut ex.bytes, cy, true);
                            ex.bytes.extend_from_slice(b"m\n");

                            push_num(&mut ex.bytes, cx + r, true);
                            push_num(&mut ex.bytes, cy + k, true);
                            push_num(&mut ex.bytes, cx + k, true);
                            push_num(&mut ex.bytes, cy + r, true);
                            push_num(&mut ex.bytes, cx, true);
                            push_num(&mut ex.bytes, cy + r, true);
                            ex.bytes.extend_from_slice(b"c\n");

                            push_num(&mut ex.bytes, cx - k, true);
                            push_num(&mut ex.bytes, cy + r, true);
                            push_num(&mut ex.bytes, cx - r, true);
                            push_num(&mut ex.bytes, cy + k, true);
                            push_num(&mut ex.bytes, cx - r, true);
                            push_num(&mut ex.bytes, cy, true);
                            ex.bytes.extend_from_slice(b"c\n");

                            push_num(&mut ex.bytes, cx - r, true);
                            push_num(&mut ex.bytes, cy - k, true);
                            push_num(&mut ex.bytes, cx - k, true);
                            push_num(&mut ex.bytes, cy - r, true);
                            push_num(&mut ex.bytes, cx, true);
                            push_num(&mut ex.bytes, cy - r, true);
                            ex.bytes.extend_from_slice(b"c\n");

                            push_num(&mut ex.bytes, cx + k, true);
                            push_num(&mut ex.bytes, cy - r, true);
                            push_num(&mut ex.bytes, cx + r, true);
                            push_num(&mut ex.bytes, cy - k, true);
                            push_num(&mut ex.bytes, cx + r, true);
                            push_num(&mut ex.bytes, cy, true);
                            ex.bytes.extend_from_slice(b"c\nh\n");
                        }
                        _ => {}
                    }
                }
                let byte_len = ex.bytes.len() as u32 - byte_start;
                ex.runs.push(NativeExportRun {
                    base_color: run.base_color,
                    strength: run.strength,
                    fill_color: run.fill_color,
                    multiply: run.multiply,
                    pad0: 0,
                    pad1: 0,
                    pad2: 0,
                    byte_start,
                    byte_len,
                });
            }

            NativeExportResult {
                runs: ex.runs.as_ptr(),
                run_count: ex.runs.len() as i32,
                bytes: ex.bytes.as_ptr(),
                byte_len: ex.bytes.len() as i32,
            }
        })
    })
}

#[unsafe(no_mangle)]
pub unsafe extern "C" fn nib_build_stroke_svg(
    params: *const NativePenParams,
    points_ptr: *const InkPoint,
    point_count: i32,
) -> NativeExportResult {
    let geom = unsafe { nib_build_stroke_geometry(params, points_ptr, point_count) };
    if geom.run_count <= 0 {
        return NativeExportResult {
            runs: std::ptr::null(),
            run_count: 0,
            bytes: std::ptr::null(),
            byte_len: 0,
        };
    }

    GEOM_SCRATCH.with(|g_cell| {
        let g = g_cell.borrow();
        EXPORT_SCRATCH.with(|e_cell| {
            let mut ex = e_cell.borrow_mut();
            ex.runs.clear();
            ex.bytes.clear();

            let mut coord_idx = 0usize;
            for run in g.runs.iter() {
                let byte_start = ex.bytes.len() as u32;
                let end_cmd = (run.cmd_start + run.cmd_count) as usize;
                for c in (run.cmd_start as usize)..end_cmd {
                    match g.cmds[c] {
                        CMD_BEGIN_FIGURE => {
                            let x = g.coords[coord_idx];
                            let y = g.coords[coord_idx + 1];
                            coord_idx += 2;
                            ex.bytes.push(b'M');
                            push_num(&mut ex.bytes, x, true);
                            push_num(&mut ex.bytes, y, false);
                        }
                        CMD_LINE_TO => {
                            let x = g.coords[coord_idx];
                            let y = g.coords[coord_idx + 1];
                            coord_idx += 2;
                            ex.bytes.push(b'L');
                            push_num(&mut ex.bytes, x, true);
                            push_num(&mut ex.bytes, y, false);
                        }
                        CMD_END_FIGURE => {
                            ex.bytes.push(b'Z');
                        }
                        CMD_ADD_CIRCLE => {
                            let cx = g.coords[coord_idx];
                            let cy = g.coords[coord_idx + 1];
                            let r = g.coords[coord_idx + 2];
                            coord_idx += 3;
                            ex.bytes.push(b'M');
                            push_num(&mut ex.bytes, cx - r, true);
                            push_num(&mut ex.bytes, cy, false);
                            ex.bytes.push(b'A');
                            push_num(&mut ex.bytes, r, true);
                            push_num(&mut ex.bytes, r, false);
                            ex.bytes.extend_from_slice(b" 0 1 1 ");
                            push_num(&mut ex.bytes, cx + r, true);
                            push_num(&mut ex.bytes, cy, false);
                            ex.bytes.push(b'A');
                            push_num(&mut ex.bytes, r, true);
                            push_num(&mut ex.bytes, r, false);
                            ex.bytes.extend_from_slice(b" 0 1 1 ");
                            push_num(&mut ex.bytes, cx - r, true);
                            push_num(&mut ex.bytes, cy, false);
                            ex.bytes.push(b'Z');
                        }
                        _ => {}
                    }
                }
                let byte_len = ex.bytes.len() as u32 - byte_start;
                ex.runs.push(NativeExportRun {
                    base_color: run.base_color,
                    strength: run.strength,
                    fill_color: run.fill_color,
                    multiply: run.multiply,
                    pad0: 0,
                    pad1: 0,
                    pad2: 0,
                    byte_start,
                    byte_len,
                });
            }

            NativeExportResult {
                runs: ex.runs.as_ptr(),
                run_count: ex.runs.len() as i32,
                bytes: ex.bytes.as_ptr(),
                byte_len: ex.bytes.len() as i32,
            }
        })
    })
}
