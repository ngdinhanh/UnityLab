// Pure-Rust, zero-dependency RFC 1951 (DEFLATE), RFC 1950 (zlib), RFC 1952 (gzip), CRC-32 & Adler-32.
// Powers both PNG decoding/encoding (png_image.rs) and .tar.gz self-update extraction (updater.rs).

use std::collections::HashMap;

pub fn crc32(data: &[u8]) -> u32 {
    let mut c: u32 = 0xFFFF_FFFF;
    for &b in data {
        c ^= b as u32;
        for _ in 0..8 {
            c = if (c & 1) != 0 {
                0xEDB8_8320 ^ (c >> 1)
            } else {
                c >> 1
            };
        }
    }
    !c
}

pub fn adler32(data: &[u8]) -> u32 {
    const MOD: u32 = 65521;
    let mut a: u32 = 1;
    let mut b: u32 = 0;
    for chunk in data.chunks(5552) {
        for &byte in chunk {
            a += byte as u32;
            b += a;
        }
        a %= MOD;
        b %= MOD;
    }
    (b << 16) | a
}

// ---------- Bit Reader (LSB-first per RFC 1951) ----------

struct BitReader<'a> {
    data: &'a [u8],
    pos: usize,
    bit_buf: u64,
    bit_cnt: u32,
}

impl<'a> BitReader<'a> {
    fn new(data: &'a [u8]) -> Self {
        Self {
            data,
            pos: 0,
            bit_buf: 0,
            bit_cnt: 0,
        }
    }

    #[inline]
    fn fill(&mut self, n: u32) -> Result<(), String> {
        while self.bit_cnt < n {
            if self.pos >= self.data.len() {
                return Err("unexpected EOF in DEFLATE stream".into());
            }
            self.bit_buf |= (self.data[self.pos] as u64) << self.bit_cnt;
            self.pos += 1;
            self.bit_cnt += 8;
        }
        Ok(())
    }

    #[inline]
    fn read_bits(&mut self, n: u32) -> Result<u32, String> {
        if n == 0 {
            return Ok(0);
        }
        self.fill(n)?;
        let val = (self.bit_buf & ((1u64 << n) - 1)) as u32;
        self.bit_buf >>= n;
        self.bit_cnt -= n;
        Ok(val)
    }

    fn align_byte(&mut self) {
        let drop_bits = self.bit_cnt & 7;
        self.bit_buf >>= drop_bits;
        self.bit_cnt -= drop_bits;
    }

    fn read_bytes(&mut self, n: usize) -> Result<&'a [u8], String> {
        // Rewind unused full bytes from bit_buf back into pos
        let unused_bytes = (self.bit_cnt / 8) as usize;
        self.pos -= unused_bytes;
        self.bit_buf = 0;
        self.bit_cnt = 0;
        if self.pos + n > self.data.len() {
            return Err("unexpected EOF reading stored DEFLATE block".into());
        }
        let slice = &self.data[self.pos..self.pos + n];
        self.pos += n;
        Ok(slice)
    }
}

// ---------- Canonical Huffman Decoder ----------

struct HuffTable {
    max_bits: u32,
    // Fast lookup table for codes up to 15 bits (stored indexed by bit-reversed code? No, canonical bit-by-bit or 9-bit primary + fallback).
    // Canonical prefix table: count[len] and symbols sorted by (len, symbol) — simple, tiny, and fast!
    counts: [u16; 16],
    symbols: Vec<u16>,
}

impl HuffTable {
    fn from_lengths(lengths: &[u8]) -> Result<Self, String> {
        let mut counts = [0u16; 16];
        let mut max_bits = 0u32;
        for &len in lengths {
            if len > 15 {
                return Err("Huffman code length > 15".into());
            }
            if len > 0 {
                counts[len as usize] += 1;
                if (len as u32) > max_bits {
                    max_bits = len as u32;
                }
            }
        }
        let mut offsets = [0usize; 16];
        let mut total = 0usize;
        for bits in 1..=15 {
            offsets[bits] = total;
            total += counts[bits] as usize;
        }
        let mut symbols = vec![0u16; total];
        for (sym, &len) in lengths.iter().enumerate() {
            if len > 0 {
                let idx = offsets[len as usize];
                symbols[idx] = sym as u16;
                offsets[len as usize] += 1;
            }
        }
        Ok(Self {
            max_bits,
            counts,
            symbols,
        })
    }

    #[inline]
    fn decode(&self, br: &mut BitReader<'_>) -> Result<u16, String> {
        let mut code: i32 = 0;
        let mut first: i32 = 0;
        let mut index: usize = 0;
        for len in 1..=(self.max_bits as usize) {
            code |= br.read_bits(1)? as i32;
            let count = self.counts[len] as i32;
            if code - count < first {
                return Ok(self.symbols[index + (code - first) as usize]);
            }
            index += count as usize;
            first = (first + count) << 1;
            code <<= 1;
        }
        Err("invalid Huffman code in DEFLATE stream".into())
    }
}

fn fixed_lit_table() -> HuffTable {
    let mut lens = [0u8; 288];
    for l in &mut lens[0..=143] {
        *l = 8;
    }
    for l in &mut lens[144..=255] {
        *l = 9;
    }
    for l in &mut lens[256..=279] {
        *l = 7;
    }
    for l in &mut lens[280..=287] {
        *l = 8;
    }
    HuffTable::from_lengths(&lens).unwrap()
}

fn fixed_dist_table() -> HuffTable {
    HuffTable::from_lengths(&[5u8; 32]).unwrap()
}

const LEN_BASE: [u16; 29] = [
    3, 4, 5, 6, 7, 8, 9, 10, 11, 13, 15, 17, 19, 23, 27, 31, 35, 43, 51, 59, 67, 83, 99, 115,
    131, 163, 195, 227, 258,
];
const LEN_EXTRA: [u8; 29] = [
    0, 0, 0, 0, 0, 0, 0, 0, 1, 1, 1, 1, 2, 2, 2, 2, 3, 3, 3, 3, 4, 4, 4, 4, 5, 5, 5, 5, 0,
];
const DIST_BASE: [u16; 30] = [
    1, 2, 3, 4, 5, 7, 9, 13, 17, 25, 33, 49, 65, 97, 129, 193, 257, 385, 513, 769, 1025, 1537,
    2049, 3073, 4097, 6145, 8193, 12289, 16385, 24577,
];
const DIST_EXTRA: [u8; 30] = [
    0, 0, 0, 0, 1, 1, 2, 2, 3, 3, 4, 4, 5, 5, 6, 6, 7, 7, 8, 8, 9, 9, 10, 10, 11, 11, 12, 12,
    13, 13,
];
const CL_ORDER: [usize; 19] = [
    16, 17, 18, 0, 8, 7, 9, 6, 10, 5, 11, 4, 12, 3, 13, 2, 14, 1, 15,
];

/// Decompress raw RFC 1951 DEFLATE bytes with `max_out` safety cap.
pub fn inflate_raw(input: &[u8], max_out: usize) -> Result<Vec<u8>, String> {
    let mut br = BitReader::new(input);
    let mut out = Vec::new();
    let fixed_lit = fixed_lit_table();
    let fixed_dist = fixed_dist_table();

    loop {
        let bfinal = br.read_bits(1)?;
        let btype = br.read_bits(2)?;
        match btype {
            0 => {
                br.align_byte();
                let hdr = br.read_bytes(4)?;
                let len = u16::from_le_bytes([hdr[0], hdr[1]]) as usize;
                let nlen = u16::from_le_bytes([hdr[2], hdr[3]]) as usize;
                if (len ^ 0xFFFF) != nlen {
                    return Err("invalid stored block length complement in DEFLATE".into());
                }
                if out.len().saturating_add(len) > max_out {
                    return Err("DEFLATE output exceeds max_out limit".into());
                }
                out.extend_from_slice(br.read_bytes(len)?);
            }
            1 | 2 => {
                let (dyn_lit, dyn_dist);
                let (lit_tbl, dist_tbl) = if btype == 1 {
                    (&fixed_lit, &fixed_dist)
                } else {
                    let hlit = (br.read_bits(5)? as usize) + 257;
                    let hdist = (br.read_bits(5)? as usize) + 1;
                    let hclen = (br.read_bits(4)? as usize) + 4;
                    let mut cl_lens = [0u8; 19];
                    for i in 0..hclen {
                        cl_lens[CL_ORDER[i]] = br.read_bits(3)? as u8;
                    }
                    let cl_tbl = HuffTable::from_lengths(&cl_lens)?;
                    let total = hlit + hdist;
                    let mut all_lens = Vec::with_capacity(total);
                    while all_lens.len() < total {
                        let sym = cl_tbl.decode(&mut br)?;
                        match sym {
                            0..=15 => all_lens.push(sym as u8),
                            16 => {
                                let prev = *all_lens
                                    .last()
                                    .ok_or_else(|| "DEFLATE repeat code 16 with no previous length".to_string())?;
                                let rep = (br.read_bits(2)? as usize) + 3;
                                for _ in 0..rep {
                                    all_lens.push(prev);
                                }
                            }
                            17 => {
                                let rep = (br.read_bits(3)? as usize) + 3;
                                all_lens.resize(all_lens.len() + rep, 0);
                            }
                            18 => {
                                let rep = (br.read_bits(7)? as usize) + 11;
                                all_lens.resize(all_lens.len() + rep, 0);
                            }
                            _ => return Err("invalid code length symbol in DEFLATE".into()),
                        }
                    }
                    if all_lens.len() > total {
                        return Err("code length overflow in DEFLATE header".into());
                    }
                    dyn_lit = HuffTable::from_lengths(&all_lens[..hlit])?;
                    dyn_dist = HuffTable::from_lengths(&all_lens[hlit..])?;
                    (&dyn_lit, &dyn_dist)
                };

                loop {
                    let sym = lit_tbl.decode(&mut br)?;
                    if sym < 256 {
                        if out.len() >= max_out {
                            return Err("DEFLATE output exceeds max_out limit".into());
                        }
                        out.push(sym as u8);
                    } else if sym == 256 {
                        break;
                    } else {
                        let li = (sym as usize) - 257;
                        if li >= LEN_BASE.len() {
                            return Err(format!("invalid DEFLATE length symbol {sym}"));
                        }
                        let length = (LEN_BASE[li] as usize) + (br.read_bits(LEN_EXTRA[li] as u32)? as usize);
                        let di = dist_tbl.decode(&mut br)? as usize;
                        if di >= DIST_BASE.len() {
                            return Err(format!("invalid DEFLATE distance symbol {di}"));
                        }
                        let dist = (DIST_BASE[di] as usize) + (br.read_bits(DIST_EXTRA[di] as u32)? as usize);
                        if dist == 0 || dist > out.len() {
                            return Err("DEFLATE back-reference before start of output".into());
                        }
                        if out.len().saturating_add(length) > max_out {
                            return Err("DEFLATE output exceeds max_out limit".into());
                        }
                        out.reserve(length);
                        for _ in 0..length {
                            let b = out[out.len() - dist];
                            out.push(b);
                        }
                    }
                }
            }
            _ => return Err("reserved DEFLATE block type 3".into()),
        }
        if bfinal != 0 {
            break;
        }
    }
    Ok(out)
}

/// Decompress RFC 1950 zlib stream (used in PNG IDAT chunks).
pub fn zlib_decompress(input: &[u8], max_out: usize) -> Result<Vec<u8>, String> {
    if input.len() < 6 {
        return Err("truncated zlib stream".into());
    }
    let cmf = input[0];
    let flg = input[1];
    if (cmf & 0x0F) != 8 {
        return Err(format!("unsupported zlib compression method {}", cmf & 0x0F));
    }
    if (((cmf as u16) << 8) | (flg as u16)) % 31 != 0 {
        return Err("invalid zlib header checksum".into());
    }
    if (flg & 0x20) != 0 {
        return Err("preset dictionary in zlib stream not supported".into());
    }
    let out = inflate_raw(&input[2..input.len() - 4], max_out)?;
    let expected = u32::from_be_bytes([
        input[input.len() - 4],
        input[input.len() - 3],
        input[input.len() - 2],
        input[input.len() - 1],
    ]);
    let actual = adler32(&out);
    if actual != expected {
        return Err(format!("zlib adler32 mismatch: got {actual:#010x}, expected {expected:#010x}"));
    }
    Ok(out)
}

/// Decompress RFC 1952 gzip stream (used for `.tar.gz` update archives).
pub fn gzip_decompress(input: &[u8], max_out: usize) -> Result<Vec<u8>, String> {
    if input.len() < 18 || input[0] != 0x1F || input[1] != 0x8B || input[2] != 8 {
        return Err("invalid gzip header".into());
    }
    let flg = input[3];
    let mut pos = 10usize;
    if (flg & 0x04) != 0 {
        if pos + 2 > input.len() {
            return Err("truncated gzip FEXTRA".into());
        }
        let xlen = u16::from_le_bytes([input[pos], input[pos + 1]]) as usize;
        pos += 2 + xlen;
    }
    if (flg & 0x08) != 0 {
        while pos < input.len() && input[pos] != 0 {
            pos += 1;
        }
        pos += 1;
    }
    if (flg & 0x10) != 0 {
        while pos < input.len() && input[pos] != 0 {
            pos += 1;
        }
        pos += 1;
    }
    if (flg & 0x02) != 0 {
        pos += 2;
    }
    if pos + 8 > input.len() {
        return Err("truncated gzip payload".into());
    }
    let out = inflate_raw(&input[pos..input.len() - 8], max_out)?;
    let exp_crc = u32::from_le_bytes([
        input[input.len() - 8],
        input[input.len() - 7],
        input[input.len() - 6],
        input[input.len() - 5],
    ]);
    let exp_size = u32::from_le_bytes([
        input[input.len() - 4],
        input[input.len() - 3],
        input[input.len() - 2],
        input[input.len() - 1],
    ]);
    let act_crc = crc32(&out);
    if act_crc != exp_crc {
        return Err(format!("gzip CRC32 mismatch: got {act_crc:#010x}, expected {exp_crc:#010x}"));
    }
    if (out.len() as u32) != exp_size {
        return Err(format!("gzip ISIZE mismatch: got {}, expected {exp_size}", out.len()));
    }
    Ok(out)
}

// ---------- Fast LZ77 + Fixed-Huffman RFC 1951 DEFLATE Encoder ----------

struct BitWriter {
    out: Vec<u8>,
    bit_buf: u64,
    bit_cnt: u32,
}

impl BitWriter {
    fn new(cap: usize) -> Self {
        Self {
            out: Vec::with_capacity(cap),
            bit_buf: 0,
            bit_cnt: 0,
        }
    }

    #[inline]
    fn write_bits(&mut self, val: u32, n: u32) {
        self.bit_buf |= (val as u64) << self.bit_cnt;
        self.bit_cnt += n;
        while self.bit_cnt >= 8 {
            self.out.push((self.bit_buf & 0xFF) as u8);
            self.bit_buf >>= 8;
            self.bit_cnt -= 8;
        }
    }

    #[inline]
    fn write_huff_msb(&mut self, code: u32, bits: u32) {
        let mut rev = 0u32;
        for i in 0..bits {
            if (code & (1 << (bits - 1 - i))) != 0 {
                rev |= 1 << i;
            }
        }
        self.write_bits(rev, bits);
    }

    #[inline]
    fn write_fixed_lit(&mut self, sym: u16) {
        if sym <= 143 {
            self.write_huff_msb(0x30 + (sym as u32), 8);
        } else if sym <= 255 {
            self.write_huff_msb(0x190 + ((sym - 144) as u32), 9);
        } else if sym <= 279 {
            self.write_huff_msb((sym - 256) as u32, 7);
        } else {
            self.write_huff_msb(0xC0 + ((sym - 280) as u32), 8);
        }
    }

    fn finish(mut self) -> Vec<u8> {
        if self.bit_cnt > 0 {
            self.out.push((self.bit_buf & 0xFF) as u8);
        }
        self.out
    }
}

/// Fast RFC 1950 zlib compression (LZ77 hash-chain + fixed Huffman DEFLATE).
pub fn zlib_compress(input: &[u8]) -> Vec<u8> {
    let mut bw = BitWriter::new(input.len() / 2 + 16);
    // zlib header: CMF=0x78 (deflate, 32K window), FLG=0x01 (fast, valid mod-31 checksum)
    bw.out.push(0x78);
    bw.out.push(0x01);
    // Final block (1), fixed Huffman (01)
    bw.write_bits(1, 1);
    bw.write_bits(1, 2);

    let mut head: HashMap<u32, usize> = HashMap::new();
    let len = input.len();
    let mut i = 0usize;
    while i < len {
        let mut best_len = 0usize;
        let mut best_dist = 0usize;
        if i + 3 <= len {
            let key = ((input[i] as u32) << 16) | ((input[i + 1] as u32) << 8) | (input[i + 2] as u32);
            if let Some(&prev) = head.get(&key) {
                let dist = i - prev;
                if dist > 0 && dist <= 32768 {
                    let max_m = (len - i).min(258);
                    let mut m = 0usize;
                    while m < max_m && input[prev + m] == input[i + m] {
                        m += 1;
                    }
                    if m >= 3 {
                        best_len = m;
                        best_dist = dist;
                    }
                }
            }
            head.insert(key, i);
        }

        if best_len >= 3 {
            // Find length symbol
            let mut li = 0usize;
            while li + 1 < LEN_BASE.len() && (LEN_BASE[li + 1] as usize) <= best_len {
                li += 1;
            }
            bw.write_fixed_lit((257 + li) as u16);
            if LEN_EXTRA[li] > 0 {
                bw.write_bits((best_len - LEN_BASE[li] as usize) as u32, LEN_EXTRA[li] as u32);
            }
            // Find distance symbol
            let mut di = 0usize;
            while di + 1 < DIST_BASE.len() && (DIST_BASE[di + 1] as usize) <= best_dist {
                di += 1;
            }
            bw.write_huff_msb(di as u32, 5);
            if DIST_EXTRA[di] > 0 {
                bw.write_bits((best_dist - DIST_BASE[di] as usize) as u32, DIST_EXTRA[di] as u32);
            }
            // Insert intermediate positions for small matches
            let end = (i + best_len).min(len.saturating_sub(2));
            for p in (i + 1)..end.min(i + 4) {
                let k = ((input[p] as u32) << 16) | ((input[p + 1] as u32) << 8) | (input[p + 2] as u32);
                head.insert(k, p);
            }
            i += best_len;
        } else {
            bw.write_fixed_lit(input[i] as u16);
            i += 1;
        }
    }
    bw.write_fixed_lit(256); // end of block
    let mut out = bw.finish();
    out.extend_from_slice(&adler32(input).to_be_bytes());
    out
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn zlib_roundtrip_compresses_and_verifies() {
        let mut src = Vec::new();
        for i in 0..2000u32 {
            src.extend_from_slice(format!("UnityLab pixel row {i:04} RGBA RGBA RGBA\n").as_bytes());
        }
        let z = zlib_compress(&src);
        assert!(z.len() < src.len() / 4, "expected strong LZ77 compression: {} vs {}", z.len(), src.len());
        let dec = zlib_decompress(&z, src.len() + 1024).expect("decompress");
        assert_eq!(dec, src);
    }

    #[test]
    fn crc32_standard_vector() {
        assert_eq!(crc32(b"123456789"), 0xCBF4_3926);
        assert_eq!(adler32(b"Wikipedia"), 0x11E6_0398);
    }
}
