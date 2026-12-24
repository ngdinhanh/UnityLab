// imagediff.mjs — so ảnh chụp với ảnh mẫu (golden), không cần gói npm: đọc / ghi PNG 8 bit bằng zlib của Node.
//   comparePng(actual, golden, { tolerance, threshold, diffOut }) -> { ok, same, ratio, diffPixels, total, box, diff?, error? }
//   tolerance: chênh lệch tối đa mỗi kênh (0..255) vẫn coi là giống (khử răng cưa, nén); threshold: tỉ lệ pixel lệch được phép.
//   Ảnh lệch (diffOut): ảnh thật làm mờ + pixel lệch tô đỏ, để AI / người nhìn thấy ngay chỗ khác.
import fs from 'node:fs';
import path from 'node:path';
import zlib from 'node:zlib';

const SIG = Buffer.from([137, 80, 78, 71, 13, 10, 26, 10]);

// -> { width, height, data: RGBA Uint8Array }. Hỗ trợ PNG 8 bit không xen kẽ: xám, xám + alpha, RGB, RGBA, bảng màu (Unity EncodeToPNG: RGBA / RGB)
export function readPng(file) {
  const buf = fs.readFileSync(file);
  if (buf.length < 8 || !buf.subarray(0, 8).equals(SIG)) throw new Error(`${file} is not a PNG`);
  let pos = 8, width = 0, height = 0, depth = 0, type = 0, interlace = 0, palette = null, trns = null, sawIhdr = false;
  const idat = [];
  while (pos < buf.length) {
    if (pos + 8 > buf.length) throw new Error(`${file}: truncated PNG chunk header`);
    const len = buf.readUInt32BE(pos);
    const kind = buf.toString('latin1', pos + 4, pos + 8);
    if (len > 0x7fffffff || pos + 12 + len > buf.length) {
      throw new Error(`${file}: invalid or truncated PNG chunk ${kind} (len=${len})`);
    }
    const body = buf.subarray(pos + 8, pos + 8 + len);
    if (kind === 'IHDR') {
      if (body.length < 13) throw new Error(`${file}: truncated PNG IHDR`);
      sawIhdr = true;
      width = body.readUInt32BE(0); height = body.readUInt32BE(4); depth = body[8]; type = body[9]; interlace = body[12];
    }
    else if (kind === 'PLTE') palette = body;
    else if (kind === 'tRNS') trns = body;
    else if (kind === 'IDAT') idat.push(body);
    else if (kind === 'IEND') break;
    pos += 12 + len;
  }
  if (!sawIhdr || width <= 0 || height <= 0 || width > 32768 || height > 32768) {
    throw new Error(`${file}: invalid PNG dimensions ${width}x${height}`);
  }
  if (depth !== 8 || interlace !== 0) throw new Error(`${file}: only 8-bit non-interlaced PNG is supported (this one is ${depth}-bit${interlace ? ', interlaced' : ''})`);
  const channels = { 0: 1, 2: 3, 3: 1, 4: 2, 6: 4 }[type];
  if (!channels) throw new Error(`${file}: PNG color type ${type} is not supported`);
  if (type === 3 && (!palette || palette.length < 3 || palette.length % 3 !== 0)) {
    throw new Error(`${file}: indexed PNG missing valid PLTE palette`);
  }
  if (!idat.length) throw new Error(`${file}: PNG missing IDAT data`);
  const stride = width * channels;
  const expectedRawBytes = (stride + 1) * height;
  const maxOutputLength = Math.min(256 * 1024 * 1024, Math.max(expectedRawBytes + 4096, 1024 * 1024));
  const raw = zlib.inflateSync(Buffer.concat(idat), { maxOutputLength });
  if (raw.length < expectedRawBytes) throw new Error(`${file}: truncated PNG image data`);
  const px = new Uint8Array(stride * height);
  let prev = new Uint8Array(stride);
  for (let y = 0, i = 0; y < height; y++) {
    const filter = raw[i++], line = px.subarray(y * stride, (y + 1) * stride);
    for (let x = 0; x < stride; x++, i++) {
      const v = raw[i], a = x >= channels ? line[x - channels] : 0, b = prev[x], c = x >= channels ? prev[x - channels] : 0;
      let p;
      switch (filter) {
        case 0: p = v; break;
        case 1: p = v + a; break;
        case 2: p = v + b; break;
        case 3: p = v + ((a + b) >> 1); break;
        case 4: { const e = a + b - c, pa = Math.abs(e - a), pb = Math.abs(e - b), pc = Math.abs(e - c); p = v + (pa <= pb && pa <= pc ? a : pb <= pc ? b : c); break; }
        default: throw new Error(`${file}: unknown PNG filter ${filter}`);
      }
      line[x] = p & 255;
    }
    prev = line;
  }
  const data = new Uint8Array(width * height * 4);
  for (let j = 0, k = 0; j < width * height; j++, k += 4) {
    const s = j * channels;
    if (type === 6) { data[k] = px[s]; data[k + 1] = px[s + 1]; data[k + 2] = px[s + 2]; data[k + 3] = px[s + 3]; }
    else if (type === 2) { data[k] = px[s]; data[k + 1] = px[s + 1]; data[k + 2] = px[s + 2]; data[k + 3] = 255; }
    else if (type === 0) { data[k] = data[k + 1] = data[k + 2] = px[s]; data[k + 3] = 255; }
    else if (type === 4) { data[k] = data[k + 1] = data[k + 2] = px[s]; data[k + 3] = px[s + 1]; }
    else {
      const e = px[s];
      if (e * 3 + 2 >= palette.length) throw new Error(`${file}: PNG palette index ${e} out of bounds`);
      data[k] = palette[e * 3]; data[k + 1] = palette[e * 3 + 1]; data[k + 2] = palette[e * 3 + 2]; data[k + 3] = trns && e < trns.length ? trns[e] : 255;
    }
  }
  return { width, height, data };
}

const CRC = (() => {
  const t = new Uint32Array(256);
  for (let n = 0; n < 256; n++) { let c = n; for (let k = 0; k < 8; k++) c = c & 1 ? 0xedb88320 ^ (c >>> 1) : c >>> 1; t[n] = c >>> 0; }
  return t;
})();
function crc32(buf) {
  if (typeof zlib.crc32 === 'function') return zlib.crc32(buf) >>> 0;
  let c = 0xffffffff;
  for (const b of buf) c = CRC[(c ^ b) & 255] ^ (c >>> 8);
  return (c ^ 0xffffffff) >>> 0;
}
function chunk(kind, body) {
  const head = Buffer.alloc(8);
  head.writeUInt32BE(body.length, 0);
  head.write(kind, 4, 'latin1');
  const crc = Buffer.alloc(4);
  crc.writeUInt32BE(crc32(Buffer.concat([head.subarray(4), body])), 0);
  return Buffer.concat([head, body, crc]);
}

// RGBA 8 bit -> file PNG (Sub filter type 1 for ~30-60% smaller files vs filter 0)
export function writePng(file, { width, height, data }) {
  const ihdr = Buffer.alloc(13);
  ihdr.writeUInt32BE(width, 0); ihdr.writeUInt32BE(height, 4); ihdr[8] = 8; ihdr[9] = 6;
  const stride = width * 4;
  const raw = Buffer.alloc((stride + 1) * height);
  for (let y = 0; y < height; y++) {
    const srcOff = y * stride;
    const dstOff = y * (stride + 1);
    raw[dstOff] = 1; // PNG Sub filter
    for (let x = 0; x < 4 && x < stride; x++) raw[dstOff + 1 + x] = data[srcOff + x];
    for (let x = 4; x < stride; x++) raw[dstOff + 1 + x] = (data[srcOff + x] - data[srcOff + x - 4]) & 255;
  }
  fs.mkdirSync(path.dirname(path.resolve(file)), { recursive: true });
  fs.writeFileSync(file, Buffer.concat([SIG, chunk('IHDR', ihdr), chunk('IDAT', zlib.deflateSync(raw)), chunk('IEND', Buffer.alloc(0))]));
}

export function comparePng(actualFile, goldenFile, { tolerance = 8, threshold = 0.002, diffOut } = {}) {
  const a = readPng(actualFile), g = readPng(goldenFile);
  if (a.width !== g.width || a.height !== g.height)
    return { ok: false, same: false, error: `size differs: screenshot ${a.width}x${a.height}, reference ${g.width}x${g.height} (shoot at the reference size, or update the reference)` };
  const total = a.width * a.height;
  let diffPixels = 0, x0 = Infinity, y0 = Infinity, x1 = -1, y1 = -1;
  const out = diffOut ? new Uint8Array(a.data.length) : null;
  for (let i = 0, k = 0; i < total; i++, k += 4) {
    const d = Math.max(Math.abs(a.data[k] - g.data[k]), Math.abs(a.data[k + 1] - g.data[k + 1]), Math.abs(a.data[k + 2] - g.data[k + 2]), Math.abs(a.data[k + 3] - g.data[k + 3]));
    const bad = d > tolerance;
    if (bad) {
      diffPixels++;
      const x = i % a.width, y = (i / a.width) | 0;
      if (x < x0) x0 = x; if (y < y0) y0 = y; if (x > x1) x1 = x; if (y > y1) y1 = y;
    }
    if (out) {
      if (bad) { out[k] = 255; out[k + 1] = 0; out[k + 2] = 0; out[k + 3] = 255; }
      else { const l = ((a.data[k] * 3 + a.data[k + 1] * 6 + a.data[k + 2]) / 10) * 0.35 + 140; out[k] = out[k + 1] = out[k + 2] = l; out[k + 3] = 255; }
    }
  }
  const ratio = diffPixels / total;
  const res = { ok: ratio <= threshold, same: diffPixels === 0, ratio, diffPixels, total, tolerance, threshold, width: a.width, height: a.height };
  // vùng lệch theo tọa độ ảnh (gốc trên trái)
  if (diffPixels) res.box = [x0, y0, x1, y1];
  if (out && diffPixels) { writePng(diffOut, { width: a.width, height: a.height, data: out }); res.diff = diffOut; }
  return res;
}

// Nội suy song tuyến RGBA (nhân trước alpha để biên trong suốt không lem màu đen)
function resizeRgba(src, dstW, dstH) {
  if (src.width === dstW && src.height === dstH) return src;
  const out = new Uint8Array(dstW * dstH * 4);
  const sw = src.width, sh = src.height, sd = src.data;
  const xScale = sw / dstW, yScale = sh / dstH;
  for (let y = 0; y < dstH; y++) {
    const sy = Math.min(sh - 1, Math.max(0, (y + 0.5) * yScale - 0.5));
    const y0 = Math.floor(sy), y1 = Math.min(sh - 1, y0 + 1), fy = sy - y0;
    for (let x = 0; x < dstW; x++) {
      const sx = Math.min(sw - 1, Math.max(0, (x + 0.5) * xScale - 0.5));
      const x0 = Math.floor(sx), x1 = Math.min(sw - 1, x0 + 1), fx = sx - x0;
      const w00 = (1 - fx) * (1 - fy), w10 = fx * (1 - fy), w01 = (1 - fx) * fy, w11 = fx * fy;
      const i00 = (y0 * sw + x0) * 4, i10 = (y0 * sw + x1) * 4, i01 = (y1 * sw + x0) * 4, i11 = (y1 * sw + x1) * 4;
      const a00 = sd[i00 + 3], a10 = sd[i10 + 3], a01 = sd[i01 + 3], a11 = sd[i11 + 3];
      const a = w00 * a00 + w10 * a10 + w01 * a01 + w11 * a11;
      const k = (y * dstW + x) * 4;
      if (a <= 0.5) {
        out[k] = out[k + 1] = out[k + 2] = out[k + 3] = 0;
      } else {
        out[k] = Math.min(255, Math.round((w00 * sd[i00] * a00 + w10 * sd[i10] * a10 + w01 * sd[i01] * a01 + w11 * sd[i11] * a11) / a));
        out[k + 1] = Math.min(255, Math.round((w00 * sd[i00 + 1] * a00 + w10 * sd[i10 + 1] * a10 + w01 * sd[i01 + 1] * a01 + w11 * sd[i11 + 1] * a11) / a));
        out[k + 2] = Math.min(255, Math.round((w00 * sd[i00 + 2] * a00 + w10 * sd[i10 + 2] * a10 + w01 * sd[i01 + 2] * a01 + w11 * sd[i11 + 2] * a11) / a));
        out[k + 3] = Math.min(255, Math.round(a));
      }
    }
  }
  return { width: dstW, height: dstH, data: out };
}

// Phát hiện ảnh tham chiếu có mảng trong suốt lớn / trống bất thường (hay gặp khi xuất PSD đang tắt mắt layer)
function inspectRefAnomalies(ref) {
  const warnings = [];
  const total = ref.width * ref.height;
  if (total <= 0) return warnings;
  const d = ref.data;
  let trans = 0, sameFirst = 0;
  const quadTrans = [0, 0, 0, 0], quadTotal = [0, 0, 0, 0];
  const mx = ref.width >> 1, my = ref.height >> 1;
  const r0 = d[0], g0 = d[1], b0 = d[2], a0 = d[3];
  for (let y = 0, k = 0; y < ref.height; y++) {
    const qy = y < my ? 0 : 2;
    for (let x = 0; x < ref.width; x++, k += 4) {
      const q = qy + (x < mx ? 0 : 1);
      quadTotal[q]++;
      if (d[k + 3] < 16) { trans++; quadTrans[q]++; }
      if (Math.abs(d[k] - r0) <= 2 && Math.abs(d[k + 1] - g0) <= 2 && Math.abs(d[k + 2] - b0) <= 2 && Math.abs(d[k + 3] - a0) <= 2) sameFirst++;
    }
  }
  const transRatio = trans / total;
  let maxQuadRatio = 0;
  for (let q = 0; q < 4; q++) if (quadTotal[q] >= 16) maxQuadRatio = Math.max(maxQuadRatio, quadTrans[q] / quadTotal[q]);
  if (transRatio >= 0.05 || maxQuadRatio >= 0.75) {
    warnings.push(
      `reference image has ${(transRatio * 100).toFixed(1)}% transparent pixels (${trans}/${total}` +
      `${maxQuadRatio >= 0.75 ? `, up to ${(maxQuadRatio * 100).toFixed(0)}% in one quadrant` : ''}): check if PSD layers were hidden when exporting`
    );
  } else if (total >= 64 && a0 >= 16 && sameFirst / total >= 0.99) {
    warnings.push(`reference image is ${((sameFirst / total) * 100).toFixed(1)}% a single flat color: check if UI/foreground PSD layers were hidden`);
  }
  return warnings;
}

// So ảnh chụp với ảnh thiết kế bên ngoài (ref): tự quy về cùng cỡ (stretch | contain), không bao giờ ghi đè ref,
// tính vùng lệch lớn nhất (8-connected trên lưới ô 8x8), xuất cả .diff.png lẫn .overlay.png (chồng bán trong suốt 50%).
export function compareRefPng(actualFile, refFile, { region, fit = 'stretch', tolerance = 8, threshold = 0.002, diffOut, overlayOut } = {}) {
  if (!refFile || !fs.existsSync(refFile)) {
    return { ok: false, same: false, error: `reference image not found: ${refFile} (unlike golden, ref never creates or overwrites the reference image)` };
  }
  if (fit !== 'stretch' && fit !== 'contain') {
    return { ok: false, same: false, error: `invalid fit "${fit}" (expected "stretch" or "contain")` };
  }
  const a = readPng(actualFile), r0 = readPng(refFile);
  const warnings = inspectRefAnomalies(r0);

  let normRef;
  let contentRect = [0, 0, a.width, a.height];
  if (r0.width === a.width && r0.height === a.height) {
    normRef = r0;
  } else if (fit === 'stretch') {
    normRef = resizeRgba(r0, a.width, a.height);
  } else {
    const scale = Math.min(a.width / r0.width, a.height / r0.height);
    const rw = Math.max(1, Math.round(r0.width * scale));
    const rh = Math.max(1, Math.round(r0.height * scale));
    const ox = Math.floor((a.width - rw) / 2), oy = Math.floor((a.height - rh) / 2);
    const scaled = resizeRgba(r0, rw, rh);
    const canvas = new Uint8Array(a.width * a.height * 4);
    for (let y = 0; y < rh; y++) {
      const srcOff = y * rw * 4;
      const dstOff = ((oy + y) * a.width + ox) * 4;
      canvas.set(scaled.data.subarray(srcOff, srcOff + rw * 4), dstOff);
    }
    normRef = { width: a.width, height: a.height, data: canvas };
    contentRect = [ox, oy, rw, rh];
  }

  let [cx0, cy0, cw, ch] = contentRect;
  if (region !== undefined && region !== null) {
    if (!Array.isArray(region) || region.length !== 4 || !region.every((n) => Number.isFinite(Number(n)))) {
      return { ok: false, same: false, error: `region must be [x, y, w, h] in pixels (got ${JSON.stringify(region)})` };
    }
    const [rx, ry, rw, rh] = region.map((n) => Math.round(Number(n)));
    if (rw <= 0 || rh <= 0) return { ok: false, same: false, error: `region width and height must be > 0 (got [${rx}, ${ry}, ${rw}, ${rh}])` };
    const xStart = Math.max(0, rx), yStart = Math.max(0, ry);
    const xEnd = Math.min(a.width, rx + rw), yEnd = Math.min(a.height, ry + rh);
    if (xEnd <= xStart || yEnd <= yStart) {
      return { ok: false, same: false, error: `region [${rx}, ${ry}, ${rw}, ${rh}] is outside screenshot (${a.width}x${a.height})` };
    }
    const [crx, cry, crw, crh] = contentRect;
    const ix0 = Math.max(xStart, crx), iy0 = Math.max(yStart, cry);
    const ix1 = Math.min(xEnd, crx + crw), iy1 = Math.min(yEnd, cry + crh);
    if (ix1 <= ix0 || iy1 <= iy0) {
      return { ok: false, same: false, error: `region [${rx}, ${ry}, ${rw}, ${rh}] is outside contained reference bounds [${crx}, ${cry}, ${crw}, ${crh}]` };
    }
    cx0 = ix0; cy0 = iy0; cw = ix1 - ix0; ch = iy1 - iy0;
    // Kiểm thêm độ trong suốt ngay trong vùng so sánh nếu chưa có cảnh báo toàn ảnh
    if (!warnings.length) {
      let regTrans = 0;
      for (let y = cy0; y < cy0 + ch; y++) {
        for (let x = cx0; x < cx0 + cw; x++) {
          if (normRef.data[(y * a.width + x) * 4 + 3] < 16) regTrans++;
        }
      }
      const regRatio = regTrans / (cw * ch);
      if (regRatio >= 0.05) {
        warnings.push(`reference region [${cx0}, ${cy0}, ${cw}, ${ch}] has ${(regRatio * 100).toFixed(1)}% transparent pixels: check if PSD layers were hidden`);
      }
    }
  }

  const total = cw * ch;
  let diffPixels = 0, bx0 = Infinity, by0 = Infinity, bx1 = -1, by1 = -1;
  const diffBuf = diffOut ? new Uint8Array(a.width * a.height * 4) : null;
  const overBuf = overlayOut ? new Uint8Array(a.width * a.height * 4) : null;

  const CELL = 8;
  const gw = Math.ceil(a.width / CELL), gh = Math.ceil(a.height / CELL);
  const cellCount = new Int32Array(gw * gh);
  const cellMinX = new Int32Array(gw * gh).fill(1e9);
  const cellMinY = new Int32Array(gw * gh).fill(1e9);
  const cellMaxX = new Int32Array(gw * gh).fill(-1);
  const cellMaxY = new Int32Array(gw * gh).fill(-1);

  const ad = a.data, gd = normRef.data;
  for (let y = 0; y < a.height; y++) {
    const inY = y >= cy0 && y < cy0 + ch;
    for (let x = 0; x < a.width; x++) {
      const k = (y * a.width + x) * 4;
      const inRect = inY && x >= cx0 && x < cx0 + cw;
      let bad = false;
      if (inRect) {
        const d = Math.max(Math.abs(ad[k] - gd[k]), Math.abs(ad[k + 1] - gd[k + 1]), Math.abs(ad[k + 2] - gd[k + 2]), Math.abs(ad[k + 3] - gd[k + 3]));
        bad = d > tolerance;
        if (bad) {
          diffPixels++;
          if (x < bx0) bx0 = x; if (y < by0) by0 = y; if (x > bx1) bx1 = x; if (y > by1) by1 = y;
          const ci = ((y / CELL) | 0) * gw + ((x / CELL) | 0);
          cellCount[ci]++;
          if (x < cellMinX[ci]) cellMinX[ci] = x;
          if (y < cellMinY[ci]) cellMinY[ci] = y;
          if (x > cellMaxX[ci]) cellMaxX[ci] = x;
          if (y > cellMaxY[ci]) cellMaxY[ci] = y;
        }
      }
      if (diffBuf) {
        if (bad) {
          diffBuf[k] = 255; diffBuf[k + 1] = 0; diffBuf[k + 2] = 0; diffBuf[k + 3] = 255;
        } else {
          const dim = inRect ? 0.35 : 0.18;
          const base = inRect ? 140 : 95;
          const l = Math.round(((ad[k] * 3 + ad[k + 1] * 6 + ad[k + 2]) / 10) * dim + base);
          diffBuf[k] = diffBuf[k + 1] = diffBuf[k + 2] = l; diffBuf[k + 3] = 255;
        }
      }
      if (overBuf) {
        // Chồng bán trong suốt 50% giữa ảnh chụp thực tế và ảnh tham chiếu
        const wRef = 0.5 * (gd[k + 3] / 255);
        const wAct = 1 - wRef;
        overBuf[k] = Math.round(ad[k] * wAct + gd[k] * wRef);
        overBuf[k + 1] = Math.round(ad[k + 1] * wAct + gd[k + 1] * wRef);
        overBuf[k + 2] = Math.round(ad[k + 2] * wAct + gd[k + 2] * wRef);
        overBuf[k + 3] = 255;
      }
    }
  }

  let largestRegion = null;
  if (diffPixels > 0) {
    const seen = new Uint8Array(gw * gh);
    const queue = new Int32Array(gw * gh);
    let bestPx = 0, bestBox = null;
    for (let i = 0; i < gw * gh; i++) {
      if (cellCount[i] === 0 || seen[i]) continue;
      seen[i] = 1;
      let qh = 0, qt = 0;
      queue[qt++] = i;
      let pxSum = 0, x0 = 1e9, y0 = 1e9, x1 = -1, y1 = -1;
      while (qh < qt) {
        const cur = queue[qh++];
        pxSum += cellCount[cur];
        if (cellMinX[cur] < x0) x0 = cellMinX[cur];
        if (cellMinY[cur] < y0) y0 = cellMinY[cur];
        if (cellMaxX[cur] > x1) x1 = cellMaxX[cur];
        if (cellMaxY[cur] > y1) y1 = cellMaxY[cur];
        const cx = cur % gw, cy = (cur / gw) | 0;
        for (let dy = -1; dy <= 1; dy++) {
          const ny = cy + dy;
          if (ny < 0 || ny >= gh) continue;
          for (let dx = -1; dx <= 1; dx++) {
            const nx = cx + dx;
            if (nx < 0 || nx >= gw) continue;
            const ni = ny * gw + nx;
            if (!seen[ni] && cellCount[ni] > 0) { seen[ni] = 1; queue[qt++] = ni; }
          }
        }
      }
      if (pxSum > bestPx) { bestPx = pxSum; bestBox = [x0, y0, x1 - x0 + 1, y1 - y0 + 1]; }
    }
    if (bestBox) largestRegion = { box: bestBox, pixels: bestPx };
  }

  const ratio = total > 0 ? diffPixels / total : 0;
  const res = {
    ok: ratio <= threshold, same: diffPixels === 0, ratio, diffPixels, total, tolerance, threshold,
    width: a.width, height: a.height, refSize: [r0.width, r0.height], fit,
    ...(region ? { region: [cx0, cy0, cw, ch] } : {}),
    ...(diffPixels ? { box: [bx0, by0, bx1, by1], largestRegion } : {}),
    ...(warnings.length ? { warnings } : {}),
  };
  if (diffBuf) { writePng(diffOut, { width: a.width, height: a.height, data: diffBuf }); res.diff = diffOut; }
  if (overBuf) { writePng(overlayOut, { width: a.width, height: a.height, data: overBuf }); res.overlay = overlayOut; }
  return res;
}

export function diffSummary(r) {
  if (r.error) return r.error;
  const resized = r.refSize && (r.refSize[0] !== r.width || r.refSize[1] !== r.height)
    ? ` (ref ${r.refSize[0]}x${r.refSize[1]} -> ${r.width}x${r.height} ${r.fit || 'stretch'})`
    : '';
  const files = [r.diff ? `diff image: ${r.diff}` : '', r.overlay ? `overlay: ${r.overlay}` : ''].filter(Boolean).join(', ');
  const warnLines = (r.warnings || []).map((w) => `\n⚠ ${w}`).join('');
  if (r.same) {
    return `identical to the reference, pixel for pixel (${r.width}x${r.height})${resized}${files ? `, ${files}` : ''}${warnLines}`;
  }
  const pct = (r.ratio * 100).toFixed(r.ratio < 0.001 ? 3 : 2);
  const largest = r.largestRegion ? `, largest diff region [${r.largestRegion.box.join(', ')}] (${r.largestRegion.pixels} px)` : '';
  return `${r.ok ? 'within threshold' : 'DIFFERS'}: ${pct}% of pixels differ (${r.diffPixels}/${r.total}, threshold ${(r.threshold * 100).toFixed(2)}%, per channel > ${r.tolerance})${resized}` +
    (r.box ? `, region [${r.box.join(', ')}]` : '') + largest + (files ? `, ${files}` : '') + warnLines;
}

// ---------- Set-of-Mark (SoM) ảnh chú thích UI thuần Node (không phụ thuộc gói ngoài) ----------
// Font bitmap 5x7 cho nhãn #id và nhãn contact sheet (0-9, a-z, ký tự dấu cơ bản): vẽ sắc nét lên RGBA cho Vision LLM.
const FONT5X7 = {
  ' ': [0b00000, 0b00000, 0b00000, 0b00000, 0b00000, 0b00000, 0b00000],
  '#': [0b01010, 0b01010, 0b11111, 0b01010, 0b11111, 0b01010, 0b01010],
  '.': [0b00000, 0b00000, 0b00000, 0b00000, 0b00000, 0b01100, 0b01100],
  ':': [0b00000, 0b01100, 0b01100, 0b00000, 0b01100, 0b01100, 0b00000],
  '-': [0b00000, 0b00000, 0b00000, 0b11111, 0b00000, 0b00000, 0b00000],
  '_': [0b00000, 0b00000, 0b00000, 0b00000, 0b00000, 0b00000, 0b11111],
  '/': [0b00001, 0b00010, 0b00010, 0b00100, 0b01000, 0b01000, 0b10000],
  '+': [0b00000, 0b00100, 0b00100, 0b11111, 0b00100, 0b00100, 0b00000],
  '%': [0b11001, 0b11010, 0b00010, 0b00100, 0b01000, 0b01011, 0b10011],
  '(': [0b00010, 0b00100, 0b01000, 0b01000, 0b01000, 0b00100, 0b00010],
  ')': [0b01000, 0b00100, 0b00010, 0b00010, 0b00010, 0b00100, 0b01000],
  '!': [0b00100, 0b00100, 0b00100, 0b00100, 0b00100, 0b00000, 0b00100],
  '?': [0b01110, 0b10001, 0b00001, 0b00010, 0b00100, 0b00000, 0b00100],
  '0': [0b01110, 0b10001, 0b10011, 0b10101, 0b11001, 0b10001, 0b01110],
  '1': [0b00100, 0b01100, 0b00100, 0b00100, 0b00100, 0b00100, 0b01110],
  '2': [0b01110, 0b10001, 0b00001, 0b00110, 0b01000, 0b10000, 0b11111],
  '3': [0b11110, 0b00001, 0b00001, 0b01110, 0b00001, 0b00001, 0b11110],
  '4': [0b00010, 0b00110, 0b01010, 0b10010, 0b11111, 0b00010, 0b00010],
  '5': [0b11111, 0b10000, 0b11110, 0b00001, 0b00001, 0b10001, 0b01110],
  '6': [0b01110, 0b10000, 0b11110, 0b10001, 0b10001, 0b10001, 0b01110],
  '7': [0b11111, 0b00001, 0b00010, 0b00100, 0b01000, 0b01000, 0b01000],
  '8': [0b01110, 0b10001, 0b10001, 0b01110, 0b10001, 0b10001, 0b01110],
  '9': [0b01110, 0b10001, 0b10001, 0b01111, 0b00001, 0b00010, 0b01100],
  'a': [0b01110, 0b10001, 0b10001, 0b11111, 0b10001, 0b10001, 0b10001],
  'b': [0b11110, 0b10001, 0b10001, 0b11110, 0b10001, 0b10001, 0b11110],
  'c': [0b01110, 0b10001, 0b10000, 0b10000, 0b10000, 0b10001, 0b01110],
  'd': [0b11100, 0b10010, 0b10001, 0b10001, 0b10001, 0b10010, 0b11100],
  'e': [0b11111, 0b10000, 0b10000, 0b11110, 0b10000, 0b10000, 0b11111],
  'f': [0b11111, 0b10000, 0b10000, 0b11110, 0b10000, 0b10000, 0b10000],
  'g': [0b01110, 0b10001, 0b10000, 0b10111, 0b10001, 0b10001, 0b01111],
  'h': [0b10001, 0b10001, 0b10001, 0b11111, 0b10001, 0b10001, 0b10001],
  'i': [0b01110, 0b00100, 0b00100, 0b00100, 0b00100, 0b00100, 0b01110],
  'j': [0b00111, 0b00010, 0b00010, 0b00010, 0b00010, 0b10010, 0b01100],
  'k': [0b10001, 0b10010, 0b10100, 0b11000, 0b10100, 0b10010, 0b10001],
  'l': [0b10000, 0b10000, 0b10000, 0b10000, 0b10000, 0b10000, 0b11111],
  'm': [0b10001, 0b11011, 0b10101, 0b10101, 0b10001, 0b10001, 0b10001],
  'n': [0b10001, 0b11001, 0b10101, 0b10011, 0b10001, 0b10001, 0b10001],
  'o': [0b01110, 0b10001, 0b10001, 0b10001, 0b10001, 0b10001, 0b01110],
  'p': [0b11110, 0b10001, 0b10001, 0b11110, 0b10000, 0b10000, 0b10000],
  'q': [0b01110, 0b10001, 0b10001, 0b10001, 0b10101, 0b10010, 0b01101],
  'r': [0b11110, 0b10001, 0b10001, 0b11110, 0b10100, 0b10010, 0b10001],
  's': [0b01111, 0b10000, 0b10000, 0b01110, 0b00001, 0b00001, 0b11110],
  't': [0b11111, 0b00100, 0b00100, 0b00100, 0b00100, 0b00100, 0b00100],
  'u': [0b10001, 0b10001, 0b10001, 0b10001, 0b10001, 0b10001, 0b01110],
  'v': [0b10001, 0b10001, 0b10001, 0b10001, 0b10001, 0b01010, 0b00100],
  'w': [0b10001, 0b10001, 0b10001, 0b10101, 0b10101, 0b11011, 0b10001],
  'x': [0b10001, 0b10001, 0b01010, 0b00100, 0b01010, 0b10001, 0b10001],
  'y': [0b10001, 0b10001, 0b01010, 0b00100, 0b00100, 0b00100, 0b00100],
  'z': [0b11111, 0b00001, 0b00010, 0b00100, 0b01000, 0b10000, 0b11111],
};

function setPx(data, w, h, x, y, r, g, b, a = 255) {
  if (x < 0 || y < 0 || x >= w || y >= h) return;
  const k = (y * w + x) * 4;
  if (a >= 255) {
    data[k] = r; data[k + 1] = g; data[k + 2] = b; data[k + 3] = 255;
  } else {
    const inv = 255 - a;
    data[k] = (r * a + data[k] * inv) / 255 | 0;
    data[k + 1] = (g * a + data[k + 1] * inv) / 255 | 0;
    data[k + 2] = (b * a + data[k + 2] * inv) / 255 | 0;
    data[k + 3] = 255;
  }
}

function drawRect(data, w, h, x0, y0, rw, rh, col, thick = 2) {
  const [r, g, b, a] = col;
  const x1 = Math.min(w - 1, x0 + rw - 1), y1 = Math.min(h - 1, y0 + rh - 1);
  for (let t = 0; t < thick; t++) {
    for (let x = Math.max(0, x0); x <= x1; x++) {
      setPx(data, w, h, x, y0 + t, r, g, b, a);
      setPx(data, w, h, x, y1 - t, r, g, b, a);
    }
    for (let y = Math.max(0, y0); y <= y1; y++) {
      setPx(data, w, h, x0 + t, y, r, g, b, a);
      setPx(data, w, h, x1 - t, y, r, g, b, a);
    }
  }
}

function fillRect(data, w, h, x0, y0, rw, rh, col) {
  const [r, g, b, a] = col;
  const xEnd = Math.min(w, x0 + rw), yEnd = Math.min(h, y0 + rh);
  for (let y = Math.max(0, y0); y < yEnd; y++) {
    for (let x = Math.max(0, x0); x < xEnd; x++) setPx(data, w, h, x, y, r, g, b, a);
  }
}

function drawTag(data, w, h, x0, y0, text, bgCol, scale = 1) {
  const s = String(text || '').toLowerCase();
  const cw = 6 * scale, ch = 7 * scale;
  const padX = 2 * scale, padY = 2 * scale;
  const tw = s.length * cw - scale + padX * 2;
  const th = ch + padY * 2;
  const bx = Math.max(0, Math.min(w - tw, x0));
  const by = Math.max(0, Math.min(h - th, y0));
  fillRect(data, w, h, bx, by, tw, th, bgCol);
  for (let ci = 0; ci < s.length; ci++) {
    const glyph = FONT5X7[s[ci]];
    if (!glyph) continue;
    const gx = bx + padX + ci * cw;
    const gy = by + padY;
    for (let row = 0; row < 7; row++) {
      const bits = glyph[row];
      for (let col = 0; col < 5; col++) {
        if ((bits & (1 << (4 - col))) === 0) continue;
        for (let sy = 0; sy < scale; sy++) {
          for (let sx = 0; sx < scale; sx++) setPx(data, w, h, gx + col * scale + sx, gy + row * scale + sy, 255, 255, 255, 255);
        }
      }
    }
  }
}

// Chồng hộp màu + nhãn #id lên ảnh PNG theo danh sách items từ POST /ui (rect gốc dưới trái của Unity -> gốc trên trái PNG).
// Màu: xanh lá = bấm được, đỏ = bị che (covered), vàng = tắt tương tác / bị cắt, xanh lam = nhãn chữ.
export function annotatePng(srcFile, uiItems, outFile, { onlyInteractive = false, screen = null, maxLabels = 30 } = {}) {
  const img = readPng(srcFile);
  const { width, height, data } = img;
  let sx = 1, sy = 1;
  if (typeof screen === 'string' && /^\d+x\d+$/i.test(screen)) {
    const [sw, sh] = screen.split(/x/i).map(Number);
    if (sw > 0 && sh > 0) { sx = width / sw; sy = height / sh; }
  }
  const scale = width >= 900 ? 2 : 1;
  const limit = Math.max(1, Math.min(60, Number(maxLabels) || 30));
  const drawn = [];
  for (const it of uiItems || []) {
    if (!it || it.off || it.offscreen || it.hidden || !Array.isArray(it.rect) || it.rect.length !== 4) continue;
    const isText = it.role === 'text';
    if (onlyInteractive && isText) continue;
    const [rx, ry, rw, rh] = it.rect;
    if (rw <= 1 || rh <= 1) continue;
    const x0 = Math.round(rx * sx);
    const bw = Math.max(2, Math.round(rw * sx));
    const bh = Math.max(2, Math.round(rh * sy));
    const y0 = Math.round(height - (ry + rh) * sy);
    const col = it.covered ? [239, 68, 68, 240]
      : isText ? [56, 189, 248, 200]
      : it.interactable ? [34, 197, 94, 240]
      : [245, 158, 11, 235];
    drawRect(data, width, height, x0, y0, bw, bh, col, scale);
    const tag = '#' + it.id;
    drawTag(data, width, height, x0, y0 >= 12 * scale ? y0 - 11 * scale : y0 + 2, tag, [col[0], col[1], col[2], 230], scale);
    drawn.push({ id: it.id, role: it.role, text: it.text || '', path: it.path, covered: it.covered || null, interactable: !!it.interactable });
    if (drawn.length >= limit) break;
  }
  writePng(outFile, img);
  return { file: outFile, width, height, count: drawn.length, legend: drawn };
}

// Stitch multiple PNGs / RGBA images into a single labeled contact sheet PNG (for multi-frame filmstrips, multi-angle 3D shots, or responsive UI sweeps).
export function composeContactSheet(tiles, outFile, { cols = 0, tileW = 0, tileH = 0, pad = 6, bg = [24, 26, 32, 255] } = {}) {
  const loaded = [];
  for (const t of tiles || []) {
    if (!t) continue;
    let img = t.img;
    if (!img && t.file && fs.existsSync(t.file)) img = readPng(t.file);
    if (!img || !img.width || !img.height) continue;
    loaded.push({ img, label: t.label || '' });
  }
  if (!loaded.length) throw new Error('composeContactSheet requires at least one valid PNG tile');
  const n = loaded.length;
  const gridCols = cols > 0 ? Math.min(cols, n) : (n <= 2 ? n : n <= 4 ? 2 : 3);
  const gridRows = Math.ceil(n / gridCols);
  const first = loaded[0].img;
  const tw = tileW > 0 ? tileW : Math.min(first.width, 512);
  const th = tileH > 0 ? tileH : Math.max(32, Math.round(tw * (first.height / Math.max(1, first.width))));
  const outW = gridCols * tw + (gridCols + 1) * pad;
  const outH = gridRows * th + (gridRows + 1) * pad;
  const data = new Uint8Array(outW * outH * 4);
  for (let k = 0; k < data.length; k += 4) {
    data[k] = bg[0]; data[k + 1] = bg[1]; data[k + 2] = bg[2]; data[k + 3] = bg[3];
  }
  const scale = tw >= 420 ? 2 : 1;
  for (let i = 0; i < n; i++) {
    const col = i % gridCols;
    const row = Math.floor(i / gridCols);
    const ox = pad + col * (tw + pad);
    const oy = pad + row * (th + pad);
    const tileImg = loaded[i].img;
    const fitScale = Math.min(tw / Math.max(1, tileImg.width), th / Math.max(1, tileImg.height));
    const dw = Math.max(1, Math.min(tw, Math.round(tileImg.width * fitScale)));
    const dh = Math.max(1, Math.min(th, Math.round(tileImg.height * fitScale)));
    const dx = ox + Math.floor((tw - dw) / 2);
    const dy = oy + Math.floor((th - dh) / 2);
    const resized = resizeRgba(tileImg, dw, dh);
    for (let y = 0; y < dh; y++) {
      const srcRow = y * dw * 4;
      const dstRow = ((dy + y) * outW + dx) * 4;
      data.set(resized.data.subarray(srcRow, srcRow + dw * 4), dstRow);
    }
    drawRect(data, outW, outH, ox, oy, tw, th, [90, 96, 112, 220], 1);
    if (loaded[i].label) {
      drawTag(data, outW, outH, ox + 4, oy + 4, loaded[i].label, [18, 20, 26, 215], scale);
    }
  }
  writePng(outFile, { width: outW, height: outH, data });
  return { file: outFile, width: outW, height: outH, count: n, cols: gridCols, rows: gridRows };
}
