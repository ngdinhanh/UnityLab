// Pure-Rust PNG codec, pixel diff/overlay, Set-of-Mark UI annotation, contact sheet / filmstrip
// stitcher, and full `take_shot_full` engine (exact port of tools/imagediff.mjs + tools/client/inspect.mjs:takeShot).

use std::fs;
use std::path::{Path, PathBuf};
use std::thread;
use std::time::{Duration, Instant};

use crate::bridge::data_dir;
use crate::bridge_wait::{
    call_with_retry, has_cap, ui_snapshot, wait_for_png_file, wait_status_or_bridge,
};
use crate::json::JsonValue;
use crate::native_cmds::norm_display;
use crate::zlib::{crc32, zlib_compress, zlib_decompress};

const PNG_SIG: [u8; 8] = [137, 80, 78, 71, 13, 10, 26, 10];

#[derive(Clone, Debug)]
pub struct RgbaImage {
    pub width: usize,
    pub height: usize,
    pub data: Vec<u8>, // width * height * 4 RGBA8
}

// ---------- PNG Reader / Writer ----------

pub fn read_png(file: &Path) -> Result<RgbaImage, String> {
    let buf = fs::read(file).map_err(|e| format!("cannot read {}: {e}", file.display()))?;
    if buf.len() < 8 || buf[..8] != PNG_SIG {
        return Err(format!("{} is not a PNG", file.display()));
    }
    let mut pos = 8usize;
    let mut width = 0usize;
    let mut height = 0usize;
    let mut depth = 0u8;
    let mut color_type = 0u8;
    let mut interlace = 0u8;
    let mut saw_ihdr = false;
    let mut palette: Option<&[u8]> = None;
    let mut trns: Option<&[u8]> = None;
    let mut idat = Vec::new();

    while pos < buf.len() {
        if pos + 8 > buf.len() {
            return Err(format!("{}: truncated PNG chunk header", file.display()));
        }
        let len = u32::from_be_bytes([buf[pos], buf[pos + 1], buf[pos + 2], buf[pos + 3]]) as usize;
        let kind = &buf[pos + 4..pos + 8];
        if len > 0x7FFF_FFFF || pos + 12 + len > buf.len() {
            return Err(format!("{}: invalid or truncated PNG chunk", file.display()));
        }
        let body = &buf[pos + 8..pos + 8 + len];
        match kind {
            b"IHDR" => {
                if body.len() < 13 {
                    return Err(format!("{}: truncated PNG IHDR", file.display()));
                }
                saw_ihdr = true;
                width = u32::from_be_bytes([body[0], body[1], body[2], body[3]]) as usize;
                height = u32::from_be_bytes([body[4], body[5], body[6], body[7]]) as usize;
                depth = body[8];
                color_type = body[9];
                interlace = body[12];
            }
            b"PLTE" => palette = Some(body),
            b"tRNS" => trns = Some(body),
            b"IDAT" => idat.extend_from_slice(body),
            b"IEND" => break,
            _ => {}
        }
        pos += 12 + len;
    }

    if !saw_ihdr || width == 0 || height == 0 || width > 32768 || height > 32768 {
        return Err(format!("{}: invalid PNG dimensions {width}x{height}", file.display()));
    }
    if depth != 8 || interlace != 0 {
        return Err(format!(
            "{}: only 8-bit non-interlaced PNG is supported (got {depth}-bit{})",
            file.display(),
            if interlace != 0 { ", interlaced" } else { "" }
        ));
    }
    let channels: usize = match color_type {
        0 => 1,
        2 => 3,
        3 => 1,
        4 => 2,
        6 => 4,
        _ => return Err(format!("{}: PNG color type {color_type} is not supported", file.display())),
    };
    if color_type == 3 {
        let ok_plte = palette.map(|p| p.len() >= 3 && p.len() % 3 == 0).unwrap_or(false);
        if !ok_plte {
            return Err(format!("{}: indexed PNG missing valid PLTE palette", file.display()));
        }
    }
    if idat.is_empty() {
        return Err(format!("{}: PNG missing IDAT data", file.display()));
    }

    let stride = width * channels;
    let expected = (stride + 1) * height;
    let max_out = (256 * 1024 * 1024).min((expected + 4096).max(1024 * 1024));
    let raw = zlib_decompress(&idat, max_out)?;
    if raw.len() < expected {
        return Err(format!("{}: truncated PNG image data", file.display()));
    }

    let mut px = vec![0u8; stride * height];
    let mut prev = vec![0u8; stride];
    let mut idx = 0usize;
    for y in 0..height {
        let filter = raw[idx];
        idx += 1;
        let line_start = y * stride;
        for x in 0..stride {
            let v = raw[idx] as i32;
            idx += 1;
            let a = if x >= channels {
                px[line_start + x - channels] as i32
            } else {
                0
            };
            let b = prev[x] as i32;
            let c = if x >= channels {
                prev[x - channels] as i32
            } else {
                0
            };
            let p = match filter {
                0 => v,
                1 => v + a,
                2 => v + b,
                3 => v + ((a + b) >> 1),
                4 => {
                    let e = a + b - c;
                    let pa = (e - a).abs();
                    let pb = (e - b).abs();
                    let pc = (e - c).abs();
                    v + if pa <= pb && pa <= pc {
                        a
                    } else if pb <= pc {
                        b
                    } else {
                        c
                    }
                }
                _ => return Err(format!("{}: unknown PNG filter {filter}", file.display())),
            };
            px[line_start + x] = (p & 255) as u8;
        }
        prev.copy_from_slice(&px[line_start..line_start + stride]);
    }

    let mut data = vec![0u8; width * height * 4];
    for j in 0..(width * height) {
        let s = j * channels;
        let k = j * 4;
        match color_type {
            6 => {
                data[k..k + 4].copy_from_slice(&px[s..s + 4]);
            }
            2 => {
                data[k] = px[s];
                data[k + 1] = px[s + 1];
                data[k + 2] = px[s + 2];
                data[k + 3] = 255;
            }
            0 => {
                data[k] = px[s];
                data[k + 1] = px[s];
                data[k + 2] = px[s];
                data[k + 3] = 255;
            }
            4 => {
                data[k] = px[s];
                data[k + 1] = px[s];
                data[k + 2] = px[s];
                data[k + 3] = px[s + 1];
            }
            3 => {
                let plte = palette.unwrap();
                let e = px[s] as usize;
                if e * 3 + 2 >= plte.len() {
                    return Err(format!("{}: PNG palette index {e} out of bounds", file.display()));
                }
                data[k] = plte[e * 3];
                data[k + 1] = plte[e * 3 + 1];
                data[k + 2] = plte[e * 3 + 2];
                data[k + 3] = trns.and_then(|t| t.get(e).copied()).unwrap_or(255);
            }
            _ => unreachable!(),
        }
    }
    Ok(RgbaImage { width, height, data })
}

fn png_chunk(kind: &[u8; 4], body: &[u8], out: &mut Vec<u8>) {
    out.extend_from_slice(&(body.len() as u32).to_be_bytes());
    let crc_start = out.len();
    out.extend_from_slice(kind);
    out.extend_from_slice(body);
    let c = crc32(&out[crc_start..]);
    out.extend_from_slice(&c.to_be_bytes());
}

pub fn write_png(file: &Path, img: &RgbaImage) -> Result<(), String> {
    let mut ihdr = [0u8; 13];
    ihdr[0..4].copy_from_slice(&(img.width as u32).to_be_bytes());
    ihdr[4..8].copy_from_slice(&(img.height as u32).to_be_bytes());
    ihdr[8] = 8; // 8-bit
    ihdr[9] = 6; // RGBA
    let stride = img.width * 4;
    let mut raw = vec![0u8; (stride + 1) * img.height];
    for y in 0..img.height {
        let src_off = y * stride;
        let dst_off = y * (stride + 1);
        raw[dst_off] = 1; // PNG Sub filter
        for x in 0..4.min(stride) {
            raw[dst_off + 1 + x] = img.data[src_off + x];
        }
        for x in 4..stride {
            raw[dst_off + 1 + x] = img.data[src_off + x].wrapping_sub(img.data[src_off + x - 4]);
        }
    }
    let idat = zlib_compress(&raw);
    let mut out = Vec::with_capacity(8 + 25 + 12 + idat.len() + 12);
    out.extend_from_slice(&PNG_SIG);
    png_chunk(b"IHDR", &ihdr, &mut out);
    png_chunk(b"IDAT", &idat, &mut out);
    png_chunk(b"IEND", &[], &mut out);
    if let Some(p) = file.parent() {
        let _ = fs::create_dir_all(p);
    }
    fs::write(file, &out).map_err(|e| format!("failed to write {}: {e}", file.display()))
}

// ---------- Bilinear Resize (premultiplied alpha) ----------

fn resize_rgba(src: &RgbaImage, dst_w: usize, dst_h: usize) -> RgbaImage {
    if src.width == dst_w && src.height == dst_h {
        return src.clone();
    }
    let mut out = vec![0u8; dst_w * dst_h * 4];
    let sw = src.width;
    let sh = src.height;
    let sd = &src.data;
    let x_scale = (sw as f64) / (dst_w as f64);
    let y_scale = (sh as f64) / (dst_h as f64);
    for y in 0..dst_h {
        let sy = (((y as f64) + 0.5) * y_scale - 0.5).clamp(0.0, (sh - 1) as f64);
        let y0 = sy.floor() as usize;
        let y1 = (y0 + 1).min(sh - 1);
        let fy = sy - (y0 as f64);
        for x in 0..dst_w {
            let sx = (((x as f64) + 0.5) * x_scale - 0.5).clamp(0.0, (sw - 1) as f64);
            let x0 = sx.floor() as usize;
            let x1 = (x0 + 1).min(sw - 1);
            let fx = sx - (x0 as f64);
            let w00 = (1.0 - fx) * (1.0 - fy);
            let w10 = fx * (1.0 - fy);
            let w01 = (1.0 - fx) * fy;
            let w11 = fx * fy;
            let i00 = (y0 * sw + x0) * 4;
            let i10 = (y0 * sw + x1) * 4;
            let i01 = (y1 * sw + x0) * 4;
            let i11 = (y1 * sw + x1) * 4;
            let a00 = sd[i00 + 3] as f64;
            let a10 = sd[i10 + 3] as f64;
            let a01 = sd[i01 + 3] as f64;
            let a11 = sd[i11 + 3] as f64;
            let a = w00 * a00 + w10 * a10 + w01 * a01 + w11 * a11;
            let k = (y * dst_w + x) * 4;
            if a <= 0.5 {
                out[k..k + 4].fill(0);
            } else {
                for ch in 0..3 {
                    let v = (w00 * (sd[i00 + ch] as f64) * a00
                        + w10 * (sd[i10 + ch] as f64) * a10
                        + w01 * (sd[i01 + ch] as f64) * a01
                        + w11 * (sd[i11 + ch] as f64) * a11)
                        / a;
                    out[k + ch] = v.round().clamp(0.0, 255.0) as u8;
                }
                out[k + 3] = a.round().clamp(0.0, 255.0) as u8;
            }
        }
    }
    RgbaImage {
        width: dst_w,
        height: dst_h,
        data: out,
    }
}

// ---------- Pixel Diff & Reference Comparison ----------

pub fn compare_png(
    actual_file: &Path,
    golden_file: &Path,
    tolerance: i32,
    threshold: f64,
    diff_out: Option<&Path>,
) -> JsonValue {
    let a = match read_png(actual_file) {
        Ok(i) => i,
        Err(e) => return JsonValue::obj(vec![("ok", JsonValue::Bool(false)), ("error", JsonValue::Str(e))]),
    };
    let g = match read_png(golden_file) {
        Ok(i) => i,
        Err(e) => return JsonValue::obj(vec![("ok", JsonValue::Bool(false)), ("error", JsonValue::Str(e))]),
    };
    if a.width != g.width || a.height != g.height {
        return JsonValue::obj(vec![
            ("ok", JsonValue::Bool(false)),
            ("same", JsonValue::Bool(false)),
            (
                "error",
                JsonValue::Str(format!(
                    "size differs: screenshot {}x{}, reference {}x{} (shoot at the reference size, or update the reference)",
                    a.width, a.height, g.width, g.height
                )),
            ),
        ]);
    }
    let total = a.width * a.height;
    let mut diff_pixels = 0usize;
    let mut x0 = usize::MAX;
    let mut y0 = usize::MAX;
    let mut x1 = 0usize;
    let mut y1 = 0usize;
    let mut out_buf = diff_out.map(|_| vec![0u8; a.data.len()]);
    for i in 0..total {
        let k = i * 4;
        let d = (a.data[k] as i32 - g.data[k] as i32)
            .abs()
            .max((a.data[k + 1] as i32 - g.data[k + 1] as i32).abs())
            .max((a.data[k + 2] as i32 - g.data[k + 2] as i32).abs())
            .max((a.data[k + 3] as i32 - g.data[k + 3] as i32).abs());
        let bad = d > tolerance;
        if bad {
            diff_pixels += 1;
            let x = i % a.width;
            let y = i / a.width;
            if x < x0 { x0 = x; }
            if y < y0 { y0 = y; }
            if x > x1 { x1 = x; }
            if y > y1 { y1 = y; }
        }
        if let Some(ref mut ob) = out_buf {
            if bad {
                ob[k] = 255;
                ob[k + 1] = 0;
                ob[k + 2] = 0;
                ob[k + 3] = 255;
            } else {
                let l = (((a.data[k] as f64 * 3.0 + a.data[k + 1] as f64 * 6.0 + a.data[k + 2] as f64)
                    / 10.0)
                    * 0.35
                    + 140.0)
                    .clamp(0.0, 255.0) as u8;
                ob[k] = l;
                ob[k + 1] = l;
                ob[k + 2] = l;
                ob[k + 3] = 255;
            }
        }
    }
    let ratio = (diff_pixels as f64) / (total.max(1) as f64);
    let mut res = JsonValue::obj(vec![
        ("ok", JsonValue::Bool(ratio <= threshold)),
        ("same", JsonValue::Bool(diff_pixels == 0)),
        ("ratio", JsonValue::Float(ratio)),
        ("diffPixels", JsonValue::Int(diff_pixels as i64)),
        ("total", JsonValue::Int(total as i64)),
        ("tolerance", JsonValue::Int(tolerance as i64)),
        ("threshold", JsonValue::Float(threshold)),
        ("width", JsonValue::Int(a.width as i64)),
        ("height", JsonValue::Int(a.height as i64)),
    ]);
    if diff_pixels > 0 {
        res.set(
            "box",
            JsonValue::Array(vec![
                JsonValue::Int(x0 as i64),
                JsonValue::Int(y0 as i64),
                JsonValue::Int(x1 as i64),
                JsonValue::Int(y1 as i64),
            ]),
        );
        if let (Some(dp), Some(ob)) = (diff_out, out_buf) {
            let _ = write_png(
                dp,
                &RgbaImage {
                    width: a.width,
                    height: a.height,
                    data: ob,
                },
            );
            res.set("diff", JsonValue::Str(norm_display(dp)));
        }
    }
    res
}

fn inspect_ref_anomalies(r: &RgbaImage) -> Vec<String> {
    let mut warnings = Vec::new();
    let total = r.width * r.height;
    if total == 0 {
        return warnings;
    }
    let d = &r.data;
    let mut trans = 0usize;
    let mut same_first = 0usize;
    let mut qt = [0usize; 4];
    let mut qn = [0usize; 4];
    let mx = r.width >> 1;
    let my = r.height >> 1;
    let (r0, g0, b0, a0) = (d[0] as i32, d[1] as i32, d[2] as i32, d[3] as i32);
    for y in 0..r.height {
        let qy = if y < my { 0 } else { 2 };
        for x in 0..r.width {
            let k = (y * r.width + x) * 4;
            let q = qy + if x < mx { 0 } else { 1 };
            qn[q] += 1;
            if d[k + 3] < 16 {
                trans += 1;
                qt[q] += 1;
            }
            if (d[k] as i32 - r0).abs() <= 2
                && (d[k + 1] as i32 - g0).abs() <= 2
                && (d[k + 2] as i32 - b0).abs() <= 2
                && (d[k + 3] as i32 - a0).abs() <= 2
            {
                same_first += 1;
            }
        }
    }
    let tr = (trans as f64) / (total as f64);
    let mut max_q = 0.0f64;
    for q in 0..4 {
        if qn[q] >= 16 {
            max_q = max_q.max((qt[q] as f64) / (qn[q] as f64));
        }
    }
    if tr >= 0.05 || max_q >= 0.75 {
        let q_note = if max_q >= 0.75 {
            format!(", up to {:.0}% in one quadrant", max_q * 100.0)
        } else {
            String::new()
        };
        warnings.push(format!(
            "reference image has {:.1}% transparent pixels ({trans}/{total}{q_note}): check if PSD layers were hidden when exporting",
            tr * 100.0
        ));
    } else if total >= 64 && a0 >= 16 && (same_first as f64) / (total as f64) >= 0.99 {
        warnings.push(format!(
            "reference image is {:.1}% a single flat color: check if UI/foreground PSD layers were hidden",
            (same_first as f64) * 100.0 / (total as f64)
        ));
    }
    warnings
}

pub fn compare_ref_png(
    actual_file: &Path,
    ref_file: &Path,
    region: Option<[i32; 4]>,
    fit: &str,
    tolerance: i32,
    threshold: f64,
    diff_out: Option<&Path>,
    overlay_out: Option<&Path>,
) -> JsonValue {
    if !ref_file.is_file() {
        return JsonValue::obj(vec![
            ("ok", JsonValue::Bool(false)),
            ("same", JsonValue::Bool(false)),
            (
                "error",
                JsonValue::Str(format!(
                    "reference image not found: {} (unlike golden, ref never creates or overwrites the reference image)",
                    ref_file.display()
                )),
            ),
        ]);
    }
    if fit != "stretch" && fit != "contain" {
        return JsonValue::obj(vec![
            ("ok", JsonValue::Bool(false)),
            ("same", JsonValue::Bool(false)),
            (
                "error",
                JsonValue::Str(format!("invalid fit \"{fit}\" (expected \"stretch\" or \"contain\")")),
            ),
        ]);
    }
    let a = match read_png(actual_file) {
        Ok(i) => i,
        Err(e) => return JsonValue::obj(vec![("ok", JsonValue::Bool(false)), ("error", JsonValue::Str(e))]),
    };
    let r0 = match read_png(ref_file) {
        Ok(i) => i,
        Err(e) => return JsonValue::obj(vec![("ok", JsonValue::Bool(false)), ("error", JsonValue::Str(e))]),
    };
    let mut warnings = inspect_ref_anomalies(&r0);
    let (norm_ref, mut cx0, mut cy0, mut cw, mut ch) = if r0.width == a.width && r0.height == a.height {
        (r0.clone(), 0usize, 0usize, a.width, a.height)
    } else if fit == "stretch" {
        (resize_rgba(&r0, a.width, a.height), 0usize, 0usize, a.width, a.height)
    } else {
        let sc = ((a.width as f64) / (r0.width as f64)).min((a.height as f64) / (r0.height as f64));
        let rw = ((r0.width as f64) * sc).round().max(1.0) as usize;
        let rh = ((r0.height as f64) * sc).round().max(1.0) as usize;
        let ox = (a.width - rw) / 2;
        let oy = (a.height - rh) / 2;
        let scaled = resize_rgba(&r0, rw, rh);
        let mut canvas = vec![0u8; a.width * a.height * 4];
        for y in 0..rh {
            let s_off = y * rw * 4;
            let d_off = ((oy + y) * a.width + ox) * 4;
            canvas[d_off..d_off + rw * 4].copy_from_slice(&scaled.data[s_off..s_off + rw * 4]);
        }
        (
            RgbaImage {
                width: a.width,
                height: a.height,
                data: canvas,
            },
            ox,
            oy,
            rw,
            rh,
        )
    };

    if let Some([rx, ry, rw, rh]) = region {
        if rw <= 0 || rh <= 0 {
            return JsonValue::obj(vec![
                ("ok", JsonValue::Bool(false)),
                ("error", JsonValue::Str(format!("region width and height must be > 0 (got [{rx}, {ry}, {rw}, {rh}])"))),
            ]);
        }
        let xs = rx.max(0) as usize;
        let ys = ry.max(0) as usize;
        let xe = ((rx + rw).max(0) as usize).min(a.width);
        let ye = ((ry + rh).max(0) as usize).min(a.height);
        let ix0 = xs.max(cx0);
        let iy0 = ys.max(cy0);
        let ix1 = xe.min(cx0 + cw);
        let iy1 = ye.min(cy0 + ch);
        if ix1 <= ix0 || iy1 <= iy0 {
            return JsonValue::obj(vec![
                ("ok", JsonValue::Bool(false)),
                ("error", JsonValue::Str(format!("region [{rx}, {ry}, {rw}, {rh}] is outside screenshot bounds"))),
            ]);
        }
        cx0 = ix0;
        cy0 = iy0;
        cw = ix1 - ix0;
        ch = iy1 - iy0;
        if warnings.is_empty() {
            let mut rt = 0usize;
            for y in cy0..(cy0 + ch) {
                for x in cx0..(cx0 + cw) {
                    if norm_ref.data[(y * a.width + x) * 4 + 3] < 16 {
                        rt += 1;
                    }
                }
            }
            let rr = (rt as f64) / ((cw * ch).max(1) as f64);
            if rr >= 0.05 {
                warnings.push(format!(
                    "reference region [{cx0}, {cy0}, {cw}, {ch}] has {:.1}% transparent pixels: check if PSD layers were hidden",
                    rr * 100.0
                ));
            }
        }
    }

    let total = cw * ch;
    let mut diff_pixels = 0usize;
    let mut bx0 = usize::MAX;
    let mut by0 = usize::MAX;
    let mut bx1 = 0usize;
    let mut by1 = 0usize;
    let mut diff_buf = diff_out.map(|_| vec![0u8; a.width * a.height * 4]);
    let mut over_buf = overlay_out.map(|_| vec![0u8; a.width * a.height * 4]);

    let cell = 8usize;
    let gw = (a.width + cell - 1) / cell;
    let gh = (a.height + cell - 1) / cell;
    let mut cell_count = vec![0usize; gw * gh];
    let mut cell_min_x = vec![usize::MAX; gw * gh];
    let mut cell_min_y = vec![usize::MAX; gw * gh];
    let mut cell_max_x = vec![0usize; gw * gh];
    let mut cell_max_y = vec![0usize; gw * gh];

    for y in 0..a.height {
        let in_y = y >= cy0 && y < cy0 + ch;
        for x in 0..a.width {
            let k = (y * a.width + x) * 4;
            let in_rect = in_y && x >= cx0 && x < cx0 + cw;
            let mut bad = false;
            if in_rect {
                let d = (a.data[k] as i32 - norm_ref.data[k] as i32)
                    .abs()
                    .max((a.data[k + 1] as i32 - norm_ref.data[k + 1] as i32).abs())
                    .max((a.data[k + 2] as i32 - norm_ref.data[k + 2] as i32).abs())
                    .max((a.data[k + 3] as i32 - norm_ref.data[k + 3] as i32).abs());
                bad = d > tolerance;
                if bad {
                    diff_pixels += 1;
                    if x < bx0 { bx0 = x; }
                    if y < by0 { by0 = y; }
                    if x > bx1 { bx1 = x; }
                    if y > by1 { by1 = y; }
                    let ci = (y / cell) * gw + (x / cell);
                    cell_count[ci] += 1;
                    if x < cell_min_x[ci] { cell_min_x[ci] = x; }
                    if y < cell_min_y[ci] { cell_min_y[ci] = y; }
                    if x > cell_max_x[ci] { cell_max_x[ci] = x; }
                    if y > cell_max_y[ci] { cell_max_y[ci] = y; }
                }
            }
            if let Some(ref mut db) = diff_buf {
                if bad {
                    db[k] = 255;
                    db[k + 1] = 0;
                    db[k + 2] = 0;
                    db[k + 3] = 255;
                } else {
                    let (dim, base) = if in_rect { (0.35, 140.0) } else { (0.18, 95.0) };
                    let l = (((a.data[k] as f64 * 3.0 + a.data[k + 1] as f64 * 6.0 + a.data[k + 2] as f64)
                        / 10.0)
                        * dim
                        + base)
                        .round()
                        .clamp(0.0, 255.0) as u8;
                    db[k] = l;
                    db[k + 1] = l;
                    db[k + 2] = l;
                    db[k + 3] = 255;
                }
            }
            if let Some(ref mut ob) = over_buf {
                let w_ref = 0.5 * ((norm_ref.data[k + 3] as f64) / 255.0);
                let w_act = 1.0 - w_ref;
                for ch_i in 0..3 {
                    ob[k + ch_i] = ((a.data[k + ch_i] as f64) * w_act + (norm_ref.data[k + ch_i] as f64) * w_ref)
                        .round()
                        .clamp(0.0, 255.0) as u8;
                }
                ob[k + 3] = 255;
            }
        }
    }

    let mut largest: Option<([usize; 4], usize)> = None;
    if diff_pixels > 0 {
        let mut seen = vec![false; gw * gh];
        let mut queue = Vec::with_capacity(64);
        let mut best_px = 0usize;
        for i in 0..(gw * gh) {
            if cell_count[i] == 0 || seen[i] {
                continue;
            }
            seen[i] = true;
            queue.clear();
            queue.push(i);
            let mut qh = 0usize;
            let mut px_sum = 0usize;
            let mut x0 = usize::MAX;
            let mut y0 = usize::MAX;
            let mut x1 = 0usize;
            let mut y1 = 0usize;
            while qh < queue.len() {
                let cur = queue[qh];
                qh += 1;
                px_sum += cell_count[cur];
                if cell_min_x[cur] < x0 { x0 = cell_min_x[cur]; }
                if cell_min_y[cur] < y0 { y0 = cell_min_y[cur]; }
                if cell_max_x[cur] > x1 { x1 = cell_max_x[cur]; }
                if cell_max_y[cur] > y1 { y1 = cell_max_y[cur]; }
                let cx = (cur % gw) as isize;
                let cy = (cur / gw) as isize;
                for dy in -1..=1 {
                    let ny = cy + dy;
                    if ny < 0 || ny >= gh as isize {
                        continue;
                    }
                    for dx in -1..=1 {
                        let nx = cx + dx;
                        if nx < 0 || nx >= gw as isize {
                            continue;
                        }
                        let ni = (ny as usize) * gw + (nx as usize);
                        if !seen[ni] && cell_count[ni] > 0 {
                            seen[ni] = true;
                            queue.push(ni);
                        }
                    }
                }
            }
            if px_sum > best_px {
                best_px = px_sum;
                largest = Some(([x0, y0, x1 - x0 + 1, y1 - y0 + 1], px_sum));
            }
        }
    }

    let ratio = if total > 0 { (diff_pixels as f64) / (total as f64) } else { 0.0 };
    let mut res = JsonValue::obj(vec![
        ("ok", JsonValue::Bool(ratio <= threshold)),
        ("same", JsonValue::Bool(diff_pixels == 0)),
        ("ratio", JsonValue::Float(ratio)),
        ("diffPixels", JsonValue::Int(diff_pixels as i64)),
        ("total", JsonValue::Int(total as i64)),
        ("tolerance", JsonValue::Int(tolerance as i64)),
        ("threshold", JsonValue::Float(threshold)),
        ("width", JsonValue::Int(a.width as i64)),
        ("height", JsonValue::Int(a.height as i64)),
        (
            "refSize",
            JsonValue::Array(vec![JsonValue::Int(r0.width as i64), JsonValue::Int(r0.height as i64)]),
        ),
        ("fit", JsonValue::Str(fit.to_string())),
    ]);
    if region.is_some() {
        res.set(
            "region",
            JsonValue::Array(vec![
                JsonValue::Int(cx0 as i64),
                JsonValue::Int(cy0 as i64),
                JsonValue::Int(cw as i64),
                JsonValue::Int(ch as i64),
            ]),
        );
    }
    if diff_pixels > 0 {
        res.set(
            "box",
            JsonValue::Array(vec![
                JsonValue::Int(bx0 as i64),
                JsonValue::Int(by0 as i64),
                JsonValue::Int(bx1 as i64),
                JsonValue::Int(by1 as i64),
            ]),
        );
        if let Some((b, px)) = largest {
            res.set(
                "largestRegion",
                JsonValue::obj(vec![
                    (
                        "box",
                        JsonValue::Array(b.iter().map(|&n| JsonValue::Int(n as i64)).collect()),
                    ),
                    ("pixels", JsonValue::Int(px as i64)),
                ]),
            );
        }
    }
    if !warnings.is_empty() {
        res.set(
            "warnings",
            JsonValue::Array(warnings.into_iter().map(JsonValue::Str).collect()),
        );
    }
    if let (Some(dp), Some(db)) = (diff_out, diff_buf) {
        let _ = write_png(dp, &RgbaImage { width: a.width, height: a.height, data: db });
        res.set("diff", JsonValue::Str(norm_display(dp)));
    }
    if let (Some(op), Some(ob)) = (overlay_out, over_buf) {
        let _ = write_png(op, &RgbaImage { width: a.width, height: a.height, data: ob });
        res.set("overlay", JsonValue::Str(norm_display(op)));
    }
    res
}

pub fn diff_summary(r: &JsonValue) -> String {
    if let Some(err) = r.get_str("error").filter(|s| !s.is_empty()) {
        return err.to_string();
    }
    let w = r.get_i64("width").unwrap_or(0);
    let h = r.get_i64("height").unwrap_or(0);
    let resized = match r.get("refSize").and_then(|v| v.as_array()) {
        Some(rs) if rs.len() == 2 => {
            let rw = rs[0].as_i64().unwrap_or(w);
            let rh = rs[1].as_i64().unwrap_or(h);
            if rw != w || rh != h {
                format!(" (ref {rw}x{rh} -> {w}x{h} {})", r.get_str("fit").unwrap_or("stretch"))
            } else {
                String::new()
            }
        }
        _ => String::new(),
    };
    let mut files = Vec::new();
    if let Some(d) = r.get_str("diff").filter(|s| !s.is_empty()) {
        files.push(format!("diff image: {d}"));
    }
    if let Some(o) = r.get_str("overlay").filter(|s| !s.is_empty()) {
        files.push(format!("overlay: {o}"));
    }
    let files_str = if files.is_empty() {
        String::new()
    } else {
        format!(", {}", files.join(", "))
    };
    let warn_lines: String = r
        .get("warnings")
        .and_then(|v| v.as_array())
        .map(|arr| {
            arr.iter()
                .filter_map(|x| x.as_str())
                .map(|w| format!("\n⚠ {w}"))
                .collect::<Vec<_>>()
                .join("")
        })
        .unwrap_or_default();

    if r.get_bool("same") == Some(true) {
        return format!("identical to the reference, pixel for pixel ({w}x{h}){resized}{files_str}{warn_lines}");
    }
    let ratio = r.get_f64("ratio").unwrap_or(0.0);
    let pct = if ratio < 0.001 {
        format!("{:.3}", ratio * 100.0)
    } else {
        format!("{:.2}", ratio * 100.0)
    };
    let thr = r.get_f64("threshold").unwrap_or(0.002) * 100.0;
    let tol = r.get_i64("tolerance").unwrap_or(8);
    let dp = r.get_i64("diffPixels").unwrap_or(0);
    let tot = r.get_i64("total").unwrap_or(0);
    let box_s = r
        .get("box")
        .and_then(|v| v.as_array())
        .map(|a| {
            let ns: Vec<String> = a.iter().map(|x| x.to_compact_string()).collect();
            format!(", region [{}]", ns.join(", "))
        })
        .unwrap_or_default();
    let lr_s = r
        .get("largestRegion")
        .and_then(|lr| {
            let b = lr.get("box")?.as_array()?;
            let px = lr.get_i64("pixels")?;
            let ns: Vec<String> = b.iter().map(|x| x.to_compact_string()).collect();
            Some(format!(", largest diff region [{}] ({px} px)", ns.join(", ")))
        })
        .unwrap_or_default();
    let verdict = if r.get_bool("ok") == Some(true) {
        "within threshold"
    } else {
        "DIFFERS"
    };
    format!("{verdict}: {pct}% of pixels differ ({dp}/{tot}, threshold {thr:.2}%, per channel > {tol}){resized}{box_s}{lr_s}{files_str}{warn_lines}")
}

// ---------- 5x7 Bitmap Font + Drawing Primitives ----------

fn glyph5x7(c: char) -> Option<[u8; 7]> {
    Some(match c {
        ' ' => [0b00000, 0b00000, 0b00000, 0b00000, 0b00000, 0b00000, 0b00000],
        '#' => [0b01010, 0b01010, 0b11111, 0b01010, 0b11111, 0b01010, 0b01010],
        '.' => [0b00000, 0b00000, 0b00000, 0b00000, 0b00000, 0b01100, 0b01100],
        ':' => [0b00000, 0b01100, 0b01100, 0b00000, 0b01100, 0b01100, 0b00000],
        '-' => [0b00000, 0b00000, 0b00000, 0b11111, 0b00000, 0b00000, 0b00000],
        '_' => [0b00000, 0b00000, 0b00000, 0b00000, 0b00000, 0b00000, 0b11111],
        '/' => [0b00001, 0b00010, 0b00010, 0b00100, 0b01000, 0b01000, 0b10000],
        '+' => [0b00000, 0b00100, 0b00100, 0b11111, 0b00100, 0b00100, 0b00000],
        '%' => [0b11001, 0b11010, 0b00010, 0b00100, 0b01000, 0b01011, 0b10011],
        '(' => [0b00010, 0b00100, 0b01000, 0b01000, 0b01000, 0b00100, 0b00010],
        ')' => [0b01000, 0b00100, 0b00010, 0b00010, 0b00010, 0b00100, 0b01000],
        '!' => [0b00100, 0b00100, 0b00100, 0b00100, 0b00100, 0b00000, 0b00100],
        '?' => [0b01110, 0b10001, 0b00001, 0b00010, 0b00100, 0b00000, 0b00100],
        '0' => [0b01110, 0b10001, 0b10011, 0b10101, 0b11001, 0b10001, 0b01110],
        '1' => [0b00100, 0b01100, 0b00100, 0b00100, 0b00100, 0b00100, 0b01110],
        '2' => [0b01110, 0b10001, 0b00001, 0b00110, 0b01000, 0b10000, 0b11111],
        '3' => [0b11110, 0b00001, 0b00001, 0b01110, 0b00001, 0b00001, 0b11110],
        '4' => [0b00010, 0b00110, 0b01010, 0b10010, 0b11111, 0b00010, 0b00010],
        '5' => [0b11111, 0b10000, 0b11110, 0b00001, 0b00001, 0b10001, 0b01110],
        '6' => [0b01110, 0b10000, 0b11110, 0b10001, 0b10001, 0b10001, 0b01110],
        '7' => [0b11111, 0b00001, 0b00010, 0b00100, 0b01000, 0b01000, 0b01000],
        '8' => [0b01110, 0b10001, 0b10001, 0b01110, 0b10001, 0b10001, 0b01110],
        '9' => [0b01110, 0b10001, 0b10001, 0b01111, 0b00001, 0b00010, 0b01100],
        'a' => [0b01110, 0b10001, 0b10001, 0b11111, 0b10001, 0b10001, 0b10001],
        'b' => [0b11110, 0b10001, 0b10001, 0b11110, 0b10001, 0b10001, 0b11110],
        'c' => [0b01110, 0b10001, 0b10000, 0b10000, 0b10000, 0b10001, 0b01110],
        'd' => [0b11100, 0b10010, 0b10001, 0b10001, 0b10001, 0b10010, 0b11100],
        'e' => [0b11111, 0b10000, 0b10000, 0b11110, 0b10000, 0b10000, 0b11111],
        'f' => [0b11111, 0b10000, 0b10000, 0b11110, 0b10000, 0b10000, 0b10000],
        'g' => [0b01110, 0b10001, 0b10000, 0b10111, 0b10001, 0b10001, 0b01111],
        'h' => [0b10001, 0b10001, 0b10001, 0b11111, 0b10001, 0b10001, 0b10001],
        'i' => [0b01110, 0b00100, 0b00100, 0b00100, 0b00100, 0b00100, 0b01110],
        'j' => [0b00111, 0b00010, 0b00010, 0b00010, 0b00010, 0b10010, 0b01100],
        'k' => [0b10001, 0b10010, 0b10100, 0b11000, 0b10100, 0b10010, 0b10001],
        'l' => [0b10000, 0b10000, 0b10000, 0b10000, 0b10000, 0b10000, 0b11111],
        'm' => [0b10001, 0b11011, 0b10101, 0b10101, 0b10001, 0b10001, 0b10001],
        'n' => [0b10001, 0b11001, 0b10101, 0b10011, 0b10001, 0b10001, 0b10001],
        'o' => [0b01110, 0b10001, 0b10001, 0b10001, 0b10001, 0b10001, 0b01110],
        'p' => [0b11110, 0b10001, 0b10001, 0b11110, 0b10000, 0b10000, 0b10000],
        'q' => [0b01110, 0b10001, 0b10001, 0b10001, 0b10101, 0b10010, 0b01101],
        'r' => [0b11110, 0b10001, 0b10001, 0b11110, 0b10100, 0b10010, 0b10001],
        's' => [0b01111, 0b10000, 0b10000, 0b01110, 0b00001, 0b00001, 0b11110],
        't' => [0b11111, 0b00100, 0b00100, 0b00100, 0b00100, 0b00100, 0b00100],
        'u' => [0b10001, 0b10001, 0b10001, 0b10001, 0b10001, 0b10001, 0b01110],
        'v' => [0b10001, 0b10001, 0b10001, 0b10001, 0b10001, 0b01010, 0b00100],
        'w' => [0b10001, 0b10001, 0b10001, 0b10101, 0b10101, 0b11011, 0b10001],
        'x' => [0b10001, 0b10001, 0b01010, 0b00100, 0b01010, 0b10001, 0b10001],
        'y' => [0b10001, 0b10001, 0b01010, 0b00100, 0b00100, 0b00100, 0b00100],
        'z' => [0b11111, 0b00001, 0b00010, 0b00100, 0b01000, 0b10000, 0b11111],
        _ => return None,
    })
}

fn set_px(data: &mut [u8], w: usize, h: usize, x: i32, y: i32, col: [u8; 4]) {
    if x < 0 || y < 0 || (x as usize) >= w || (y as usize) >= h {
        return;
    }
    let k = ((y as usize) * w + (x as usize)) * 4;
    let a = col[3] as u32;
    if a >= 255 {
        data[k] = col[0];
        data[k + 1] = col[1];
        data[k + 2] = col[2];
        data[k + 3] = 255;
    } else {
        let inv = 255 - a;
        data[k] = ((col[0] as u32 * a + data[k] as u32 * inv) / 255) as u8;
        data[k + 1] = ((col[1] as u32 * a + data[k + 1] as u32 * inv) / 255) as u8;
        data[k + 2] = ((col[2] as u32 * a + data[k + 2] as u32 * inv) / 255) as u8;
        data[k + 3] = 255;
    }
}

fn draw_rect(data: &mut [u8], w: usize, h: usize, x0: i32, y0: i32, rw: i32, rh: i32, col: [u8; 4], thick: i32) {
    let x1 = ((w as i32) - 1).min(x0 + rw - 1);
    let y1 = ((h as i32) - 1).min(y0 + rh - 1);
    for t in 0..thick {
        for x in x0.max(0)..=x1 {
            set_px(data, w, h, x, y0 + t, col);
            set_px(data, w, h, x, y1 - t, col);
        }
        for y in y0.max(0)..=y1 {
            set_px(data, w, h, x0 + t, y, col);
            set_px(data, w, h, x1 - t, y, col);
        }
    }
}

fn fill_rect(data: &mut [u8], w: usize, h: usize, x0: i32, y0: i32, rw: i32, rh: i32, col: [u8; 4]) {
    let xe = (w as i32).min(x0 + rw);
    let ye = (h as i32).min(y0 + rh);
    for y in y0.max(0)..ye {
        for x in x0.max(0)..xe {
            set_px(data, w, h, x, y, col);
        }
    }
}

fn draw_tag(data: &mut [u8], w: usize, h: usize, x0: i32, y0: i32, text: &str, bg: [u8; 4], scale: i32) {
    let s = text.to_ascii_lowercase();
    let chars: Vec<char> = s.chars().collect();
    let cw = 6 * scale;
    let ch = 7 * scale;
    let pad_x = 2 * scale;
    let pad_y = 2 * scale;
    let tw = (chars.len() as i32) * cw - scale + pad_x * 2;
    let th = ch + pad_y * 2;
    let bx = x0.clamp(0, ((w as i32) - tw).max(0));
    let by = y0.clamp(0, ((h as i32) - th).max(0));
    fill_rect(data, w, h, bx, by, tw, th, bg);
    for (ci, &ch_c) in chars.iter().enumerate() {
        let Some(glyph) = glyph5x7(ch_c) else { continue };
        let gx = bx + pad_x + (ci as i32) * cw;
        let gy = by + pad_y;
        for row in 0..7 {
            let bits = glyph[row];
            for col in 0..5 {
                if (bits & (1 << (4 - col))) == 0 {
                    continue;
                }
                for sy in 0..scale {
                    for sx in 0..scale {
                        set_px(
                            data,
                            w,
                            h,
                            gx + (col as i32) * scale + sx,
                            gy + (row as i32) * scale + sy,
                            [255, 255, 255, 255],
                        );
                    }
                }
            }
        }
    }
}

// ---------- Set-of-Mark UI Annotation ----------

pub fn annotate_png(
    src_file: &Path,
    ui_items: &[JsonValue],
    out_file: &Path,
    only_interactive: bool,
    screen: Option<&str>,
    max_labels: usize,
) -> Result<JsonValue, String> {
    let mut img = read_png(src_file)?;
    let (w, h) = (img.width, img.height);
    let (mut sx, mut sy) = (1.0f64, 1.0f64);
    if let Some(sc) = screen {
        if let Some((sw_s, sh_s)) = sc.split_once('x').or_else(|| sc.split_once('X')) {
            if let (Ok(sw), Ok(sh)) = (sw_s.parse::<f64>(), sh_s.parse::<f64>()) {
                if sw > 0.0 && sh > 0.0 {
                    sx = (w as f64) / sw;
                    sy = (h as f64) / sh;
                }
            }
        }
    }
    let scale = if w >= 900 { 2 } else { 1 };
    let limit = max_labels.clamp(1, 60);
    let mut drawn = Vec::new();
    for it in ui_items {
        if it.get_bool("off") == Some(true)
            || it.get_bool("offscreen") == Some(true)
            || it.get_bool("hidden") == Some(true)
        {
            continue;
        }
        let Some(rect) = it.get("rect").and_then(|v| v.as_array()).filter(|a| a.len() == 4) else {
            continue;
        };
        let role = it.get_str("role").unwrap_or("");
        let is_text = role == "text";
        if only_interactive && is_text {
            continue;
        }
        let rx = rect[0].as_f64().unwrap_or(0.0);
        let ry = rect[1].as_f64().unwrap_or(0.0);
        let rw = rect[2].as_f64().unwrap_or(0.0);
        let rh = rect[3].as_f64().unwrap_or(0.0);
        if rw <= 1.0 || rh <= 1.0 {
            continue;
        }
        let x0 = (rx * sx).round() as i32;
        let bw = ((rw * sx).round() as i32).max(2);
        let bh = ((rh * sy).round() as i32).max(2);
        let y0 = ((h as f64) - (ry + rh) * sy).round() as i32;
        let covered = it.get_str("covered").filter(|s| !s.is_empty());
        let interactable = it.get_bool("interactable") == Some(true);
        let col: [u8; 4] = if covered.is_some() {
            [239, 68, 68, 240]
        } else if is_text {
            [56, 189, 248, 200]
        } else if interactable {
            [34, 197, 94, 240]
        } else {
            [245, 158, 11, 235]
        };
        draw_rect(&mut img.data, w, h, x0, y0, bw, bh, col, scale);
        let id_s = it
            .get_str("id")
            .map(|s| s.to_string())
            .or_else(|| it.get_i64("id").map(|n| n.to_string()))
            .unwrap_or_default();
        let tag = format!("#{id_s}");
        let ty = if y0 >= 12 * scale { y0 - 11 * scale } else { y0 + 2 };
        draw_tag(&mut img.data, w, h, x0, ty, &tag, [col[0], col[1], col[2], 230], scale);
        drawn.push(JsonValue::obj(vec![
            ("id", JsonValue::Str(id_s)),
            ("role", JsonValue::Str(role.to_string())),
            ("text", JsonValue::Str(it.get_str("text").unwrap_or("").to_string())),
            ("path", JsonValue::Str(it.get_str("path").unwrap_or("").to_string())),
            ("interactable", JsonValue::Bool(interactable)),
        ]));
        if drawn.len() >= limit {
            break;
        }
    }
    write_png(out_file, &img)?;
    Ok(JsonValue::obj(vec![
        ("file", JsonValue::Str(norm_display(out_file))),
        ("width", JsonValue::Int(w as i64)),
        ("height", JsonValue::Int(h as i64)),
        ("count", JsonValue::Int(drawn.len() as i64)),
        ("legend", JsonValue::Array(drawn)),
    ]))
}

// ---------- Contact Sheet / Filmstrip Stitcher ----------

pub fn compose_contact_sheet(
    tiles: &[(PathBuf, String)],
    out_file: &Path,
    cols: usize,
    tile_w: usize,
    tile_h: usize,
) -> Result<JsonValue, String> {
    let mut loaded: Vec<(RgbaImage, String)> = Vec::new();
    for (p, label) in tiles {
        if let Ok(img) = read_png(p) {
            if img.width > 0 && img.height > 0 {
                loaded.push((img, label.clone()));
            }
        }
    }
    if loaded.is_empty() {
        return Err("composeContactSheet requires at least one valid PNG tile".into());
    }
    let n = loaded.len();
    let grid_cols = if cols > 0 {
        cols.min(n)
    } else if n <= 2 {
        n
    } else if n <= 4 {
        2
    } else {
        3
    };
    let grid_rows = (n + grid_cols - 1) / grid_cols;
    let first = &loaded[0].0;
    let tw = if tile_w > 0 { tile_w } else { first.width.min(512) };
    let th = if tile_h > 0 {
        tile_h
    } else {
        (((tw as f64) * (first.height as f64) / (first.width.max(1) as f64)).round() as usize).max(32)
    };
    let pad = 6usize;
    let out_w = grid_cols * tw + (grid_cols + 1) * pad;
    let out_h = grid_rows * th + (grid_rows + 1) * pad;
    let mut data = vec![0u8; out_w * out_h * 4];
    for chunk in data.chunks_exact_mut(4) {
        chunk[0] = 24;
        chunk[1] = 26;
        chunk[2] = 32;
        chunk[3] = 255;
    }
    let scale = if tw >= 420 { 2 } else { 1 };
    for (i, (timg, label)) in loaded.iter().enumerate() {
        let col = i % grid_cols;
        let row = i / grid_cols;
        let ox = pad + col * (tw + pad);
        let oy = pad + row * (th + pad);
        let fscale = ((tw as f64) / (timg.width.max(1) as f64)).min((th as f64) / (timg.height.max(1) as f64));
        let dw = (((timg.width as f64) * fscale).round() as usize).clamp(1, tw);
        let dh = (((timg.height as f64) * fscale).round() as usize).clamp(1, th);
        let dx = ox + (tw - dw) / 2;
        let dy = oy + (th - dh) / 2;
        let resized = resize_rgba(timg, dw, dh);
        for y in 0..dh {
            let s_row = y * dw * 4;
            let d_row = ((dy + y) * out_w + dx) * 4;
            data[d_row..d_row + dw * 4].copy_from_slice(&resized.data[s_row..s_row + dw * 4]);
        }
        draw_rect(&mut data, out_w, out_h, ox as i32, oy as i32, tw as i32, th as i32, [90, 96, 112, 220], 1);
        if !label.is_empty() {
            draw_tag(&mut data, out_w, out_h, (ox + 4) as i32, (oy + 4) as i32, label, [18, 20, 26, 215], scale);
        }
    }
    write_png(out_file, &RgbaImage { width: out_w, height: out_h, data })?;
    Ok(JsonValue::obj(vec![
        ("file", JsonValue::Str(norm_display(out_file))),
        ("width", JsonValue::Int(out_w as i64)),
        ("height", JsonValue::Int(out_h as i64)),
        ("count", JsonValue::Int(n as i64)),
        ("cols", JsonValue::Int(grid_cols as i64)),
        ("rows", JsonValue::Int(grid_rows as i64)),
    ]))
}

// ---------- Full `take_shot_full` Engine (all shot modes + strip + contactSheet + annotate + ref/golden) ----------

fn replace_png_suffix(p: &str, suffix: &str) -> PathBuf {
    let lower = p.to_ascii_lowercase();
    if lower.ends_with(".png") {
        PathBuf::from(format!("{}{suffix}", &p[..p.len() - 4]))
    } else {
        PathBuf::from(format!("{p}{suffix}"))
    }
}

/// Complete native shot handler supporting single shots, multi-angle + contactSheet,
/// Play filmstrip (`strip`), Set-of-Mark (`annotate`), `ref` diff/overlay, and `golden` compare/update.
pub fn take_shot_full(project: &Path, cwd: &Path, opts: &JsonValue) -> Result<JsonValue, String> {
    let needs_png = opts.get("ref").is_some()
        || opts.get_str("golden").is_some()
        || opts.get_bool("annotate") == Some(true)
        || opts.get("strip").is_some()
        || opts.get_bool("contactSheet") == Some(true);
    let mut fmt = opts
        .get_str("format")
        .map(|s| s.trim().to_ascii_lowercase());
    if needs_png && matches!(fmt.as_deref(), Some("jpg" | "jpeg")) {
        fmt = Some("png".to_string());
    }
    let want_jpg = !needs_png && matches!(fmt.as_deref(), Some("jpg" | "jpeg"));
    let out_file: PathBuf = if let Some(ro) = opts.get_str("out").filter(|s| !s.is_empty()) {
        crate::lexical_resolve(cwd, ro)
    } else {
        let ts = std::time::SystemTime::now()
            .duration_since(std::time::UNIX_EPOCH)
            .map(|d| d.as_millis())
            .unwrap_or(0);
        let ext = if want_jpg { "jpg" } else { "png" };
        data_dir(project).join("shots").join(format!("{ts}-1.{ext}"))
    };
    let out_str = norm_display(&out_file);

    // 1. Multi-frame Play filmstrip (`strip: { frames, interval, cols, tileW }`)
    if let Some(strip_cfg) = opts.get("strip") {
        let frames = strip_cfg.get_i64("frames").unwrap_or(4).clamp(2, 16) as usize;
        let interval = strip_cfg.get_i64("interval").unwrap_or(10).max(1);
        let cols = strip_cfg.get_i64("cols").unwrap_or(2).max(1) as usize;
        let tile_w = strip_cfg.get_i64("tileW").unwrap_or(480).max(64) as usize;
        let mut tiles: Vec<(PathBuf, String)> = Vec::new();
        for idx in 0..frames {
            if idx > 0 {
                let tb = JsonValue::obj(vec![("advance", JsonValue::Int(interval))]);
                if let Ok(tr) = call_with_retry(project, "time", "POST", Some(&tb), 30_000, false) {
                    if let Some(f0) = tr.get_i64("frame") {
                        let target = f0 + interval;
                        let wb = JsonValue::obj(vec![("minFrame", JsonValue::Int(target))]);
                        let _ = wait_status_or_bridge(
                            project,
                            &wb,
                            |st| st.get_bool("isPlaying") != Some(true) || st.get_i64("frame").unwrap_or(-1) >= target,
                            15_000,
                            25,
                        );
                    }
                }
            }
            let tile_path = replace_png_suffix(&out_str, &format!(".f{idx}.png"));
            let mut sb = JsonValue::obj(vec![
                ("out", JsonValue::Str(norm_display(&tile_path))),
                ("render", JsonValue::Bool(opts.get_bool("render") == Some(true))),
            ]);
            for k in ["w", "h", "maxDim"] {
                if let Some(v) = opts.get(k) {
                    sb.set(k, v.clone());
                }
            }
            let r = call_with_retry(project, "shot", "POST", Some(&sb), 60_000, false)
                .map_err(|e| format!("strip shot {idx} failed: {e:?}"))?;
            if r.get_bool("ok") == Some(false) {
                return Ok(r);
            }
            let sf = PathBuf::from(r.get_str("shot").unwrap_or(&norm_display(&tile_path)));
            if r.get_bool("written") != Some(true) {
                let _ = wait_for_png_file(&sf, 5000);
            }
            tiles.push((sf, format!("f{}", idx * (interval as usize))));
        }
        let sheet = compose_contact_sheet(&tiles, &out_file, cols, tile_w, 0)?;
        let txt = format!(
            "{out_str} (filmstrip {} frames, {}x{})",
            tiles.len(),
            sheet.get_i64("width").unwrap_or(0),
            sheet.get_i64("height").unwrap_or(0)
        );
        return Ok(JsonValue::obj(vec![
            ("ok", JsonValue::Bool(true)),
            ("shot", JsonValue::Str(out_str)),
            ("w", sheet.get("width").cloned().unwrap_or(JsonValue::Int(0))),
            ("h", sheet.get("height").cloned().unwrap_or(JsonValue::Int(0))),
            ("mode", JsonValue::Str("strip".into())),
            ("text", JsonValue::Str(txt)),
        ]));
    }

    // 2. Capture base shot (or multi-angle shots)
    let mut body = JsonValue::obj(vec![
        ("out", JsonValue::Str(out_str.clone())),
        ("render", JsonValue::Bool(opts.get_bool("render") == Some(true))),
    ]);
    for k in [
        "mode", "scene", "prefab", "path", "root", "camera", "debug", "w", "h", "maxDim",
        "quality", "dist", "pos", "lookAt", "bg", "angles", "object",
    ] {
        if let Some(v) = opts.get(k) {
            body.set(k, v.clone());
        }
    }
    if let Some(f) = fmt {
        body.set("format", JsonValue::Str(f));
    }

    let is_obj = opts.get_str("object").is_some();
    let use_shot2 = !is_obj
        && (has_cap(project, "shot2", None)
            || body.get("mode").is_some()
            || body.get("scene").is_some()
            || body.get("prefab").is_some()
            || body.get("path").is_some()
            || body.get("camera").is_some()
            || body.get("debug").is_some()
            || body.get("angles").is_some()
            || body.get("maxDim").is_some()
            || body.get("format").is_some());

    let mut r = if is_obj {
        body.set("cmd", JsonValue::Str("shotscene".into()));
        call_with_retry(project, "cmd", "POST", Some(&body), 120_000, false)
            .map_err(|e| format!("shotscene failed: {e:?}"))?
    } else if use_shot2 {
        call_with_retry(project, "shot", "POST", Some(&body), 120_000, false)
            .map_err(|e| format!("shot failed: {e:?}"))?
    } else {
        let mut pb = JsonValue::obj(vec![
            ("cmd", JsonValue::Str("playshot".into())),
            ("out", JsonValue::Str(out_str.clone())),
            ("render", JsonValue::Bool(opts.get_bool("render") == Some(true))),
        ]);
        for k in ["w", "h"] {
            if let Some(v) = opts.get(k) {
                pb.set(k, v.clone());
            }
        }
        call_with_retry(project, "cmd", "POST", Some(&pb), 120_000, false)
            .map_err(|e| format!("playshot failed: {e:?}"))?
    };

    if r.get_bool("ok") == Some(false) {
        return Ok(r);
    }

    // Optional contact sheet stitching for multi-angle captures
    if opts.get_bool("contactSheet") == Some(true) {
        if let Some(files) = r.get("files").and_then(|v| v.as_array()).filter(|a| a.len() > 1) {
            let tiles: Vec<(PathBuf, String)> = files
                .iter()
                .filter_map(|f| {
                    let p = f.get_str("file")?;
                    let lbl = f.get_str("angle").unwrap_or("").to_string();
                    Some((PathBuf::from(p), lbl))
                })
                .collect();
            if !tiles.is_empty() {
                let sheet_path = replace_png_suffix(&out_str, ".sheet.png");
                if let Ok(sh) = compose_contact_sheet(&tiles, &sheet_path, 0, 0, 0) {
                    r.set("shot", JsonValue::Str(norm_display(&sheet_path)));
                    r.set("contactSheet", sh);
                }
            }
        }
    }

    let shot_file = r
        .get_str("shot")
        .or_else(|| r.get_str("file"))
        .or_else(|| r.get_str("out"))
        .unwrap_or(&out_str)
        .to_string();
    if r.get_bool("written") != Some(true) && wait_for_png_file(Path::new(&shot_file), 5000) <= 0 {
        return Ok(JsonValue::obj(vec![
            ("ok", JsonValue::Bool(false)),
            (
                "error",
                JsonValue::Str(format!(
                    "no image {shot_file} after 5 s (Game view not rendering? try render: true)"
                )),
            ),
        ]));
    }
    r.set("shot", JsonValue::Str(shot_file.clone()));
    r.set("rawShot", JsonValue::Str(shot_file.clone()));

    let size_label = match (r.get_i64("w"), r.get_i64("h")) {
        (Some(w), Some(h)) if w > 0 && h > 0 => {
            let m = r
                .get_str("mode")
                .filter(|s| !s.is_empty())
                .map(|s| format!(", {s}"))
                .unwrap_or_default();
            format!(" ({w}x{h}{m})")
        }
        _ => String::new(),
    };
    let mut summary_lines = vec![format!("{shot_file}{size_label}")];

    // 3. Optional Set-of-Mark UI Annotation (`annotate: true`)
    if opts.get_bool("annotate") == Some(true) {
        let mut ui_body = JsonValue::Object(Vec::new());
        for k in ["scene", "prefab", "root"] {
            if let Some(v) = opts.get(k) {
                ui_body.set(k, v.clone());
            }
        }
        if let Ok(ui_res) = ui_snapshot(project, ui_body, false) {
            let items = ui_res.get("items").and_then(|v| v.as_array()).unwrap_or(&[]);
            let ann_path = replace_png_suffix(&shot_file, ".annotated.png");
            let only_int = opts.get_bool("onlyInteractive") == Some(true);
            if let Ok(ann) = annotate_png(
                Path::new(&shot_file),
                items,
                &ann_path,
                only_int,
                ui_res.get_str("screen"),
                30,
            ) {
                let cnt = ann.get_i64("count").unwrap_or(0);
                let ann_str = norm_display(&ann_path);
                r.set("annotated", JsonValue::Str(ann_str.clone()));
                summary_lines.push(format!("annotated ({cnt} UI tags): {ann_str}"));
            }
        }
    }

    // 4. Optional `ref` comparison
    if let Some(ref_s) = opts.get_str("ref").filter(|s| !s.is_empty()) {
        let ref_path = crate::lexical_resolve(cwd, ref_s);
        let region: Option<[i32; 4]> = opts.get("region").and_then(|v| v.as_array()).and_then(|a| {
            if a.len() == 4 {
                Some([
                    a[0].as_f64()?.round() as i32,
                    a[1].as_f64()?.round() as i32,
                    a[2].as_f64()?.round() as i32,
                    a[3].as_f64()?.round() as i32,
                ])
            } else {
                None
            }
        });
        let fit = opts.get_str("fit").unwrap_or("stretch");
        let tol = opts.get_i64("tolerance").unwrap_or(8) as i32;
        let thr = opts.get_f64("threshold").unwrap_or(0.002);
        let diff_out = replace_png_suffix(&shot_file, ".diff.png");
        let overlay_out = if opts.get_bool("overlay") == Some(false) {
            None
        } else {
            Some(replace_png_suffix(&shot_file, ".overlay.png"))
        };
        let d = compare_ref_png(
            Path::new(&shot_file),
            &ref_path,
            region,
            fit,
            tol,
            thr,
            Some(&diff_out),
            overlay_out.as_deref(),
        );
        let ds = diff_summary(&d);
        summary_lines.push(format!("compared with {ref_s}: {ds}"));
        let d_ok = d.get_bool("ok") == Some(true);
        r.set("ok", JsonValue::Bool(d_ok));
        if !d_ok {
            let err = d
                .get_str("error")
                .map(|s| s.to_string())
                .unwrap_or_else(|| format!("differs from reference: {ds}"));
            r.set("error", JsonValue::Str(err));
        }
        if let Some(df) = d.get("diff").cloned() {
            r.set("diff", df);
        }
        if let Some(ov) = d.get("overlay").cloned() {
            r.set("overlay", ov);
        }
    }

    // 5. Optional `golden` comparison / update
    if let Some(gold_s) = opts.get_str("golden").filter(|s| !s.is_empty()) {
        let g_path = crate::lexical_resolve(cwd, gold_s);
        let update = opts.get_bool("update") == Some(true);
        if update || !g_path.is_file() {
            if let Some(p) = g_path.parent() {
                let _ = fs::create_dir_all(p);
            }
            fs::copy(&shot_file, &g_path)
                .map_err(|e| format!("failed to save golden {}: {e}", g_path.display()))?;
            let gp_str = norm_display(&g_path);
            r.set("savedGolden", JsonValue::Str(gp_str.clone()));
            summary_lines.push(format!("saved as golden: {gp_str}"));
        } else {
            let tol = opts.get_i64("tolerance").unwrap_or(8) as i32;
            let thr = opts.get_f64("threshold").unwrap_or(0.002);
            let diff_out = replace_png_suffix(&shot_file, ".diff.png");
            let d = compare_png(Path::new(&shot_file), &g_path, tol, thr, Some(&diff_out));
            let ds = diff_summary(&d);
            summary_lines.push(format!("compared with {}: {ds}", norm_display(&g_path)));
            let d_ok = d.get_bool("ok") == Some(true);
            r.set("ok", JsonValue::Bool(d_ok));
            if !d_ok {
                let err = d
                    .get_str("error")
                    .map(|s| s.to_string())
                    .unwrap_or_else(|| format!("differs from golden: {ds}"));
                r.set("error", JsonValue::Str(err));
            }
            if let Some(df) = d.get("diff").cloned() {
                r.set("diff", df);
            }
        }
    }

    r.set("text", JsonValue::Str(summary_lines.join("\n")));
    Ok(r)
}

pub fn verify_suite_full(project: &Path, args: &JsonValue) -> Result<JsonValue, String> {
    let mode = args
        .get_str("mode")
        .unwrap_or("sanity")
        .trim()
        .to_ascii_lowercase();
    if mode == "recorder" {
        let mut body = args.clone();
        if body.get("frames").is_none() {
            body.set("frames", JsonValue::Int(60));
        }
        return call_with_retry(project, "recorder", "POST", Some(&body), 30_000, true)
            .map_err(|e| format!("{e:?}"));
    }
    if mode == "preflight" {
        let mut body = args.clone();
        body.set("mode", JsonValue::Str("preflight".into()));
        return call_with_retry(project, "verify", "POST", Some(&body), 180_000, false)
            .map_err(|e| format!("{e:?}"));
    }
    if mode == "fuzz" {
        let mut body = args.clone();
        body.set("mode", JsonValue::Str("fuzz".into()));
        let start = call_with_retry(project, "verify", "POST", Some(&body), 30_000, false)
            .map_err(|e| format!("{e:?}"))?;
        if start.get_bool("ok") == Some(false) || start.get_bool("started") != Some(true) {
            return Ok(start);
        }
        let timeout_sec = args.get_f64("timeoutSec").unwrap_or(120.0).max(30.0);
        let deadline = Instant::now() + Duration::from_secs_f64(timeout_sec);
        let read_body = JsonValue::obj(vec![
            ("mode", JsonValue::Str("fuzz".into())),
            ("read", JsonValue::Bool(true)),
        ]);
        while Instant::now() < deadline {
            thread::sleep(Duration::from_millis(200));
            if let Ok(poll) = call_with_retry(project, "verify", "POST", Some(&read_body), 30_000, false) {
                if poll.get_bool("done") == Some(true) {
                    return Ok(poll);
                }
            }
        }
        let cancel_body = JsonValue::obj(vec![
            ("mode", JsonValue::Str("fuzz".into())),
            ("cancel", JsonValue::Bool(true)),
        ]);
        let _ = call_with_retry(project, "verify", "POST", Some(&cancel_body), 10_000, false);
        return Ok(JsonValue::obj(vec![
            ("ok", JsonValue::Bool(false)),
            ("error", JsonValue::Str("verify fuzz timed out".into())),
        ]));
    }
    if mode == "ui_sweep" {
        let resolutions: Vec<(i64, i64)> = match args.get("resolutions").and_then(|v| v.as_array()) {
            Some(arr) if !arr.is_empty() => arr
                .iter()
                .map(|v| {
                    if let Some(pair) = v.as_array() {
                        (
                            pair.first().and_then(|x| x.as_i64()).unwrap_or(1920),
                            pair.get(1).and_then(|x| x.as_i64()).unwrap_or(1080),
                        )
                    } else {
                        (1920, 1080)
                    }
                })
                .collect(),
            _ => vec![(1920, 1080), (1080, 1920), (2340, 1080), (2048, 1536)],
        };
        let want_shots = args.get_bool("shots") != Some(false);
        let base_out = args
            .get_str("out")
            .filter(|s| !s.is_empty())
            .map(|s| crate::lexical_resolve(project, s))
            .unwrap_or_else(|| {
                let ts = std::time::SystemTime::now()
                    .duration_since(std::time::UNIX_EPOCH)
                    .map(|d| d.as_millis())
                    .unwrap_or(0);
                data_dir(project).join("shots").join(format!("{ts}-ui.png"))
            });
        let base_s = norm_display(&base_out);
        let stem = if base_s.to_ascii_lowercase().ends_with(".png")
            || base_s.to_ascii_lowercase().ends_with(".jpg")
        {
            base_s[..base_s.len() - 4].to_string()
        } else if base_s.to_ascii_lowercase().ends_with(".jpeg") {
            base_s[..base_s.len() - 5].to_string()
        } else {
            base_s.clone()
        };
        let sheet_out = if base_s.to_ascii_lowercase().ends_with(".png") {
            base_out.clone()
        } else {
            PathBuf::from(format!("{stem}.png"))
        };

        let prev_st = call_with_retry(project, "status", "GET", None, 2_000, true).ok();
        let (prev_w, prev_h) = prev_st
            .as_ref()
            .and_then(|s| s.get_str("screen"))
            .and_then(|sc| {
                let mut parts = sc.split(|c| c == 'x' || c == 'X');
                let w = parts.next()?.trim().parse::<u32>().ok()?;
                let h = parts.next()?.trim().parse::<u32>().ok()?;
                Some((w, h))
            })
            .unwrap_or((0, 0));

        let mut reports: Vec<JsonValue> = Vec::new();
        let mut tiles: Vec<(PathBuf, String)> = Vec::new();
        let mut temp_files: Vec<PathBuf> = Vec::new();
        let mut all_passed = true;

        for (w, h) in resolutions {
            let gs_body = JsonValue::obj(vec![
                ("cmd", JsonValue::Str("gamesize".into())),
                ("w", JsonValue::Int(w)),
                ("h", JsonValue::Int(h)),
            ]);
            let _ = call_with_retry(project, "cmd", "POST", Some(&gs_body), 10_000, false);
            thread::sleep(Duration::from_millis(120));
            let v_body = JsonValue::obj(vec![("mode", JsonValue::Str("ui_sweep".into()))]);
            let r = call_with_retry(project, "verify", "POST", Some(&v_body), 30_000, false)
                .unwrap_or_else(|e| {
                    JsonValue::obj(vec![
                        ("ok", JsonValue::Bool(false)),
                        ("passed", JsonValue::Bool(false)),
                        ("error", JsonValue::Str(format!("{e:?}"))),
                    ])
                });
            let passed = r.get_bool("passed") == Some(true);
            if !passed {
                all_passed = false;
            }
            let flagged = r
                .get("flagged")
                .cloned()
                .unwrap_or_else(|| JsonValue::Array(Vec::new()));
            let flagged_count = flagged.as_array().map(|a| a.len()).unwrap_or(0);
            let issues = r
                .get("issues")
                .cloned()
                .unwrap_or_else(|| JsonValue::obj(vec![]));
            reports.push(JsonValue::obj(vec![
                ("w", JsonValue::Int(w)),
                ("h", JsonValue::Int(h)),
                ("passed", JsonValue::Bool(passed)),
                ("issues", issues),
                ("flaggedCount", JsonValue::Int(flagged_count as i64)),
                ("flagged", flagged),
            ]));
            if want_shots {
                let tf = PathBuf::from(format!("{stem}.ui_{w}x{h}.png"));
                let sh_args = JsonValue::obj(vec![
                    ("mode", JsonValue::Str("game".into())),
                    ("out", JsonValue::Str(norm_display(&tf))),
                    ("format", JsonValue::Str("png".into())),
                ]);
                if let Ok(sh) = take_shot_full(project, project, &sh_args) {
                    if sh.get_bool("ok") != Some(false) {
                        if let Some(sf) = sh.get_str("rawShot").or_else(|| sh.get_str("shot")) {
                            let label = if passed {
                                format!("{w}x{h} OK")
                            } else {
                                format!("{w}x{h} {flagged_count}iss")
                            };
                            tiles.push((PathBuf::from(sf), label));
                            temp_files.push(PathBuf::from(sf));
                        }
                    }
                }
            }
        }
        if prev_w > 0 && prev_h > 0 {
            let restore = JsonValue::obj(vec![
                ("cmd", JsonValue::Str("gamesize".into())),
                ("w", JsonValue::Int(prev_w as i64)),
                ("h", JsonValue::Int(prev_h as i64)),
            ]);
            let _ = call_with_retry(project, "cmd", "POST", Some(&restore), 10_000, false);
        }

        let sheet = if !tiles.is_empty() {
            compose_contact_sheet(&tiles, &sheet_out, 2.min(tiles.len()), 540, 0).ok()
        } else {
            None
        };
        for f in &temp_files {
            if f != &sheet_out {
                let _ = fs::remove_file(f);
            }
        }

        let mut lines = vec![format!(
            "ui_sweep ({} resolution(s)): {}",
            reports.len(),
            if all_passed { "PASS" } else { "ISSUES FOUND" }
        )];
        for rep in &reports {
            let w = rep.get_i64("w").unwrap_or(0);
            let h = rep.get_i64("h").unwrap_or(0);
            let passed = rep.get_bool("passed") == Some(true);
            if passed {
                lines.push(format!("  {w}x{h}: OK"));
            } else {
                let mut iss_parts = Vec::new();
                if let Some(entries) = rep.get("issues").and_then(|v| v.as_object()) {
                    for (k, v) in entries {
                        if v.as_f64().unwrap_or(0.0) > 0.0 {
                            iss_parts.push(format!("{k}={}", v.to_compact_string()));
                        }
                    }
                }
                let detail = if iss_parts.is_empty() {
                    format!("{} flagged", rep.get_i64("flaggedCount").unwrap_or(0))
                } else {
                    iss_parts.join(", ")
                };
                lines.push(format!("  {w}x{h}: {detail}"));
            }
        }
        let mut out = JsonValue::obj(vec![
            ("ok", JsonValue::Bool(true)),
            ("mode", JsonValue::Str("ui_sweep".into())),
            ("passed", JsonValue::Bool(all_passed)),
            ("reports", JsonValue::Array(reports)),
        ]);
        if prev_w > 0 && prev_h > 0 {
            out.set("restoredScreen", JsonValue::Str(format!("{prev_w}x{prev_h}")));
        }
        if let Some(sh) = sheet {
            if let Some(f) = sh.get_str("file") {
                let sw = sh.get_i64("width").unwrap_or(0);
                let shh = sh.get_i64("height").unwrap_or(0);
                lines.push(format!("  contactSheet: {f} ({sw}x{shh})"));
                out.set("shot", JsonValue::Str(f.to_string()));
                out.set("file", JsonValue::Str(f.to_string()));
                out.set("w", JsonValue::Int(sw));
                out.set("h", JsonValue::Int(shh));
            }
        }
        out.set("text", JsonValue::Str(lines.join("\n")));
        return Ok(out);
    }

    let mut body = args.clone();
    body.set("mode", JsonValue::Str(mode));
    call_with_retry(project, "verify", "POST", Some(&body), 60_000, false)
        .map_err(|e| format!("{e:?}"))
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn png_roundtrip_diff_annotate_and_contact_sheet() {
        let dir = std::env::temp_dir().join(format!("unitylab-png-test-{}", crate::bridge::random_hex(4)));
        let _ = fs::create_dir_all(&dir);
        let a_path = dir.join("a.png");
        let b_path = dir.join("b.png");
        let diff_path = dir.join("a.diff.png");
        let over_path = dir.join("a.overlay.png");
        let ann_path = dir.join("a.annotated.png");
        let sheet_path = dir.join("sheet.png");

        let mut img_a = RgbaImage {
            width: 64,
            height: 64,
            data: vec![0; 64 * 64 * 4],
        };
        for y in 0..64 {
            for x in 0..64 {
                let k = (y * 64 + x) * 4;
                img_a.data[k] = (x * 4) as u8;
                img_a.data[k + 1] = (y * 4) as u8;
                img_a.data[k + 2] = 128;
                img_a.data[k + 3] = 255;
            }
        }
        write_png(&a_path, &img_a).expect("write a.png");
        let decoded = read_png(&a_path).expect("read a.png");
        assert_eq!(decoded.width, 64);
        assert_eq!(decoded.height, 64);
        assert_eq!(decoded.data, img_a.data);

        // Create modified image B (10x10 red patch)
        let mut img_b = img_a.clone();
        for y in 10..20 {
            for x in 10..20 {
                let k = (y * 64 + x) * 4;
                img_b.data[k] = 255;
                img_b.data[k + 1] = 0;
                img_b.data[k + 2] = 0;
            }
        }
        write_png(&b_path, &img_b).expect("write b.png");

        let cmp = compare_ref_png(&a_path, &b_path, None, "stretch", 8, 0.002, Some(&diff_path), Some(&over_path));
        assert_eq!(cmp.get_bool("ok"), Some(false));
        assert_eq!(cmp.get_i64("diffPixels"), Some(100));
        assert!(diff_path.is_file());
        assert!(over_path.is_file());

        let items = vec![JsonValue::obj(vec![
            ("id", JsonValue::Str("1".into())),
            ("role", JsonValue::Str("button".into())),
            ("path", JsonValue::Str("Canvas/Play".into())),
            ("interactable", JsonValue::Bool(true)),
            (
                "rect",
                JsonValue::Array(vec![
                    JsonValue::Int(8),
                    JsonValue::Int(8),
                    JsonValue::Int(32),
                    JsonValue::Int(20),
                ]),
            ),
        ])];
        let ann = annotate_png(&a_path, &items, &ann_path, false, Some("64x64"), 30).expect("annotate");
        assert_eq!(ann.get_i64("count"), Some(1));
        assert!(ann_path.is_file());

        let sh = compose_contact_sheet(
            &[(a_path.clone(), "iso".into()), (b_path.clone(), "front".into())],
            &sheet_path,
            2,
            64,
            64,
        )
        .expect("sheet");
        assert_eq!(sh.get_i64("count"), Some(2));
        assert!(sheet_path.is_file());

        let _ = fs::remove_dir_all(&dir);
    }
}
