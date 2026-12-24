// tar.mjs — minimal zero-dependency USTAR tar.gz reader/writer used by pack, release, and tests.
import zlib from 'node:zlib';

function tarHeader(name, size, type) {
  const h = Buffer.alloc(512);
  let prefix = '';
  if (Buffer.byteLength(name) > 100) {
    for (let i = name.lastIndexOf('/'); i > 0; i = name.lastIndexOf('/', i - 1)) {
      if (Buffer.byteLength(name.slice(i + 1)) <= 100 && Buffer.byteLength(name.slice(0, i)) <= 155) {
        prefix = name.slice(0, i);
        name = name.slice(i + 1);
        break;
      }
    }
    if (!prefix) throw new Error('tar entry name too long: ' + name);
  }
  const put = (s, at, len) => h.write(s, at, len, 'utf8');
  const oct = (n, len) => n.toString(8).padStart(len - 1, '0') + '\0';
  put(name, 0, 100);
  put(type === '5' ? '0000755\0' : '0000644\0', 100, 8);
  put('0000000\0', 108, 8);
  put('0000000\0', 116, 8);
  put(oct(size, 12), 124, 12);
  put(oct(Math.floor(Date.now() / 1000), 12), 136, 12);
  put('        ', 148, 8);
  put(type, 156, 1);
  put('ustar\0', 257, 6);
  put('00', 263, 2);
  put(prefix, 345, 155);
  let sum = 0;
  for (const b of h) sum += b;
  put(sum.toString(8).padStart(6, '0') + '\0 ', 148, 8);
  return h;
}

export function makeTarGz(entries) {
  const parts = [];
  for (const e of entries) {
    const data = e.dir ? Buffer.alloc(0) : e.data;
    parts.push(tarHeader(e.dir ? e.name.replace(/\/?$/, '/') : e.name, data.length, e.dir ? '5' : '0'));
    if (data.length) {
      parts.push(data);
      const pad = (512 - (data.length % 512)) % 512;
      if (pad) parts.push(Buffer.alloc(pad));
    }
  }
  parts.push(Buffer.alloc(1024));
  return zlib.gzipSync(Buffer.concat(parts), { level: 9 });
}

export function readTarGzEntries(gzBuf) {
  const raw = zlib.gunzipSync(gzBuf, { maxOutputLength: 512 * 1024 * 1024 });
  const out = [];
  let pos = 0;
  while (pos + 512 <= raw.length) {
    const hdr = raw.subarray(pos, pos + 512);
    pos += 512;
    let allZero = true;
    for (let i = 0; i < 512; i++) { if (hdr[i] !== 0) { allZero = false; break; } }
    if (allZero) break;
    const nul = (b) => { const idx = b.indexOf(0); return (idx >= 0 ? b.subarray(0, idx) : b).toString('utf8'); };
    const baseName = nul(hdr.subarray(0, 100));
    const prefix = nul(hdr.subarray(345, 500));
    const name = prefix ? `${prefix}/${baseName}` : baseName;
    if (!name) throw new Error('Malformed tar header: empty entry name');
    const sizeStr = nul(hdr.subarray(124, 136)).trim();
    if (sizeStr && !/^[0-7]+$/.test(sizeStr)) {
      throw new Error(`Malformed tar header: invalid octal size "${sizeStr}"`);
    }
    const size = sizeStr ? parseInt(sizeStr, 8) : 0;
    if (!Number.isSafeInteger(size) || size < 0 || pos + size > raw.length) {
      throw new Error(`Malformed tar entry size (${size}) for ${name}`);
    }
    const typeFlag = String.fromCharCode(hdr[156] || 48);
    const data = size > 0 ? Buffer.from(raw.subarray(pos, pos + size)) : Buffer.alloc(0);
    pos += Math.ceil(size / 512) * 512;
    out.push({ name, typeFlag, size, data });
  }
  return out;
}
