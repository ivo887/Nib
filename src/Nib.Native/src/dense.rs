//! One layer of the letter model (src/Nib.Core/Writing/LetterNet.cs): weighted sums and a bias, with everything below zero cut off.

/// Eight sums side by side, added up at the end in order: the C# version does the same, so both give exactly the same numbers.
/// `inputs` is a multiple of 8.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn nib_dense(weights: *const f32, bias: *const f32, x: *const f32, inputs: i32, y: *mut f32, outputs: i32, positive: u8) -> i32 {
    if inputs <= 0 || outputs <= 0 {
        return 0;
    }
    let n = inputs as usize;
    unsafe {
        let x = std::slice::from_raw_parts(x, n);
        for o in 0..outputs as usize {
            let w = std::slice::from_raw_parts(weights.add(o * n), n);
            let mut s = [0.0f32; 8];
            for (a, b) in x.chunks_exact(8).zip(w.chunks_exact(8)) {
                for k in 0..8 {
                    s[k] += a[k] * b[k];
                }
            }
            let mut v = *bias.add(o);
            for k in s {
                v += k;
            }
            *y.add(o) = if positive != 0 && !(v > 0.0) { 0.0 } else { v };
        }
    }
    outputs
}
