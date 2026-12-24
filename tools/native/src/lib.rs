pub mod crypto;
pub mod detour;

#[cfg(test)]
mod tests {
    use super::crypto::{chacha20_xor, hmac_sha256_parts, sha256};
    use super::detour::{
        ul_abi_version, ul_alloc_tramp_page, ul_detour_redirect, ul_detour_restore,
        ul_mono_read_bit, ul_mono_set_noinline, ul_mono_set_skip_vis, ul_write_swap_trampoline,
    };

    fn to_hex(b: &[u8]) -> String {
        b.iter().map(|x| format!("{x:02x}")).collect()
    }

    #[test]
    fn sha256_fips_vector() {
        assert_eq!(
            to_hex(&sha256(b"abc")),
            "ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad"
        );
        assert_eq!(
            to_hex(&sha256(b"")),
            "e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855"
        );
    }

    #[test]
    fn hmac_sha256_rfc4231_case1() {
        let key = [0x0bu8; 20];
        let mac = hmac_sha256_parts(&key, &[b"Hi There"]);
        assert_eq!(
            to_hex(&mac),
            "b0344c61d8db38535ca8afceaf0bf12b881dc200c9833da726e9376c2e32cff7"
        );
    }

    #[test]
    fn chacha20_rfc8439_vector() {
        let key: [u8; 32] = [
            0x00, 0x01, 0x02, 0x03, 0x04, 0x05, 0x06, 0x07,
            0x08, 0x09, 0x0a, 0x0b, 0x0c, 0x0d, 0x0e, 0x0f,
            0x10, 0x11, 0x12, 0x13, 0x14, 0x15, 0x16, 0x17,
            0x18, 0x19, 0x1a, 0x1b, 0x1c, 0x1d, 0x1e, 0x1f,
        ];
        let nonce: [u8; 12] = [0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x4a, 0x00, 0x00, 0x00, 0x00];
        let pt = b"Ladies and Gentlemen of the class of '99: If I could offer you only one tip for the future, sunscreen would be it.";
        let mut ct = vec![0u8; pt.len()];
        chacha20_xor(&key, &nonce, 1, pt, &mut ct);
        let expected = [
            0x6e, 0x2e, 0x35, 0x9a, 0x25, 0x68, 0xf9, 0x80, 0x41, 0xba, 0x07, 0x28, 0xdd, 0x0d, 0x69, 0x81,
            0xe9, 0x7e, 0x7a, 0xec, 0x1d, 0x43, 0x60, 0xc2, 0x0a, 0x27, 0xaf, 0xcc, 0xfd, 0x9f, 0xae, 0x0b,
        ];
        assert_eq!(&ct[..32], &expected);
    }

    #[test]
    fn detour_redirect_and_restore_on_code_page() {
        assert_eq!(ul_abi_version(), 2);

        #[link(name = "kernel32")]
        extern "system" {
            fn VirtualAlloc(addr: *mut u8, size: usize, alloc_type: u32, protect: u32) -> *mut u8;
            fn VirtualFree(addr: *mut u8, size: usize, free_type: u32) -> i32;
        }
        let code_page = unsafe { VirtualAlloc(core::ptr::null_mut(), 4096, 0x3000, 0x40) } as usize;
        assert_ne!(code_page, 0);

        let src = code_page + 64; // 8-byte aligned
        let dst_near = code_page + 256;
        let dst_far = code_page.wrapping_add(0x1_0000_0000usize);
        let orig_pattern: [u8; 14] = [0x90, 0x48, 0x83, 0xEC, 0x28, 0x33, 0xC0, 0x48, 0x83, 0xC4, 0x28, 0xC3, 0xCC, 0xCC];
        unsafe {
            core::ptr::copy_nonoverlapping(orig_pattern.as_ptr(), src as *mut u8, 14);
        }
        let mut saved = [0u8; 14];
        let mut written = 0i32;
        let mut atomic = 0i32;

        // 1. Far jump (now uses 5-byte E9 via W^X +-1.8GB relay stub!)
        let rc1 = unsafe { ul_detour_redirect(src, dst_far, saved.as_mut_ptr(), 0, &mut written, &mut atomic) };
        assert_eq!(rc1, 0);
        assert_eq!(written, 5);
        assert_eq!(atomic, 1);
        assert_eq!(&saved[..5], &orig_pattern[..5]);
        unsafe {
            assert_eq!(*(src as *const u8), 0xE9);
        }

        // 2. Redirect to near jump (5 byte near jump)
        let rc2 = unsafe { ul_detour_redirect(src, dst_near, saved.as_mut_ptr(), written, &mut written, &mut atomic) };
        assert_eq!(rc2, 0);
        assert_eq!(written, 5);
        assert_eq!(atomic, 1);
        unsafe {
            let cur = core::slice::from_raw_parts(src as *const u8, 14);
            assert_eq!(cur[0], 0xE9);
            assert_eq!(&cur[5..14], &orig_pattern[5..14]);
        }

        // 3. Restore original bytes
        let rc3 = unsafe { ul_detour_restore(src, saved.as_ptr(), written) };
        assert_eq!(rc3, 0);
        unsafe {
            let cur = core::slice::from_raw_parts(src as *const u8, 14);
            assert_eq!(cur, &orig_pattern);
        }

        // 4. Swap trampoline on W^X slab page
        let tramp_page = unsafe { ul_alloc_tramp_page() };
        assert_ne!(tramp_page, 0);
        let slot = tramp_page + 512;
        assert_eq!(unsafe { ul_write_swap_trampoline(slot, dst_near) }, 0);
        unsafe {
            let tr = core::slice::from_raw_parts(slot as *const u8, 17);
            assert_eq!(&tr[0..5], &[0x48, 0x87, 0xCA, 0xFF, 0x25]);
            VirtualFree(code_page as *mut u8, 0, 0x8000);
        }
    }

    #[test]
    fn mono_bitfields_work() {
        #[repr(C, align(8))]
        struct Aligned([u8; 64]);
        let mut fake_mono = Aligned([0u8; 64]);
        let base = fake_mono.0.as_mut_ptr() as usize;
        assert_eq!(unsafe { ul_mono_set_noinline(base) }, 0);
        assert_eq!(u16::from_le_bytes([fake_mono.0[2], fake_mono.0[3]]), 0x0008);
        assert_eq!(unsafe { ul_mono_set_skip_vis(base, 32) }, 0);
        assert_eq!(unsafe { ul_mono_read_bit(base, 32, 1 << 13) }, 1);
        assert_eq!(unsafe { ul_mono_read_bit(base, 32, 1) }, 0);
    }
}
