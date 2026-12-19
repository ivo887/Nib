//! Packs the ink of a backup: an adaptive arithmetic coder that predicts every number of a stroke from the ones before it.
//! Everything is integer arithmetic, so src/Nib.Core/Serialization/InkPack.cs writes and reads exactly the same bytes.

const N: usize = 6; // contexts that vote on every bit
const NODES: usize = 1024; // bits of one number: its size, sign and digits
const CHANNELS: usize = 9;
const HEADERS: usize = 16;

const CH_DT: usize = 0;
const CH_P: usize = 3; // 1 and 2 are x and y
const CH_TX: usize = 4;
const CH_TY: usize = 5;
const CH_TW: usize = 6;
const CH_FIRST: usize = 7; // where a stroke starts
const CH_MISC: usize = 8;

/// Steps of pens: pressure is stored with 16 bits, but a pen only knows these many levels.
const LEVELS: [i64; 5] = [0, 1024, 4096, 8191, 8192];

fn squash(d: i32) -> i32 {
    const T: [i32; 33] = [
        1, 2, 3, 6, 10, 16, 27, 45, 73, 120, 194, 310, 488, 747, 1101, 1546, 2047, 2549, 2994, 3348, 3607, 3785, 3901, 3975, 4022, 4050,
        4068, 4079, 4085, 4089, 4092, 4093, 4094,
    ];
    if d > 2047 {
        return 4095;
    }
    if d < -2047 {
        return 0;
    }
    let w = d & 127;
    let i = ((d >> 7) + 16) as usize;
    (T[i] * (128 - w) + T[i + 1] * w + 64) >> 7
}

struct Model {
    stretch: Vec<i16>,
    rate: [i32; 256],
    votes: Vec<u32>, // 22 bits of probability, 10 bits of how often it was seen
    weights: Vec<i32>,
    at: [usize; N],
    st: [i32; N],
    set: usize,
    pr: i32,
}

impl Model {
    fn new() -> Self {
        let mut stretch = vec![0i16; 4096];
        let mut pi = 0usize;
        for x in -2047..=2047 {
            let v = squash(x) as usize;
            while pi <= v {
                stretch[pi] = x as i16;
                pi += 1;
            }
        }
        while pi < 4096 {
            stretch[pi] = 2047;
            pi += 1;
        }
        let mut rate = [0i32; 256];
        for (i, r) in rate.iter_mut().enumerate() {
            *r = (131072 / (2 * i as i32 + 3)).max(0);
        }
        Model {
            stretch,
            rate,
            votes: vec![1u32 << 31; 1 << 22],
            weights: vec![(1 << 16) * 2 / N as i32; N * NODES * CHANNELS],
            at: [0; N],
            st: [0; N],
            set: 0,
            pr: 2048,
        }
    }

    #[inline]
    fn predict(&mut self, ch: usize, node: usize, ctx: &[u32; N]) -> u32 {
        self.set = (ch * NODES + node) * N;
        let mut dot: i64 = 0;
        for i in 0..N {
            let h = ctx[i].wrapping_add(node as u32).wrapping_mul(0x9E37_79B1);
            let at = ((h ^ (h >> 15)) & 0x3F_FFFF) as usize;
            self.at[i] = at;
            let s = self.stretch[(self.votes[at] >> 20) as usize] as i32;
            self.st[i] = s;
            dot += s as i64 * self.weights[self.set + i] as i64;
        }
        self.pr = squash(((dot >> 16) as i32).clamp(-2047, 2047));
        // 16 bits, and never certain
        ((self.pr as u32) * 16 + 8).clamp(32, 65535 - 32)
    }

    #[inline]
    fn update(&mut self, bit: u32) {
        let err = ((bit as i32) << 12) - self.pr;
        for i in 0..N {
            let w = &mut self.weights[self.set + i];
            *w += (self.st[i] * err + 0x400) >> 11;
            let v = &mut self.votes[self.at[i]];
            let n = (*v & 1023) as usize;
            let p = (*v >> 10) as i32;
            let target = (bit << 22) as i32;
            let p = (p + (((target - p) >> 3) as i64 * self.rate[n] as i64 >> 13) as i32).clamp(0, (1 << 22) - 1);
            *v = ((p as u32) << 10) | (if n < 250 { n + 1 } else { n }) as u32;
        }
    }
}

struct Coder<'a> {
    m: Model,
    lo: u32,
    hi: u32,
    x: u32,
    out: Vec<u8>,
    src: &'a [u8],
    pos: usize,
    decode: bool,
}

impl<'a> Coder<'a> {
    fn new(src: &'a [u8], decode: bool) -> Self {
        let mut c = Coder { m: Model::new(), lo: 0, hi: u32::MAX, x: 0, out: Vec::new(), src, pos: 0, decode };
        if decode {
            for _ in 0..4 {
                c.x = (c.x << 8) | c.next();
            }
        }
        c
    }

    /// Reading well past the end: the data is damaged.
    fn ended(&self) -> bool {
        self.decode && self.pos > self.src.len() + 64
    }

    fn next(&mut self) -> u32 {
        let b = self.src.get(self.pos).copied().unwrap_or(0) as u32;
        self.pos += 1;
        b
    }

    #[inline]
    fn bit(&mut self, ch: usize, node: usize, ctx: &[u32; N], bit: u32) -> u32 {
        let p = self.m.predict(ch, node, ctx);
        let mid = self.lo + ((self.hi - self.lo) as u64 * p as u64 >> 16) as u32;
        let bit = if self.decode { (self.x <= mid) as u32 } else { bit };
        if bit == 1 {
            self.hi = mid;
        } else {
            self.lo = mid + 1;
        }
        self.m.update(bit);
        while (self.lo ^ self.hi) & 0xFF00_0000 == 0 {
            if self.decode {
                self.x = (self.x << 8) | self.next();
            } else {
                self.out.push((self.hi >> 24) as u8);
            }
            self.lo <<= 8;
            self.hi = (self.hi << 8) | 255;
        }
        bit
    }

    fn finish(&mut self) {
        let lo = self.lo;
        self.out.extend_from_slice(&[(lo >> 24) as u8 + ((lo & 0xFF_FFFF) != 0) as u8, 0, 0, 0]);
    }

    /// A signed number: how many digits it has, its sign, then the digits from the highest down.
    fn num(&mut self, ch: usize, keys: &[u32; N], v: i64) -> i64 {
        let mut ctx = [0u32; N];
        for i in 0..N {
            ctx[i] = (keys[i].wrapping_mul(16).wrapping_add(i as u32).wrapping_mul(CHANNELS as u32).wrapping_add(ch as u32)).wrapping_mul(0x2C1B_3C6D);
        }
        let mag = v.unsigned_abs();
        let size = 64 - mag.leading_zeros() as usize;
        let mut k = 0;
        while k < 48 && self.bit(ch, k, &ctx, (size > k) as u32) == 1 {
            k += 1;
        }
        if k == 0 {
            return 0;
        }
        let neg = self.bit(ch, 48 + k, &ctx, (v < 0) as u32);
        let mut r: u64 = 1;
        for d in (0..k - 1).rev() {
            let done = k - 2 - d;
            // The first three digits depend on each other, the rest is close to noise.
            let node = if done < 3 { 128 + k * 8 + (1 << done) + (r as usize & ((1 << done) - 1)) } else { 640 + d };
            let b = self.bit(ch, node, &ctx, (mag >> d) as u32 & 1);
            r = (r << 1) | b as u64;
        }
        if neg == 1 { -(r as i64) } else { r as i64 }
    }
}

/// Small and large numbers as one of a few sizes, with the sign.
#[inline]
fn q(v: i64) -> u32 {
    let m = v.unsigned_abs();
    let s = match m {
        0 => 0,
        1 => 1,
        2 => 2,
        3..=4 => 3,
        5..=7 => 4,
        8..=12 => 5,
        13..=20 => 6,
        21..=36 => 7,
        37..=70 => 8,
        71..=150 => 9,
        151..=400 => 10,
        _ => 11,
    };
    if v < 0 { 12 + s } else { s }
}

#[inline]
fn uq(v: i64) -> u32 {
    q(v.abs())
}

/// v * a / b, rounded to the nearest, away from zero in the middle.
#[inline]
fn scale(v: i64, a: i64, b: i64) -> i64 {
    if b <= 0 {
        return v;
    }
    let n = v * a;
    if n >= 0 { (n + b / 2) / b } else { -((-n + b / 2) / b) }
}

#[derive(Clone, Copy, Default)]
struct Pt {
    v: [i64; 7], // dt, then the differences of x, y, pressure, tilt x, tilt y, twist
}

#[derive(Default)]
struct Ink {
    header: Vec<u8>,
    n: usize,
    pts: Vec<Pt>,
}

fn uvar(d: &[u8], o: &mut usize) -> Option<u64> {
    let mut r = 0u64;
    let mut s = 0;
    loop {
        let b = *d.get(*o)?;
        *o += 1;
        r |= ((b & 127) as u64) << s;
        if b < 128 {
            return Some(r);
        }
        s += 7;
        if s > 56 {
            return None;
        }
    }
}

fn put_uvar(out: &mut Vec<u8>, mut v: u64) {
    while v >= 128 {
        out.push(v as u8 | 128);
        v >>= 7;
    }
    out.push(v as u8);
}

fn zig(v: i64) -> u64 {
    ((v << 1) ^ (v >> 63)) as u64
}

fn header_len(d: &[u8]) -> Option<usize> {
    let mut o = 12;
    if *d.first()? != 1 {
        return None;
    }
    if *d.get(11)? == 3 {
        o += 1 + *d.get(12)? as usize * 4;
    }
    o += 11;
    if o <= d.len() && o < 1200 { Some(o) } else { None }
}

fn flags(h: &[u8]) -> (bool, bool) {
    (h[2] & 2 != 0, h[2] & 4 != 0)
}

fn write_ink(ink: &Ink, out: &mut Vec<u8>) {
    out.extend_from_slice(&ink.header);
    put_uvar(out, ink.n as u64);
    let (tilt, twist) = flags(&ink.header);
    for p in &ink.pts {
        for c in 1..=3 {
            put_uvar(out, zig(p.v[c]));
        }
        if tilt {
            put_uvar(out, zig(p.v[4]));
            put_uvar(out, zig(p.v[5]));
        }
        if twist {
            put_uvar(out, zig(p.v[6]));
        }
        put_uvar(out, p.v[0] as u64);
    }
}

/// The numbers of a stroke, or None when writing them again would not give exactly the same bytes.
fn read_ink(d: &[u8]) -> Option<Ink> {
    let mut o = header_len(d)?;
    let header = d[..o].to_vec();
    let n = uvar(d, &mut o)? as usize;
    if n == 0 || n > d.len() {
        return None;
    }
    let (tilt, twist) = flags(&header);
    let mut ink = Ink { header, n, pts: Vec::with_capacity(n) };
    let mut sum = [0i64; 7];
    for _ in 0..n {
        let mut p = Pt::default();
        for c in 1..7 {
            if (c == 4 || c == 5) && !tilt || c == 6 && !twist {
                continue;
            }
            let u = uvar(d, &mut o)?;
            p.v[c] = (u >> 1) as i64 ^ -((u & 1) as i64);
        }
        p.v[0] = uvar(d, &mut o)? as i64;
        for c in 0..7 {
            sum[c] += p.v[c];
            // Small enough that no product below can overflow.
            if p.v[c].abs() > 1 << 30 || sum[c].abs() > 1 << 30 {
                return None;
            }
        }
        ink.pts.push(p);
    }
    let mut again = Vec::with_capacity(d.len());
    write_ink(&ink, &mut again);
    if o == d.len() && again == d { Some(ink) } else { None }
}

/// Pressure as a step of the pen, or -1 when it is none of its steps.
fn to_step(p: i64, levels: i64) -> i64 {
    let k = (p * levels + 32767) / 65535;
    if from_step(k, levels) == p { k } else { -1 }
}

fn from_step(k: i64, levels: i64) -> i64 {
    // Rounded to the nearest, and to the even number in the middle, as the app does.
    let n = k * 65535;
    let (w, r) = (n / levels, n % levels);
    if r * 2 > levels || r * 2 == levels && w & 1 == 1 { w + 1 } else { w }
}

struct Pack<'a> {
    c: Coder<'a>,
    headers: Vec<Vec<u8>>,
    end: [i64; 3],
    start: [i64; 3],
    levels: usize,
}

impl<'a> Pack<'a> {
    fn new(src: &'a [u8], decode: bool) -> Self {
        Pack { c: Coder::new(src, decode), headers: Vec::new(), end: [0; 3], start: [0; 3], levels: 0 }
    }

    fn misc(&mut self, what: u32, ctx: u32, v: i64) -> i64 {
        self.c.num(CH_MISC, &[what, what | ctx << 4, what, what | ctx << 4, what, what], v)
    }

    fn bytes(&mut self, b: &[u8]) -> Vec<u8> {
        let n = self.misc(1, 0, b.len() as i64).clamp(0, 1 << 30) as usize;
        let mut out = Vec::new();
        let mut last = 0;
        for i in 0..n {
            if self.c.ended() {
                break;
            }
            last = self.misc(2, last + 1, b.get(i).copied().unwrap_or(0) as i64) as u8 as u32;
            out.push(last as u8);
        }
        out
    }

    fn blob(&mut self, d: &[u8]) -> Vec<u8> {
        let decode = self.c.decode;
        let ink = if decode { None } else { read_ink(d) };
        let raw = self.misc(0, 0, (!decode && ink.is_none()) as i64);
        if raw != 0 {
            return self.bytes(d);
        }
        let ink = self.ink(ink.unwrap_or_default());
        let mut out = Vec::new();
        if decode {
            write_ink(&ink, &mut out);
        }
        out
    }

    fn ink(&mut self, mut ink: Ink) -> Ink {
        let decode = self.c.decode;
        // Most strokes are written with one of the last few pens.
        let known = self.headers.iter().position(|h| *h == ink.header).unwrap_or(self.headers.len());
        let known = self.misc(3, 0, known as i64) as usize;
        if known >= self.headers.len() {
            let h = std::mem::take(&mut ink.header);
            ink.header = self.bytes(&h);
            if ink.header.len() < 3 {
                ink.header = vec![0; 23]; // damaged data
            }
        } else {
            ink.header = self.headers.remove(known);
        }
        self.headers.insert(0, ink.header.clone());
        self.headers.truncate(HEADERS);
        ink.n = self.misc(4, 0, ink.n as i64).clamp(1, 1 << 24) as usize;

        let mut levels = 0;
        if !decode {
            for (i, &l) in LEVELS.iter().enumerate().skip(1) {
                let mut p = 0;
                if ink.pts.iter().all(|t| {
                    p += t.v[3];
                    p >= 0 && to_step(p, l) >= 0
                }) {
                    levels = i;
                    break;
                }
            }
        }
        self.levels = (self.misc(5, self.levels as u32, levels as i64) as usize).min(LEVELS.len() - 1);
        let level = LEVELS[self.levels];
        let (tilt, twist) = flags(&ink.header);

        let mut at = [0i64; 7]; // sums of the differences
        let mut step = 0i64; // pressure in steps of the pen
        let mut d = [[0i64; 7]; 4]; // the last four differences, the newest first; pressure in steps
        let mut r = [[0i64; 7]; 2]; // how far the last two guesses were off
        for i in 0..ink.n {
            if self.c.ended() {
                break;
            }
            let mut p = if decode { Pt::default() } else { ink.pts[i] };
            let age = (i as u32).min(3);
            if i == 0 {
                for c in 0..2 {
                    let from = if c == 0 { self.end[0] } else { self.start[1] };
                    p.v[c + 1] = from + self.c.num(CH_FIRST, &[c as u32; N], p.v[c + 1] - from);
                }
                p.v[0] = self.c.num(CH_FIRST, &[2; N], p.v[0]);
                self.start = [p.v[1], p.v[2], 0];
            } else {
                let h = [uq(d[0][0]), uq(d[1][0]), uq(d[2][0]), uq(d[3][0])];
                let small = |v: i64| v.clamp(0, 63) as u32;
                p.v[0] = self.c.num(
                    CH_DT,
                    &[
                        small(d[0][0]) | small(d[1][0]) << 6 | small(d[2][0]) << 12 | small(d[3][0]) << 18,
                        small(d[0][0]) | small(d[1][0]) << 6,
                        small(d[0][0]) | small(d[1][0]) << 6 | small(d[2][0]) << 12,
                        small(d[0][0] + d[1][0]) | small(d[2][0] + d[3][0]) << 6,
                        (at[0] % 15) as u32 | small(d[0][0]) << 6,
                        h[0] | h[1] << 5 | h[2] << 10 | h[3] << 15,
                    ],
                    p.v[0],
                );
            }
            let dt = p.v[0];
            if i > 0 {
                for c in 1..=2 {
                    let o = 3 - c;
                    // On with the same speed, and with the speed over two steps: pens report alternating steps.
                    let a = if age < 2 { d[0][c] } else { scale(d[0][c], dt, d[0][0]) };
                    let b = if age < 3 { a } else { scale(d[0][c] + d[1][c], dt, d[0][0] + d[1][0]) };
                    let turn = a - b;
                    let guess = if age < 2 { 0 } else { a + scale(turn, 1, 3) };
                    let other = if c == 2 { r[0][1] } else { r[0][2] };
                    let (r0, r1) = (r[0][c], r[1][c]);
                    let speed = d[0][1].abs() + d[0][2].abs();
                    let left = ((ink.n - i) as u32).min(3);
                    let k = age | left << 2;
                    let now = self.c.num(
                        c,
                        &[
                            q(r0) | q(r1) << 5 | k << 10,
                            q(turn) | uq(r0) << 5 | k << 10,
                            uq(speed) | uq(r0 + r1) << 5 | uq(other) << 10 | k << 15,
                            q(other) | q(d[0][o]) << 5 | uq(r0) << 10 | age << 15,
                            (guess.clamp(-40, 40) + 40) as u32 | (dt.clamp(0, 7) as u32) << 7 | uq(speed) << 10,
                            uq(r0.abs() + r1.abs() + other.abs()) | k << 5,
                        ],
                        p.v[c] - guess,
                    );
                    p.v[c] = guess + now;
                    r[1][c] = r0;
                    r[0][c] = now;
                }
            }
            {
                let was = if level > 0 { step } else { at[3] };
                let want = at[3] + p.v[3];
                let want = if level > 0 && !decode { to_step(want, level) } else { want };
                let guess = was + if i < 2 { 0 } else { scale(d[0][3], 1, 2) };
                let left = ((ink.n - i) as u32).min(6);
                let shift = if level > 0 { 0 } else { 4 };
                let high = (was >> shift >> 6).clamp(0, 255) as u32;
                let (r0, r1) = (r[0][3], r[1][3]);
                let now = self.c.num(
                    CH_P,
                    &[
                        q(r0) | q(r1) << 5 | age << 10,
                        q(d[0][3]) | q(d[1][3]) << 5 | left << 10,
                        high | uq(r0) << 8 | left << 13,
                        q(d[0][3]) | high >> 2 << 5 | age << 12,
                        uq(r0.abs() + r1.abs()) | left << 5 | age << 8,
                        uq(d[0][1].abs() + d[0][2].abs()) | q(r0) << 5 | left << 10,
                    ],
                    want - guess,
                );
                let is = guess + now;
                p.v[3] = if level > 0 { from_step(is, level) - at[3] } else { is - at[3] };
                d[3] = d[2];
                d[2] = d[1];
                d[1] = d[0];
                for c in 0..3 {
                    d[0][c] = p.v[c];
                }
                d[0][3] = if i == 0 { 0 } else { is - was };
                step = is;
                r[1][3] = r0;
                r[0][3] = if i == 0 { 0 } else { now };
            }
            for c in 4..7 {
                if c < 6 && !tilt || c == 6 && !twist {
                    continue;
                }
                let (a, b) = (d[1][c], d[2][c]);
                let o = if c == 5 { p.v[4] } else { d[1][5] };
                p.v[c] = self.c.num(
                    [CH_TX, CH_TY, CH_TW][c - 4],
                    &[
                        q(a) | q(b) << 5 | age << 10,
                        q(a) | q(o) << 5 | age << 10,
                        q(a + b) | q(d[3][c]) << 5 | age << 10,
                        (at[c].clamp(-900, 900) + 900) as u32 | age << 11 | q(a) << 13,
                        uq(d[0][1].abs() + d[0][2].abs()) | q(a) << 5 | age << 10,
                        age,
                    ],
                    p.v[c],
                );
                d[0][c] = if i == 0 { 0 } else { p.v[c] };
            }
            for c in 0..7 {
                at[c] = at[c].wrapping_add(p.v[c]);
            }
            if i == 0 {
                d[0] = [0; 7];
            }
            if decode {
                ink.pts.push(p);
            }
        }
        self.end = [at[1], at[2], 0];
        ink
    }
}

fn pack(data: &[u8], lengths: &[i32]) -> Vec<u8> {
    let mut p = Pack::new(&[], false);
    let mut o = 0;
    for &n in lengths {
        p.blob(&data[o..o + n as usize]);
        o += n as usize;
    }
    p.c.finish();
    p.c.out
}

fn unpack(data: &[u8], count: usize, limit: usize) -> Option<(Vec<u8>, Vec<i32>)> {
    let mut p = Pack::new(data, true);
    let mut out = Vec::new();
    let mut lengths = Vec::with_capacity(count.min(1 << 20));
    for _ in 0..count {
        let b = p.blob(&[]);
        if out.len() + b.len() > limit || p.c.ended() {
            return None;
        }
        lengths.push(b.len() as i32);
        out.extend_from_slice(&b);
    }
    Some((out, lengths))
}

/// Packs `count` blobs that follow each other in `data`. Returns the packed length, or -1 when `out` is too small.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn nib_ink_pack(data: *const u8, lengths: *const i32, count: i32, out: *mut u8, capacity: i32) -> i32 {
    if count <= 0 {
        return 0;
    }
    unsafe {
        let lengths = std::slice::from_raw_parts(lengths, count as usize);
        let total: usize = lengths.iter().map(|&n| n as usize).sum();
        let packed = pack(std::slice::from_raw_parts(data, total), lengths);
        if packed.len() > capacity as usize {
            return -1;
        }
        std::ptr::copy_nonoverlapping(packed.as_ptr(), out, packed.len());
        packed.len() as i32
    }
}

/// The reverse. Returns the length of all blobs together, or -1 for damaged data or an `out` that is too small.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn nib_ink_unpack(data: *const u8, size: i32, count: i32, lengths: *mut i32, out: *mut u8, capacity: i32) -> i32 {
    if count <= 0 || size <= 0 {
        return -1;
    }
    unsafe {
        match unpack(std::slice::from_raw_parts(data, size as usize), count as usize, capacity as usize) {
            Some((b, l)) => {
                std::ptr::copy_nonoverlapping(b.as_ptr(), out, b.len());
                std::ptr::copy_nonoverlapping(l.as_ptr(), lengths, l.len());
                b.len() as i32
            }
            None => -1,
        }
    }
}
