#![allow(non_snake_case)]

pub mod dark_picture;
pub mod dense;
pub mod eraser;
pub mod export_fmt;
pub mod ink_codec;
pub mod ink_pack;
pub mod outline;
pub mod region_fill;
pub mod shape_match;
pub mod stroke_geom;

#[unsafe(no_mangle)]
pub extern "C" fn nib_native_abi_version() -> u32 {
    1
}
