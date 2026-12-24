use core::hint::black_box;
use core::ptr;
use core::sync::atomic::{compiler_fence, Ordering};

#[inline(never)]
pub fn zeroize_bytes(buf: &mut [u8]) {
    for b in buf.iter_mut() {
        unsafe {
            core::ptr::write_volatile(b, 0);
        }
    }
    compiler_fence(Ordering::SeqCst);
}

#[inline(never)]
fn zeroize_u32(buf: &mut [u32]) {
    for w in buf.iter_mut() {
        unsafe {
            core::ptr::write_volatile(w, 0);
        }
    }
    compiler_fence(Ordering::SeqCst);
}

// ---------- Pure Rust SHA-256 (FIPS 180-4) ----------

const K256: [u32; 64] = [
    0x428a2f98, 0x71374491, 0xb5c0fbcf, 0xe9b5dba5, 0x3956c25b, 0x59f111f1, 0x923f82a4, 0xab1c5ed5,
    0xd807aa98, 0x12835b01, 0x243185be, 0x550c7dc3, 0x72be5d74, 0x80deb1fe, 0x9bdc06a7, 0xc19bf174,
    0xe49b69c1, 0xefbe4786, 0x0fc19dc6, 0x240ca1cc, 0x2de92c6f, 0x4a7484aa, 0x5cb0a9dc, 0x76f988da,
    0x983e5152, 0xa831c66d, 0xb00327c8, 0xbf597fc7, 0xc6e00bf3, 0xd5a79147, 0x06ca6351, 0x14292967,
    0x27b70a85, 0x2e1b2138, 0x4d2c6dfc, 0x53380d13, 0x650a7354, 0x766a0abb, 0x81c2c92e, 0x92722c85,
    0xa2bfe8a1, 0xa81a664b, 0xc24b8b70, 0xc76c51a3, 0xd192e819, 0xd6990624, 0xf40e3585, 0x106aa070,
    0x19a4c116, 0x1e376c08, 0x2748774c, 0x34b0bcb5, 0x391c0cb3, 0x4ed8aa4a, 0x5b9cca4f, 0x682e6ff3,
    0x748f82ee, 0x78a5636f, 0x84c87814, 0x8cc70208, 0x90befffa, 0xa4506ceb, 0xbef9a3f7, 0xc67178f2,
];

pub struct Sha256 {
    state: [u32; 8],
    buf: [u8; 64],
    buf_len: usize,
    total_len: u64,
}

impl Sha256 {
    pub fn new() -> Self {
        Self {
            state: [
                0x6a09e667, 0xbb67ae85, 0x3c6ef372, 0xa54ff53a,
                0x510e527f, 0x9b05688c, 0x1f83d9ab, 0x5be0cd19,
            ],
            buf: [0u8; 64],
            buf_len: 0,
            total_len: 0,
        }
    }

    pub fn update(&mut self, mut data: &[u8]) {
        self.total_len = self.total_len.wrapping_add(data.len() as u64);
        if self.buf_len > 0 {
            let take = (64 - self.buf_len).min(data.len());
            self.buf[self.buf_len..self.buf_len + take].copy_from_slice(&data[..take]);
            self.buf_len += take;
            data = &data[take..];
            if self.buf_len == 64 {
                let block = self.buf;
                self.compress(&block);
                self.buf_len = 0;
            }
        }
        while data.len() >= 64 {
            let mut block = [0u8; 64];
            block.copy_from_slice(&data[..64]);
            self.compress(&block);
            data = &data[64..];
        }
        if !data.is_empty() {
            self.buf[..data.len()].copy_from_slice(data);
            self.buf_len = data.len();
        }
    }

    pub fn finalize(mut self) -> [u8; 32] {
        let bit_len = self.total_len.wrapping_mul(8);
        self.buf[self.buf_len] = 0x80;
        self.buf_len += 1;
        if self.buf_len > 56 {
            for b in &mut self.buf[self.buf_len..64] {
                *b = 0;
            }
            let block = self.buf;
            self.compress(&block);
            self.buf_len = 0;
        }
        for b in &mut self.buf[self.buf_len..56] {
            *b = 0;
        }
        self.buf[56..64].copy_from_slice(&bit_len.to_be_bytes());
        let block = self.buf;
        self.compress(&block);
        let mut out = [0u8; 32];
        for (i, w) in self.state.iter().enumerate() {
            out[i * 4..i * 4 + 4].copy_from_slice(&w.to_be_bytes());
        }
        zeroize_bytes(&mut self.buf);
        zeroize_u32(&mut self.state);
        out
    }

    fn compress(&mut self, block: &[u8; 64]) {
        let mut w = [0u32; 64];
        for i in 0..16 {
            w[i] = u32::from_be_bytes([
                block[i * 4],
                block[i * 4 + 1],
                block[i * 4 + 2],
                block[i * 4 + 3],
            ]);
        }
        for i in 16..64 {
            let s0 = w[i - 15].rotate_right(7) ^ w[i - 15].rotate_right(18) ^ (w[i - 15] >> 3);
            let s1 = w[i - 2].rotate_right(17) ^ w[i - 2].rotate_right(19) ^ (w[i - 2] >> 10);
            w[i] = w[i - 16].wrapping_add(s0).wrapping_add(w[i - 7]).wrapping_add(s1);
        }
        let [mut a, mut b, mut c, mut d, mut e, mut f, mut g, mut h] = self.state;
        for i in 0..64 {
            let s1 = e.rotate_right(6) ^ e.rotate_right(11) ^ e.rotate_right(25);
            let ch = (e & f) ^ ((!e) & g);
            let t1 = h.wrapping_add(s1).wrapping_add(ch).wrapping_add(K256[i]).wrapping_add(w[i]);
            let s0 = a.rotate_right(2) ^ a.rotate_right(13) ^ a.rotate_right(22);
            let maj = (a & b) ^ (a & c) ^ (b & c);
            let t2 = s0.wrapping_add(maj);
            h = g;
            g = f;
            f = e;
            e = d.wrapping_add(t1);
            d = c;
            c = b;
            b = a;
            a = t1.wrapping_add(t2);
        }
        self.state[0] = self.state[0].wrapping_add(a);
        self.state[1] = self.state[1].wrapping_add(b);
        self.state[2] = self.state[2].wrapping_add(c);
        self.state[3] = self.state[3].wrapping_add(d);
        self.state[4] = self.state[4].wrapping_add(e);
        self.state[5] = self.state[5].wrapping_add(f);
        self.state[6] = self.state[6].wrapping_add(g);
        self.state[7] = self.state[7].wrapping_add(h);
        zeroize_u32(&mut w);
    }
}

pub fn sha256(data: &[u8]) -> [u8; 32] {
    let mut h = Sha256::new();
    h.update(data);
    h.finalize()
}

pub fn hmac_sha256_parts(key: &[u8], parts: &[&[u8]]) -> [u8; 32] {
    let mut k_block = [0u8; 64];
    if key.len() > 64 {
        let mut kh = sha256(key);
        k_block[..32].copy_from_slice(&kh);
        zeroize_bytes(&mut kh);
    } else {
        k_block[..key.len()].copy_from_slice(key);
    }
    let mut i_pad = [0x36u8; 64];
    let mut o_pad = [0x5cu8; 64];
    for i in 0..64 {
        i_pad[i] ^= k_block[i];
        o_pad[i] ^= k_block[i];
    }
    let mut inner = Sha256::new();
    inner.update(&i_pad);
    for p in parts {
        inner.update(p);
    }
    let mut inner_hash = inner.finalize();
    let mut outer = Sha256::new();
    outer.update(&o_pad);
    outer.update(&inner_hash);
    let out = outer.finalize();
    zeroize_bytes(&mut k_block);
    zeroize_bytes(&mut i_pad);
    zeroize_bytes(&mut o_pad);
    zeroize_bytes(&mut inner_hash);
    out
}

pub fn ct_eq_32(a: &[u8; 32], b: &[u8]) -> bool {
    if b.len() != 32 {
        return false;
    }
    let mut diff = 0u8;
    for i in 0..32 {
        diff |= black_box(a[i] ^ b[i]);
    }
    black_box(diff) == 0
}

// ---------- Pure Rust ChaCha20 (RFC 8439) ----------

#[inline(always)]
fn qr(s: &mut [u32; 16], a: usize, b: usize, c: usize, d: usize) {
    s[a] = s[a].wrapping_add(s[b]); s[d] ^= s[a]; s[d] = s[d].rotate_left(16);
    s[c] = s[c].wrapping_add(s[d]); s[b] ^= s[c]; s[b] = s[b].rotate_left(12);
    s[a] = s[a].wrapping_add(s[b]); s[d] ^= s[a]; s[d] = s[d].rotate_left(8);
    s[c] = s[c].wrapping_add(s[d]); s[b] ^= s[c]; s[b] = s[b].rotate_left(7);
}

fn chacha20_block(key: &[u8; 32], counter: u32, nonce: &[u8; 12]) -> [u8; 64] {
    let mut st = [0u32; 16];
    st[0] = 0x61707865;
    st[1] = 0x3320646e;
    st[2] = 0x79622d32;
    st[3] = 0x6b206574;
    for i in 0..8 {
        st[4 + i] = u32::from_le_bytes([key[i * 4], key[i * 4 + 1], key[i * 4 + 2], key[i * 4 + 3]]);
    }
    st[12] = counter;
    st[13] = u32::from_le_bytes([nonce[0], nonce[1], nonce[2], nonce[3]]);
    st[14] = u32::from_le_bytes([nonce[4], nonce[5], nonce[6], nonce[7]]);
    st[15] = u32::from_le_bytes([nonce[8], nonce[9], nonce[10], nonce[11]]);

    let mut w = st;
    for _ in 0..10 {
        qr(&mut w, 0, 4, 8, 12);
        qr(&mut w, 1, 5, 9, 13);
        qr(&mut w, 2, 6, 10, 14);
        qr(&mut w, 3, 7, 11, 15);
        qr(&mut w, 0, 5, 10, 15);
        qr(&mut w, 1, 6, 11, 12);
        qr(&mut w, 2, 7, 8, 13);
        qr(&mut w, 3, 4, 9, 14);
    }
    let mut out = [0u8; 64];
    for i in 0..16 {
        let v = w[i].wrapping_add(st[i]).to_le_bytes();
        out[i * 4..i * 4 + 4].copy_from_slice(&v);
    }
    zeroize_u32(&mut w);
    zeroize_u32(&mut st);
    out
}

pub fn chacha20_xor(key: &[u8; 32], nonce: &[u8; 12], start_counter: u32, input: &[u8], output: &mut [u8]) {
    let mut counter = start_counter;
    let mut offset = 0usize;
    while offset < input.len() {
        let mut ks = chacha20_block(key, counter, nonce);
        counter = counter.wrapping_add(1);
        let n = (input.len() - offset).min(64);
        for i in 0..n {
            output[offset + i] = input[offset + i] ^ ks[i];
        }
        zeroize_bytes(&mut ks);
        offset += n;
    }
}

// ---------- Base64, ASN.1 DER & ECDSA P-256 (Windows CNG, used for signed GitHub release verification) ----------

const BCRYPT_ECDSA_PUBLIC_P256_MAGIC: u32 = 0x3153_4345; // "ECS1"

#[link(name = "bcrypt")]
extern "system" {
    fn BCryptOpenAlgorithmProvider(
        ph_algorithm: *mut isize,
        psz_alg_id: *const u16,
        psz_implementation: *const u16,
        dw_flags: u32,
    ) -> i32;
    fn BCryptCloseAlgorithmProvider(h_algorithm: isize, dw_flags: u32) -> i32;
    fn BCryptImportKeyPair(
        h_algorithm: isize,
        h_import_key: isize,
        psz_blob_type: *const u16,
        ph_key: *mut isize,
        pb_input: *const u8,
        cb_input: u32,
        dw_flags: u32,
    ) -> i32;
    fn BCryptDestroyKey(h_key: isize) -> i32;
    fn BCryptVerifySignature(
        h_key: isize,
        p_padding_info: *const u8,
        pb_hash: *const u8,
        cb_hash: u32,
        pb_signature: *const u8,
        cb_signature: u32,
        dw_flags: u32,
    ) -> i32;
}

fn to_wide(s: &str) -> Vec<u16> {
    s.encode_utf16().chain(std::iter::once(0)).collect()
}

pub fn base64_decode(input: &str) -> Option<Vec<u8>> {
    let mut vals = Vec::with_capacity(input.len());
    let mut pad = 0usize;
    for b in input.bytes() {
        match b {
            b' ' | b'\r' | b'\n' | b'\t' => continue,
            b'A'..=b'Z' => {
                if pad > 0 { return None; }
                vals.push(b - b'A');
            }
            b'a'..=b'z' => {
                if pad > 0 { return None; }
                vals.push(b - b'a' + 26);
            }
            b'0'..=b'9' => {
                if pad > 0 { return None; }
                vals.push(b - b'0' + 52);
            }
            b'+' => {
                if pad > 0 { return None; }
                vals.push(62);
            }
            b'/' => {
                if pad > 0 { return None; }
                vals.push(63);
            }
            b'=' => {
                pad += 1;
                if pad > 2 { return None; }
            }
            _ => return None,
        }
    }
    let total = vals.len() + pad;
    if total % 4 != 0 {
        return None;
    }
    let mut out = Vec::with_capacity((total / 4) * 3);
    let mut i = 0usize;
    while i + 4 <= vals.len() {
        let a = vals[i] as u32;
        let b = vals[i + 1] as u32;
        let c = vals[i + 2] as u32;
        let d = vals[i + 3] as u32;
        out.push(((a << 2) | (b >> 4)) as u8);
        out.push((((b & 0x0f) << 4) | (c >> 2)) as u8);
        out.push((((c & 0x03) << 6) | d) as u8);
        i += 4;
    }
    let rem = vals.len() - i;
    if rem == 2 && pad == 2 {
        let a = vals[i] as u32;
        let b = vals[i + 1] as u32;
        out.push(((a << 2) | (b >> 4)) as u8);
    } else if rem == 3 && pad == 1 {
        let a = vals[i] as u32;
        let b = vals[i + 1] as u32;
        let c = vals[i + 2] as u32;
        out.push(((a << 2) | (b >> 4)) as u8);
        out.push((((b & 0x0f) << 4) | (c >> 2)) as u8);
    } else if rem != 0 {
        return None;
    }
    Some(out)
}

pub fn der_read_tlv(buf: &[u8]) -> Option<(u8, &[u8], &[u8])> {
    if buf.len() < 2 {
        return None;
    }
    let tag = buf[0];
    let len_b = buf[1];
    let (len, hdr_len) = if (len_b & 0x80) == 0 {
        (len_b as usize, 2usize)
    } else {
        let n = (len_b & 0x7f) as usize;
        if n == 0 || n > 4 || buf.len() < 2 + n {
            return None;
        }
        let mut l = 0usize;
        for &b in &buf[2..2 + n] {
            l = (l << 8) | (b as usize);
        }
        (l, 2 + n)
    };
    if buf.len() < hdr_len + len {
        return None;
    }
    Some((tag, &buf[hdr_len..hdr_len + len], &buf[hdr_len + len..]))
}

/// Verifies an ASN.1 DER ECDSA P-256 SHA-256 signature against a Base64 DER SPKI public key via Windows CNG.
pub fn verify_ecdsa_p256_spki_b64(data: &[u8], der_sig: &[u8], spki_b64: &str) -> bool {
    let Some(spki) = base64_decode(spki_b64) else {
        return false;
    };
    let Some((t0, seq, _)) = der_read_tlv(&spki) else { return false };
    if t0 != 0x30 { return false; }
    let Some((t1, _, rest)) = der_read_tlv(seq) else { return false };
    if t1 != 0x30 { return false; }
    let Some((t2, bits, _)) = der_read_tlv(rest) else { return false };
    if t2 != 0x03 || bits.len() != 66 || bits[0] != 0 || bits[1] != 0x04 {
        return false;
    }
    let xy = &bits[2..66];

    let Some((st0, sseq, _)) = der_read_tlv(der_sig) else { return false };
    if st0 != 0x30 { return false; }
    let Some((tr, r_raw, srest)) = der_read_tlv(sseq) else { return false };
    let Some((ts, s_raw, _)) = der_read_tlv(srest) else { return false };
    if tr != 0x02 || ts != 0x02 { return false; }
    let copy_int32 = |raw: &[u8], dst: &mut [u8; 32]| -> bool {
        let mut s = raw;
        while s.len() > 1 && s[0] == 0 {
            s = &s[1..];
        }
        if s.len() > 32 {
            return false;
        }
        dst.fill(0);
        dst[32 - s.len()..].copy_from_slice(s);
        true
    };
    let mut raw_sig = [0u8; 64];
    let mut r32 = [0u8; 32];
    let mut s32 = [0u8; 32];
    if !copy_int32(r_raw, &mut r32) || !copy_int32(s_raw, &mut s32) {
        return false;
    }
    raw_sig[..32].copy_from_slice(&r32);
    raw_sig[32..].copy_from_slice(&s32);

    let mut blob = Vec::with_capacity(72);
    blob.extend_from_slice(&BCRYPT_ECDSA_PUBLIC_P256_MAGIC.to_le_bytes());
    blob.extend_from_slice(&32u32.to_le_bytes());
    blob.extend_from_slice(xy);

    let alg_w = to_wide("ECDSA_P256");
    let blob_type_w = to_wide("ECCPUBLICBLOB");
    let hash = sha256(data);

    unsafe {
        let mut h_alg: isize = 0;
        if BCryptOpenAlgorithmProvider(&mut h_alg, alg_w.as_ptr(), ptr::null(), 0) != 0 || h_alg == 0 {
            return false;
        }
        let mut h_key: isize = 0;
        let rc_imp = BCryptImportKeyPair(
            h_alg,
            0,
            blob_type_w.as_ptr(),
            &mut h_key,
            blob.as_ptr(),
            blob.len() as u32,
            0,
        );
        let ok = if rc_imp == 0 && h_key != 0 {
            let rc_ver = BCryptVerifySignature(
                h_key,
                ptr::null(),
                hash.as_ptr(),
                hash.len() as u32,
                raw_sig.as_ptr(),
                raw_sig.len() as u32,
                0,
            );
            BCryptDestroyKey(h_key);
            rc_ver == 0
        } else {
            false
        };
        BCryptCloseAlgorithmProvider(h_alg, 0);
        ok
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn base64_roundtrip_and_invalid() {
        assert_eq!(base64_decode("aGVsbG8=").as_deref(), Some(&b"hello"[..]));
        assert_eq!(base64_decode("YWJj").as_deref(), Some(&b"abc"[..]));
        assert!(base64_decode("!!!").is_none());
    }

    #[test]
    fn zeroize_and_ct_eq_work() {
        let mut secret = [0xAAu8; 32];
        let same = [0xAAu8; 32];
        assert!(ct_eq_32(&secret, &same));
        let mut diff = same;
        diff[31] ^= 1;
        assert!(!ct_eq_32(&secret, &diff));
        assert!(!ct_eq_32(&secret, &same[..31]));
        zeroize_bytes(&mut secret);
        assert_eq!(secret, [0u8; 32]);
    }
}
