// Offline unit tests for tools/imagediff.mjs
// Run: node tools/tests/test-imagediff.mjs
import assert from 'node:assert/strict';
import fs from 'node:fs';
import os from 'node:os';
import path from 'node:path';
import zlib from 'node:zlib';
import { readPng, writePng, comparePng, compareRefPng, composeContactSheet } from '../imagediff.mjs';

const results = [];
function runCase(name, fn) {
  try {
    const detail = fn();
    results.push({ ok: true });
    console.log(`  ✔ ${name}${detail ? ' · ' + detail : ''}`);
  } catch (e) {
    results.push({ ok: false });
    console.log(`  ✘ ${name} · ${e.stack || e.message}`);
  }
}

function solidImg(width, height, rgba) {
  const data = new Uint8Array(width * height * 4);
  for (let i = 0; i < data.length; i += 4) {
    data[i] = rgba[0]; data[i + 1] = rgba[1]; data[i + 2] = rgba[2]; data[i + 3] = rgba[3];
  }
  return { width, height, data };
}

function makeRawChunk(kind, body) {
  const head = Buffer.alloc(8);
  head.writeUInt32BE(body.length, 0);
  head.write(kind, 4, 'latin1');
  const crc = Buffer.alloc(4);
  const crcVal = zlib.crc32 ? zlib.crc32(Buffer.concat([head.subarray(4), body])) >>> 0 : 0;
  crc.writeUInt32BE(crcVal, 0);
  return Buffer.concat([head, body, crc]);
}

const PNG_SIG = Buffer.from([137, 80, 78, 71, 13, 10, 26, 10]);

runCase('composeContactSheet preserves portrait 1080x1920 aspect ratio without horizontal squash', () => {
  const tmp = fs.mkdtempSync(path.join(os.tmpdir(), 'unitylab-img-'));
  try {
    const p1 = solidImg(1080, 1920, [20, 180, 90, 255]);
    const p2 = solidImg(1080, 1920, [40, 120, 220, 255]);
    const outPortrait = path.join(tmp, 'portrait-sheet.png');
    const r1 = composeContactSheet([
      { img: p1, label: 'p1' },
      { img: p2, label: 'p2' },
    ], outPortrait, { cols: 2, pad: 6 });
    const img1 = readPng(outPortrait);
    // 2 cols, each cell 512x910 -> height must be significantly taller than cell width (no 16:9 squash!)
    assert.ok(r1.height > 900, `expected portrait cell height > 900, got ${r1.width}x${r1.height}`);
    assert.equal(img1.width, r1.width);
    assert.equal(img1.height, r1.height);

    // Mixed tile in fixed 320x180 cell: portrait tile must be centered with letterbox padding (bg [24,26,32,255]), not stretched
    const landscape = solidImg(1920, 1080, [200, 60, 60, 255]);
    const portrait = solidImg(1080, 1920, [10, 220, 10, 255]);
    const outMixed = path.join(tmp, 'mixed-sheet.png');
    const bg = [24, 26, 32, 255];
    composeContactSheet([
      { img: landscape, label: 'land' },
      { img: portrait, label: 'port' },
    ], outMixed, { cols: 2, tileW: 320, tileH: 180, pad: 6, bg });
    const mixed = readPng(outMixed);
    // Cell 2 starts at ox = 6 + 320 + 6 = 332, oy = 6.
    // Portrait aspect 1080/1920 = 0.5625 inside 320x180 -> dw = 101, dh = 180 -> left letterbox ~109 px!
    const sampleLeftPadX = 332 + 20;
    const sampleCenterX = 332 + 160;
    const sampleY = 6 + 90;
    const kPad = (sampleY * mixed.width + sampleLeftPadX) * 4;
    const kCenter = (sampleY * mixed.width + sampleCenterX) * 4;
    assert.deepEqual([mixed.data[kPad], mixed.data[kPad + 1], mixed.data[kPad + 2]], [bg[0], bg[1], bg[2]], 'portrait tile left margin should keep letterbox bg');
    assert.ok(mixed.data[kCenter + 1] > 180 && mixed.data[kCenter] < 50, 'portrait tile center should contain portrait green pixel');
    return `portrait=${r1.width}x${r1.height}, letterboxed mixed verified`;
  } finally {
    fs.rmSync(tmp, { recursive: true, force: true });
  }
});

runCase('compareRefPng contain + region intersects coordinates and rejects out-of-bounds region', () => {
  const tmp = fs.mkdtempSync(path.join(os.tmpdir(), 'unitylab-img-reg-'));
  try {
    const actualFile = path.join(tmp, 'actual.png');
    const refFile = path.join(tmp, 'ref.png');
    // Actual: 100x100 black, but rows y=25..74 (contained 100x50 area) are blue [10, 20, 200, 255]
    const act = solidImg(100, 100, [0, 0, 0, 255]);
    for (let y = 25; y < 75; y++) {
      for (let x = 0; x < 100; x++) {
        const k = (y * 100 + x) * 4;
        act.data[k] = 10; act.data[k + 1] = 20; act.data[k + 2] = 200; act.data[k + 3] = 255;
      }
    }
    writePng(actualFile, act);
    // Ref: 100x50 solid blue [10, 20, 200, 255] -> contain maps to [0, 25, 100, 50]
    writePng(refFile, solidImg(100, 50, [10, 20, 200, 255]));

    // Region overlapping top letterbox + top 10px of content: [0, 0, 100, 35] -> clamped to [0, 25, 100, 10] -> identical!
    const rOk = compareRefPng(actualFile, refFile, { fit: 'contain', region: [0, 0, 100, 35] });
    assert.equal(rOk.ok, true, 'expected intersected region to pass: ' + JSON.stringify(rOk));
    assert.deepEqual(rOk.region, [0, 25, 100, 10]);
    assert.equal(rOk.same, true);

    // Region wholly inside letterbox [0, 0, 100, 20] -> outside contained reference bounds!
    const rOut = compareRefPng(actualFile, refFile, { fit: 'contain', region: [0, 0, 100, 20] });
    assert.equal(rOut.ok, false);
    assert.match(rOut.error, /outside contained reference bounds/i);
    return 'intersected [0,25,100,10] + rejected outside [0,0,100,20]';
  } finally {
    fs.rmSync(tmp, { recursive: true, force: true });
  }
});

runCase('rejects truncated PNG, out-of-bounds PLTE index, and inflateSync cap', () => {
  const tmp = fs.mkdtempSync(path.join(os.tmpdir(), 'unitylab-img-bad-'));
  try {
    // 1. Truncated chunk
    const good = path.join(tmp, 'good.png');
    writePng(good, solidImg(8, 8, [255, 0, 0, 255]));
    const goodBytes = fs.readFileSync(good);
    const trunc = path.join(tmp, 'trunc.png');
    fs.writeFileSync(trunc, goodBytes.subarray(0, 25));
    assert.throws(() => readPng(trunc), /truncated|invalid/i);

    // 2. Indexed PNG (color type 3) with palette index 5 when PLTE only has 2 entries (6 bytes)
    const ihdr = Buffer.alloc(13);
    ihdr.writeUInt32BE(2, 0); ihdr.writeUInt32BE(1, 4); ihdr[8] = 8; ihdr[9] = 3; // 2x1 8-bit indexed
    const plte = Buffer.from([255, 0, 0, 0, 255, 0]); // 2 palette entries (idx 0, 1)
    const raw = Buffer.from([0, 0, 5]); // filter=0, px0=0, px1=5 (out of bounds!)
    const idat = zlib.deflateSync(raw);
    const badPltePng = path.join(tmp, 'bad-plte.png');
    fs.writeFileSync(badPltePng, Buffer.concat([PNG_SIG, makeRawChunk('IHDR', ihdr), makeRawChunk('PLTE', plte), makeRawChunk('IDAT', idat), makeRawChunk('IEND', Buffer.alloc(0))]));
    assert.throws(() => readPng(badPltePng), /palette index 5 out of bounds/i);

    // 3. InflateSync maxOutputLength cap: 2x2 RGBA expects ~20 bytes, cap is max(expected+4096, 1MB) = 1MB; feed 2MB compressed zeros
    const ihdr2 = Buffer.alloc(13);
    ihdr2.writeUInt32BE(2, 0); ihdr2.writeUInt32BE(2, 4); ihdr2[8] = 8; ihdr2[9] = 6;
    const bombRaw = Buffer.alloc(2 * 1024 * 1024, 0);
    const bombIdat = zlib.deflateSync(bombRaw);
    const bombPng = path.join(tmp, 'bomb.png');
    fs.writeFileSync(bombPng, Buffer.concat([PNG_SIG, makeRawChunk('IHDR', ihdr2), makeRawChunk('IDAT', bombIdat), makeRawChunk('IEND', Buffer.alloc(0))]));
    assert.throws(() => readPng(bombPng), /Cannot create a Buffer larger than|maxOutputLength|buffer length/i);

    return 'truncated, OOB PLTE, and inflateSync cap rejected';
  } finally {
    fs.rmSync(tmp, { recursive: true, force: true });
  }
});

const failed = results.filter((r) => !r.ok).length;
console.log(failed ? `✘ ${failed}/${results.length} imagediff tests failed` : `✔ ${results.length}/${results.length} imagediff tests passed`);
process.exitCode = failed ? 1 : 0;
