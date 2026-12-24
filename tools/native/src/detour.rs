use core::mem::size_of;
use core::ptr;
use core::slice;
use core::sync::atomic::{fence, AtomicU16, AtomicU32, AtomicU64, Ordering};
use std::sync::Mutex;

const PAGE_NOACCESS: u32 = 0x01;
const PAGE_READONLY: u32 = 0x02;
const PAGE_READWRITE: u32 = 0x04;
const PAGE_WRITECOPY: u32 = 0x08;
const PAGE_EXECUTE_READ: u32 = 0x20;
const PAGE_EXECUTE_READWRITE: u32 = 0x40;
const PAGE_EXECUTE_WRITECOPY: u32 = 0x80;
const PAGE_GUARD: u32 = 0x100;

const MEM_COMMIT: u32 = 0x1000;
const MEM_FREE: u32 = 0x10000;

const FILE_MAP_WRITE: u32 = 0x0002;
const FILE_MAP_READ: u32 = 0x0004;
const FILE_MAP_EXECUTE: u32 = 0x0020;

const INVALID_HANDLE_VALUE: isize = -1;
const MAX_RELAY_RANGE: usize = 0x7000_0000; // ~1.75 GiB (safely within +-2 GiB rel32)
const PAGE_SIZE: usize = 0x1000;

const METHOD_IMPL_NOINLINING: u16 = 0x0008;
const MONO_SKIP_VISIBILITY_BIT: u32 = 1 << 13;

#[repr(C)]
#[derive(Clone, Copy)]
struct MemoryBasicInformation {
    base_address: *mut u8,
    allocation_base: *mut u8,
    allocation_protect: u32,
    partition_id: u16,
    region_size: usize,
    state: u32,
    protect: u32,
    type_: u32,
}

#[repr(C)]
struct SystemInfo {
    w_processor_architecture: u16,
    w_reserved: u16,
    dw_page_size: u32,
    lp_minimum_application_address: *mut u8,
    lp_maximum_application_address: *mut u8,
    dw_active_processor_mask: usize,
    dw_number_of_processors: u32,
    dw_processor_type: u32,
    dw_allocation_granularity: u32,
    w_processor_level: u16,
    w_processor_revision: u16,
}

#[link(name = "kernel32")]
extern "system" {
    fn VirtualProtect(addr: *mut u8, size: usize, new_protect: u32, old_protect: *mut u32) -> i32;
    fn VirtualQuery(addr: *const u8, buf: *mut MemoryBasicInformation, len: usize) -> usize;
    fn GetSystemInfo(info: *mut SystemInfo);
    fn CreateFileMappingW(
        h_file: isize,
        attrs: *const u8,
        fl_protect: u32,
        max_size_hi: u32,
        max_size_lo: u32,
        name: *const u16,
    ) -> isize;
    fn MapViewOfFile(
        h_map: isize,
        desired_access: u32,
        offset_hi: u32,
        offset_lo: u32,
        bytes_to_map: usize,
    ) -> *mut u8;
    fn MapViewOfFileEx(
        h_map: isize,
        desired_access: u32,
        offset_hi: u32,
        offset_lo: u32,
        bytes_to_map: usize,
        base_addr: *const u8,
    ) -> *mut u8;
    fn UnmapViewOfFile(base_addr: *const u8) -> i32;
    fn CloseHandle(h_obj: isize) -> i32;
    fn FlushInstructionCache(proc: isize, base_addr: *const u8, size: usize) -> i32;
    fn GetCurrentProcess() -> isize;
    fn GetLastError() -> u32;
}

#[derive(Clone, Copy)]
struct WxSlab {
    rx_base: usize,
    rw_base: usize,
    size: usize,
    used: usize,
}

static SLABS: Mutex<Vec<WxSlab>> = Mutex::new(Vec::new());

fn system_bounds() -> (usize, usize, usize) {
    unsafe {
        let mut si = core::mem::zeroed::<SystemInfo>();
        GetSystemInfo(&mut si);
        let gran = (si.dw_allocation_granularity as usize).max(0x10000);
        let min_addr = (si.lp_minimum_application_address as usize).max(0x10000);
        let max_addr = si.lp_maximum_application_address as usize;
        (gran, min_addr, max_addr)
    }
}

#[inline]
fn rel32_fits(src: usize, target: usize) -> bool {
    let rel = (target as i64).wrapping_sub((src as i64).wrapping_add(5));
    rel >= (i32::MIN as i64) && rel <= (i32::MAX as i64)
}

unsafe fn query_mbi(addr: usize) -> Option<MemoryBasicInformation> {
    let mut mbi = core::mem::zeroed::<MemoryBasicInformation>();
    let n = VirtualQuery(addr as *const u8, &mut mbi, size_of::<MemoryBasicInformation>());
    if n == 0 {
        None
    } else {
        Some(mbi)
    }
}

fn is_readable_protect(protect: u32) -> bool {
    if (protect & (PAGE_GUARD | PAGE_NOACCESS)) != 0 {
        return false;
    }
    matches!(
        protect & 0xFF,
        PAGE_READONLY
            | PAGE_READWRITE
            | PAGE_WRITECOPY
            | PAGE_EXECUTE_READ
            | PAGE_EXECUTE_READWRITE
            | PAGE_EXECUTE_WRITECOPY
    )
}

fn is_writable_protect(protect: u32) -> bool {
    if (protect & (PAGE_GUARD | PAGE_NOACCESS)) != 0 {
        return false;
    }
    matches!(
        protect & 0xFF,
        PAGE_READWRITE | PAGE_WRITECOPY | PAGE_EXECUTE_READWRITE | PAGE_EXECUTE_WRITECOPY
    )
}

unsafe fn is_range_readable(start: usize, len: usize) -> bool {
    if len == 0 {
        return true;
    }
    let Some(end) = start.checked_add(len) else {
        return false;
    };
    let mut cur = start;
    while cur < end {
        let Some(mbi) = query_mbi(cur) else {
            return false;
        };
        if mbi.state != MEM_COMMIT || !is_readable_protect(mbi.protect) || mbi.region_size == 0 {
            return false;
        }
        let region_end = (mbi.base_address as usize).saturating_add(mbi.region_size);
        if region_end <= cur {
            return false;
        }
        cur = region_end;
    }
    true
}

unsafe fn is_range_writable(start: usize, len: usize) -> bool {
    if len == 0 {
        return true;
    }
    let Some(end) = start.checked_add(len) else {
        return false;
    };
    let mut cur = start;
    while cur < end {
        let Some(mbi) = query_mbi(cur) else {
            return false;
        };
        if mbi.state != MEM_COMMIT || !is_writable_protect(mbi.protect) || mbi.region_size == 0 {
            return false;
        }
        let region_end = (mbi.base_address as usize).saturating_add(mbi.region_size);
        if region_end <= cur {
            return false;
        }
        cur = region_end;
    }
    true
}

unsafe fn try_map_rx_in_range(
    h_map: isize,
    slab_size: usize,
    gran: usize,
    lo: usize,
    hi: usize,
    anchor: usize,
) -> *mut u8 {
    let mut cur = lo;
    while cur < hi {
        let Some(mbi) = query_mbi(cur) else {
            break;
        };
        if mbi.region_size == 0 {
            break;
        }
        let reg_start = (mbi.base_address as usize).max(lo);
        let reg_end = (mbi.base_address as usize)
            .saturating_add(mbi.region_size)
            .min(hi);
        if mbi.state == MEM_FREE {
            let mut cand = (reg_start + gran - 1) & !(gran - 1);
            while cand.saturating_add(slab_size) <= reg_end {
                if rel32_fits(anchor, cand) && rel32_fits(anchor, cand + slab_size - 1) {
                    let rx = MapViewOfFileEx(
                        h_map,
                        FILE_MAP_EXECUTE | FILE_MAP_READ,
                        0,
                        0,
                        slab_size,
                        cand as *const u8,
                    );
                    if !rx.is_null() {
                        return rx;
                    }
                }
                cand = cand.saturating_add(gran);
            }
        }
        let next = (mbi.base_address as usize).saturating_add(mbi.region_size);
        if next <= cur {
            break;
        }
        cur = next;
    }
    ptr::null_mut()
}

unsafe fn alloc_wx_slab_near(anchor: Option<usize>) -> Option<WxSlab> {
    let (gran, min_addr, max_addr) = system_bounds();
    let slab_size = gran;
    let h_map = CreateFileMappingW(
        INVALID_HANDLE_VALUE,
        ptr::null(),
        PAGE_EXECUTE_READWRITE,
        0,
        slab_size as u32,
        ptr::null(),
    );
    if h_map == 0 {
        return None;
    }

    let rw_ptr = MapViewOfFile(h_map, FILE_MAP_WRITE, 0, 0, slab_size);
    if rw_ptr.is_null() {
        CloseHandle(h_map);
        return None;
    }

    let rx_ptr = if let Some(src) = anchor {
        let lo = src.saturating_sub(MAX_RELAY_RANGE).max(min_addr);
        let hi = src.saturating_add(MAX_RELAY_RANGE).min(max_addr);
        let mut rx = try_map_rx_in_range(h_map, slab_size, gran, src.max(lo), hi, src);
        if rx.is_null() && lo < src {
            rx = try_map_rx_in_range(h_map, slab_size, gran, lo, src.min(hi), src);
        }
        rx
    } else {
        MapViewOfFileEx(
            h_map,
            FILE_MAP_EXECUTE | FILE_MAP_READ,
            0,
            0,
            slab_size,
            ptr::null(),
        )
    };

    CloseHandle(h_map);
    if rx_ptr.is_null() {
        UnmapViewOfFile(rw_ptr);
        return None;
    }

    Some(WxSlab {
        rx_base: rx_ptr as usize,
        rw_base: rw_ptr as usize,
        size: slab_size,
        used: 0,
    })
}

unsafe fn alloc_relay_stub(src: usize, dst: usize) -> Option<usize> {
    let mut slabs = SLABS.lock().ok()?;
    let mut chosen_idx = None;
    for (idx, s) in slabs.iter().enumerate() {
        let off = (s.used + 15) & !15;
        if off + 16 <= s.size {
            let rx_cand = s.rx_base + off;
            if rel32_fits(src, rx_cand) {
                chosen_idx = Some((idx, off));
                break;
            }
        }
    }
    let (idx, off) = match chosen_idx {
        Some(v) => v,
        None => {
            let slab = alloc_wx_slab_near(Some(src))?;
            slabs.push(slab);
            (slabs.len() - 1, 0)
        }
    };

    let s = &mut slabs[idx];
    let rx_addr = s.rx_base + off;
    let rw_addr = s.rw_base + off;
    let d = (dst as u64).to_le_bytes();
    let stub: [u8; 16] = [
        0xFF, 0x25, 0x00, 0x00, 0x00, 0x00,
        d[0], d[1], d[2], d[3], d[4], d[5], d[6], d[7],
        0xCC, 0xCC,
    ];
    ptr::copy_nonoverlapping(stub.as_ptr(), rw_addr as *mut u8, stub.len());
    fence(Ordering::Release);
    FlushInstructionCache(GetCurrentProcess(), rx_addr as *const u8, stub.len());
    s.used = off + 16;
    Some(rx_addr)
}

#[inline(always)]
unsafe fn write_code_bytes(src: usize, bytes: &[u8]) -> bool {
    let off = src & 7;
    if off + bytes.len() <= 8 {
        let cell = (src - off) as *mut u64;
        let atom = AtomicU64::from_ptr(cell);
        let mut word = atom.load(Ordering::Acquire).to_le_bytes();
        word[off..off + bytes.len()].copy_from_slice(bytes);
        atom.store(u64::from_le_bytes(word), Ordering::Release);
        true
    } else {
        ptr::copy_nonoverlapping(bytes.as_ptr(), src as *mut u8, bytes.len());
        false
    }
}

unsafe fn protect_and_write(
    src: usize,
    span: usize,
    write_fn: impl FnOnce() -> bool,
) -> Result<bool, i32> {
    if span == 0 {
        return Ok(false);
    }
    let first_page = src & !(PAGE_SIZE - 1);
    let last_page = (src + span - 1) & !(PAGE_SIZE - 1);
    let mut protected: [(usize, u32); 4] = [(0, 0); 4];
    let mut count = 0usize;

    let mut pg = first_page;
    while pg <= last_page {
        let mut old_prot = 0u32;
        if VirtualProtect(pg as *mut u8, PAGE_SIZE, PAGE_EXECUTE_READWRITE, &mut old_prot) == 0 {
            let e = GetLastError() as i32;
            for i in (0..count).rev() {
                let mut tmp = 0u32;
                VirtualProtect(protected[i].0 as *mut u8, PAGE_SIZE, protected[i].1, &mut tmp);
            }
            return Err(if e > 0 { e } else { -3 });
        }
        protected[count] = (pg, old_prot);
        count += 1;
        pg += PAGE_SIZE;
    }

    let atomic = write_fn();

    for i in (0..count).rev() {
        let mut tmp = 0u32;
        VirtualProtect(protected[i].0 as *mut u8, PAGE_SIZE, protected[i].1, &mut tmp);
    }
    FlushInstructionCache(GetCurrentProcess(), src as *const u8, span);
    Ok(atomic)
}

#[no_mangle]
pub extern "C" fn ul_abi_version() -> u32 {
    2
}

/// Allocates a 4096-byte permanent `PAGE_EXECUTE_READ` slice from a Dual-Mapped W^X slab.
/// Writes to this page go through `ul_write_swap_trampoline` via the paired `PAGE_READWRITE` view.
#[no_mangle]
pub unsafe extern "C" fn ul_alloc_tramp_page() -> usize {
    let Ok(mut slabs) = SLABS.lock() else {
        return 0;
    };
    for s in slabs.iter_mut() {
        let off = (s.used + PAGE_SIZE - 1) & !(PAGE_SIZE - 1);
        if off + PAGE_SIZE <= s.size {
            s.used = off + PAGE_SIZE;
            return s.rx_base + off;
        }
    }
    let Some(mut slab) = alloc_wx_slab_near(None) else {
        return 0;
    };
    let rx = slab.rx_base;
    slab.used = PAGE_SIZE;
    slabs.push(slab);
    rx
}

/// Writes Win64 ABI-swap trampoline: `xchg rcx, rdx; jmp [rip+0] <dst>` (17 bytes) into executable `slot`.
/// If `slot` belongs to a Dual-Mapped W^X slab, writes through its `RW` view and flushes the `RX` view.
#[no_mangle]
pub unsafe extern "C" fn ul_write_swap_trampoline(slot: usize, dst: usize) -> i32 {
    if slot == 0 || dst == 0 {
        return -1;
    }
    let mut code = [0u8; 17];
    code[0] = 0x48;
    code[1] = 0x87;
    code[2] = 0xCA;
    code[3] = 0xFF;
    code[4] = 0x25;
    code[9..17].copy_from_slice(&(dst as u64).to_le_bytes());

    if let Ok(slabs) = SLABS.lock() {
        for s in slabs.iter() {
            if slot >= s.rx_base && slot.saturating_add(code.len()) <= s.rx_base + s.size {
                let rw_slot = s.rw_base + (slot - s.rx_base);
                ptr::copy_nonoverlapping(code.as_ptr(), rw_slot as *mut u8, code.len());
                fence(Ordering::Release);
                FlushInstructionCache(GetCurrentProcess(), slot as *const u8, code.len());
                return 0;
            }
        }
    }

    if !is_range_writable(slot, code.len()) {
        return -1;
    }
    ptr::copy_nonoverlapping(code.as_ptr(), slot as *mut u8, code.len());
    FlushInstructionCache(GetCurrentProcess(), slot as *const u8, code.len());
    0
}

/// Redirects x64 JITted function at `src` to `dst`.
/// - Uses 5-byte `E9 rel32` when within +-2 GB, or allocates a 16-byte relay stub in a +-1.8 GB W^X slab.
/// - Validates `[src, src + span)` readability via `VirtualQuery` BEFORE reading prologue bytes.
/// - Copies only `jmp_len` bytes when `prev_written == 0` (never over-reads 14 bytes on tiny methods).
/// - Handles cross-page `VirtualProtect` separately per page, restoring each page's own `old_prot`.
#[no_mangle]
pub unsafe extern "C" fn ul_detour_redirect(
    src: usize,
    dst: usize,
    orig_buf: *mut u8,
    prev_written: i32,
    out_written: *mut i32,
    out_atomic: *mut i32,
) -> i32 {
    if src == 0 || dst == 0 || orig_buf.is_null() || out_written.is_null() {
        return -1;
    }
    if prev_written < 0 || prev_written > 14 {
        return -2;
    }

    let mut jmp = [0u8; 14];
    let jmp_len: usize;
    if rel32_fits(src, dst) {
        let rel = (dst as i64).wrapping_sub((src as i64).wrapping_add(5)) as i32;
        jmp[0] = 0xE9;
        jmp[1..5].copy_from_slice(&rel.to_le_bytes());
        jmp_len = 5;
    } else if let Some(relay_rx) = alloc_relay_stub(src, dst) {
        let rel = (relay_rx as i64).wrapping_sub((src as i64).wrapping_add(5)) as i32;
        jmp[0] = 0xE9;
        jmp[1..5].copy_from_slice(&rel.to_le_bytes());
        jmp_len = 5;
    } else {
        jmp[0] = 0xFF;
        jmp[1] = 0x25;
        jmp[6..14].copy_from_slice(&(dst as u64).to_le_bytes());
        jmp_len = 14;
    }

    let prev = prev_written as usize;
    let span = jmp_len.max(prev);
    if !is_range_readable(src, span) {
        return -4;
    }

    let orig = slice::from_raw_parts_mut(orig_buf, 14);
    if prev == 0 {
        ptr::copy_nonoverlapping(src as *const u8, orig.as_mut_ptr(), jmp_len);
    } else if jmp_len > prev {
        ptr::copy_nonoverlapping((src + prev) as *const u8, orig[prev..].as_mut_ptr(), jmp_len - prev);
    }

    let atomic = match protect_and_write(src, span, || {
        let a = write_code_bytes(src, &jmp[..jmp_len]);
        if prev > jmp_len {
            ptr::copy_nonoverlapping(
                orig[jmp_len..prev].as_ptr(),
                (src + jmp_len) as *mut u8,
                prev - jmp_len,
            );
        }
        a
    }) {
        Ok(a) => a,
        Err(rc) => return rc,
    };

    *out_written = jmp_len as i32;
    if !out_atomic.is_null() {
        *out_atomic = if atomic { 1 } else { 0 };
    }
    0
}

#[no_mangle]
pub unsafe extern "C" fn ul_detour_restore(
    src: usize,
    orig_buf: *const u8,
    written: i32,
) -> i32 {
    if src == 0 || orig_buf.is_null() || written <= 0 || written > 14 {
        return -1;
    }
    let len = written as usize;
    if !is_range_readable(src, len) {
        return -4;
    }
    let orig = slice::from_raw_parts(orig_buf, len);
    match protect_and_write(src, len, || {
        write_code_bytes(src, orig);
        true
    }) {
        Ok(_) => 0,
        Err(rc) => rc,
    }
}

/// Sets METHOD_IMPL_ATTRIBUTE_NOINLINING (0x0008) in `_MonoMethod.iflags` (byte offset +2).
#[no_mangle]
pub unsafe extern "C" fn ul_mono_set_noinline(mono_method: usize) -> i32 {
    if mono_method == 0 {
        return -1;
    }
    let addr = mono_method + 2;
    if (addr & 1) != 0 || !is_range_writable(addr, 2) {
        return -1;
    }
    let atom = AtomicU16::from_ptr(addr as *mut u16);
    atom.fetch_or(METHOD_IMPL_NOINLINING, Ordering::AcqRel);
    0
}

/// Sets `skip_visibility` (bit 13) in `_MonoMethod` bitfield word at `offset`.
#[no_mangle]
pub unsafe extern "C" fn ul_mono_set_skip_vis(mono_method: usize, offset: i32) -> i32 {
    if mono_method == 0 || offset <= 0 || offset > 256 {
        return -1;
    }
    let addr = mono_method + offset as usize;
    if (addr & 3) != 0 || !is_range_writable(addr, 4) {
        return -1;
    }
    let atom = AtomicU32::from_ptr(addr as *mut u32);
    atom.fetch_or(MONO_SKIP_VISIBILITY_BIT, Ordering::AcqRel);
    0
}

/// Reads `(word & mask) != 0` from `_MonoMethod` bitfield word at `offset`.
#[no_mangle]
pub unsafe extern "C" fn ul_mono_read_bit(mono_method: usize, offset: i32, mask: u32) -> i32 {
    if mono_method == 0 || offset <= 0 || offset > 256 {
        return 0;
    }
    let addr = mono_method + offset as usize;
    if (addr & 3) != 0 || !is_range_readable(addr, 4) {
        return 0;
    }
    let atom = AtomicU32::from_ptr(addr as *mut u32);
    if (atom.load(Ordering::Acquire) & mask) != 0 {
        1
    } else {
        0
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[link(name = "kernel32")]
    extern "system" {
        fn VirtualAlloc(addr: *mut u8, size: usize, alloc_type: u32, protect: u32) -> *mut u8;
        fn VirtualFree(addr: *mut u8, size: usize, free_type: u32) -> i32;
    }

    const MEM_RESERVE: u32 = 0x2000;
    const MEM_RELEASE: u32 = 0x8000;

    #[test]
    fn dual_mapped_wx_slab_has_rx_and_rw_views_and_never_rwx() {
        let page = unsafe { ul_alloc_tramp_page() };
        assert_ne!(page, 0);
        let mbi_rx = unsafe { query_mbi(page) }.expect("VirtualQuery rx");
        assert_eq!(mbi_rx.state, MEM_COMMIT);
        assert_eq!(mbi_rx.protect & 0xFF, PAGE_EXECUTE_READ);

        let slabs = SLABS.lock().unwrap();
        let slab = slabs
            .iter()
            .find(|s| page >= s.rx_base && page < s.rx_base + s.size)
            .expect("slab recorded");
        let mbi_rw = unsafe { query_mbi(slab.rw_base) }.expect("VirtualQuery rw");
        assert_eq!(mbi_rw.state, MEM_COMMIT);
        assert_eq!(mbi_rw.protect & 0xFF, PAGE_READWRITE);
        drop(slabs);

        let dst = page + 128;
        assert_eq!(unsafe { ul_write_swap_trampoline(page, dst) }, 0);
        unsafe {
            let tr = slice::from_raw_parts(page as *const u8, 17);
            assert_eq!(&tr[0..5], &[0x48, 0x87, 0xCA, 0xFF, 0x25]);
            assert_eq!(u64::from_le_bytes(tr[9..17].try_into().unwrap()), dst as u64);
        }
    }

    #[test]
    fn far_redirect_uses_wx_relay_5b_atomic_and_cross_page_preserves_prot() {
        unsafe {
            // Allocate 2 contiguous pages with distinct protections: Page 1 = RX, Page 2 = RW
            let base = VirtualAlloc(ptr::null_mut(), PAGE_SIZE * 2, MEM_COMMIT | MEM_RESERVE, PAGE_READWRITE);
            assert!(!base.is_null());
            let p1 = base as usize;
            let p2 = p1 + PAGE_SIZE;
            // Place a 5-byte stub straddling the page boundary (last 2 bytes of P1, first 3 bytes of P2)
            let src = p2 - 2; // (src & 7) == 6 -> (src & 7) + 5 == 11 > 8 -> unaligned, out_atomic = 0
            let orig_pat: [u8; 5] = [0x48, 0x83, 0xEC, 0x28, 0xC3];
            ptr::copy_nonoverlapping(orig_pat.as_ptr(), src as *mut u8, 5);
            let mut old1 = 0u32;
            assert_ne!(VirtualProtect(p1 as *mut u8, PAGE_SIZE, PAGE_EXECUTE_READ, &mut old1), 0);

            let dst_far = p1.wrapping_add(0x2_0000_0000usize);
            let mut saved = [0u8; 14];
            let mut written = 0i32;
            let mut atomic = -1i32;
            let rc = ul_detour_redirect(src, dst_far, saved.as_mut_ptr(), 0, &mut written, &mut atomic);
            assert_eq!(rc, 0);
            assert_eq!(written, 5, "far target should use 5-byte E9 via W^X relay");
            assert_eq!(atomic, 0, "cross-8B straddle must report out_atomic=0");
            assert_eq!(&saved[..5], &orig_pat);
            assert_eq!(*(src as *const u8), 0xE9);

            // Verify each page kept its distinct protection!
            assert_eq!(query_mbi(p1).unwrap().protect & 0xFF, PAGE_EXECUTE_READ);
            assert_eq!(query_mbi(p2).unwrap().protect & 0xFF, PAGE_READWRITE);

            assert_eq!(ul_detour_restore(src, saved.as_ptr(), written), 0);
            assert_eq!(slice::from_raw_parts(src as *const u8, 5), &orig_pat);
            assert_eq!(query_mbi(p1).unwrap().protect & 0xFF, PAGE_EXECUTE_READ);
            assert_eq!(query_mbi(p2).unwrap().protect & 0xFF, PAGE_READWRITE);

            VirtualFree(base, 0, MEM_RELEASE);
        }
    }

    #[test]
    fn tiny_method_before_noaccess_page_does_not_overread_and_oob_fails_cleanly() {
        unsafe {
            let base = VirtualAlloc(ptr::null_mut(), PAGE_SIZE * 2, MEM_COMMIT | MEM_RESERVE, PAGE_READWRITE);
            assert!(!base.is_null());
            let p1 = base as usize;
            let p2 = p1 + PAGE_SIZE;
            let mut old2 = 0u32;
            assert_ne!(VirtualProtect(p2 as *mut u8, PAGE_SIZE, PAGE_NOACCESS, &mut old2), 0);

            // 8-byte aligned tiny 5-byte method right before PAGE_NOACCESS boundary (at p2 - 8, 5 bytes long)
            let src_ok = p2 - 8;
            let orig_pat: [u8; 5] = [0xB8, 0x2A, 0x00, 0x00, 0x00];
            ptr::copy_nonoverlapping(orig_pat.as_ptr(), src_ok as *mut u8, 5);
            let dst_far = p1.wrapping_add(0x3_0000_0000usize);
            let mut saved = [0u8; 14];
            let mut written = 0i32;
            let mut atomic = 0i32;
            // Must NOT over-read 14 bytes into p2 (PAGE_NOACCESS)!
            let rc = ul_detour_redirect(src_ok, dst_far, saved.as_mut_ptr(), 0, &mut written, &mut atomic);
            assert_eq!(rc, 0);
            assert_eq!(written, 5);
            assert_eq!(atomic, 1);

            // Method starting 3 bytes before PAGE_NOACCESS fails readability check cleanly with -4
            let src_oob = p2 - 3;
            let rc_oob = ul_detour_redirect(src_oob, dst_far, saved.as_mut_ptr(), 0, &mut written, &mut atomic);
            assert_eq!(rc_oob, -4);

            VirtualFree(base, 0, MEM_RELEASE);
        }
    }

    #[test]
    fn mono_bitfields_reject_unaligned_and_apply_atomically() {
        #[repr(C, align(8))]
        struct Aligned([u8; 64]);
        let mut fake = Aligned([0u8; 64]);
        let base = fake.0.as_mut_ptr() as usize;

        assert_eq!(unsafe { ul_mono_set_noinline(base + 1) }, -1);
        assert_eq!(unsafe { ul_mono_set_skip_vis(base, 33) }, -1);

        assert_eq!(unsafe { ul_mono_set_noinline(base) }, 0);
        assert_eq!(u16::from_le_bytes([fake.0[2], fake.0[3]]), METHOD_IMPL_NOINLINING);
        assert_eq!(unsafe { ul_mono_set_skip_vis(base, 32) }, 0);
        assert_eq!(unsafe { ul_mono_read_bit(base, 32, MONO_SKIP_VISIBILITY_BIT) }, 1);
    }
}
