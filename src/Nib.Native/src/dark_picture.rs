//! Shows a scanned or PDF page on dark paper: lightness turned around, hue kept. Must give the same bytes as
//! `DarkPicture.InvertManaged` in Nib.Core.

#[inline(always)]
fn mix(paper: i32, ink: i32, v: i32) -> u8 {
    ((paper * (255 - v) + ink * v + 127) / 255) as u8
}

fn invert(px: &mut [u8], paper: u32, ink: u32) {
    let ch = |c: u32, shift: u32| ((c >> shift) & 0xFF) as i32;
    let p = [ch(paper, 0), ch(paper, 8), ch(paper, 16)];
    let i = [ch(ink, 0), ch(ink, 8), ch(ink, 16)];
    for q in px.chunks_exact_mut(4) {
        let (b, g, r) = (q[0] as i32, q[1] as i32, q[2] as i32);
        let flip = 255 - b.max(g).max(r) - b.min(g).min(r);
        q[0] = mix(p[0], i[0], b + flip);
        q[1] = mix(p[1], i[1], g + flip);
        q[2] = mix(p[2], i[2], r + flip);
    }
}

/// # Safety
/// `bgra` must point to `pixels * 4` writable bytes (it may be null when `pixels` is 0).
#[unsafe(no_mangle)]
pub unsafe extern "C" fn nib_dark_picture(bgra: *mut u8, pixels: i32, paper: u32, ink: u32) {
    if bgra.is_null() || pixels <= 0 {
        return;
    }
    let px = unsafe { std::slice::from_raw_parts_mut(bgra, pixels as usize * 4) };
    invert(px, paper, ink);
}
