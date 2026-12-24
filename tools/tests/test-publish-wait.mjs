// test-publish-wait.mjs — publish / sync chờ Editor của từng game (waitReady, tools/cli-app.mjs) báo đúng trạng thái, bằng bridge HTTP giả:
//   - đang Play: Unity hoãn biên dịch tới khi thoát Play -> trả ngay "deferred" (không phải lỗi, không quay về bản trước);
//   - đang biên dịch / nhập lâu hơn timeoutMs: chờ tiếp tới busyMs (game lớn nạp lại vài phút) rồi nhận bản mới;
//   - rảnh mà vẫn chạy bản cũ quá timeoutMs: timed out (kèm số giây);
//   - cổng đóng và không còn tiến trình Unity: báo Editor đã đóng.
import assert from 'node:assert/strict';
import { createFakeBridge } from './test-bg-compile.mjs';
import { waitReady } from '../cli-app.mjs';

const WANT = '0.9.99';
let passed = 0;
const t = async (name, fn) => {
  const fb = await createFakeBridge({ codeVersion: '0.9.8' });
  try {
    await fn(fb);
    passed++;
    console.log(`  ✔ ${name}`);
  } finally {
    await fb.close();
  }
};

await t('in Play: deferred right away, not a failure', async (fb) => {
  fb.state.isPlaying = true;
  const t0 = Date.now();
  const r = await waitReady(fb.projDir, { wantVersion: WANT, timeoutMs: 20000 });
  assert.equal(r.ok, false);
  assert.equal(r.deferred, true);
  assert.equal(r.unverified, true);
  assert.match(r.reason, /in Play mode: Unity compiles 0\.9\.99 when Play stops/);
  assert.ok(Date.now() - t0 < 5000, 'should not wait for the timeout');
});

await t('compiling longer than timeoutMs: keeps waiting (busyMs), then sees the new version', async (fb) => {
  fb.state.isCompiling = true;
  setTimeout(() => { fb.state.isCompiling = false; fb.state.codeVersion = WANT; }, 2500);
  const r = await waitReady(fb.projDir, { wantVersion: WANT, timeoutMs: 500, busyMs: 20000 });
  assert.equal(r.ok, true, JSON.stringify(r));
  assert.equal(r.status.codeVersion, WANT);
});

await t('idle on the old version past timeoutMs: timed out with the time', async (fb) => {
  const r = await waitReady(fb.projDir, { wantVersion: WANT, timeoutMs: 800, busyMs: 20000 });
  assert.equal(r.ok, false);
  assert.equal(r.unverified, true);
  assert.ok(!r.deferred);
  assert.match(r.reason, /^timed out after \d+ s \(waiting for the new version\)$/);
});

await t('busy past busyMs: timed out, says what Unity was doing', async (fb) => {
  fb.state.isUpdating = true;
  const r = await waitReady(fb.projDir, { wantVersion: WANT, timeoutMs: 300, busyMs: 1500 });
  assert.equal(r.ok, false);
  assert.match(r.reason, /timed out after \d+ s \(importing assets\)/);
});

await t('bridge errors in our assembly: real failure (publish rolls back)', async (fb) => {
  fb.state.hasCompileErrors = true;
  fb.state.compileErrors = ['UnityLab.Editor: Assets/UnityLab/Editor/X.cs(1,1): error CS1002: ; expected'];
  const r = await waitReady(fb.projDir, { wantVersion: WANT, timeoutMs: 5000 });
  assert.equal(r.ok, false);
  assert.ok(!r.unverified);
  assert.match(r.reason, /bridge failed to compile/);
});

console.log(`✔ ${passed}/5 publish wait cases`);
