// Kiểm B4 trên Unity thật (project thử, Editor đã mở): lệnh mang cùng mã yêu cầu chỉ chạy một lần, kể cả gửi lại sau khi nạp lại domain;
// cùng mã khác nội dung -> 409. Chạy: node tools/tests/test-request-once.mjs --game <project thử>
import assert from 'node:assert/strict';
import { call, status, newRequestId, evaluate } from '../client.mjs';

const gi = process.argv.indexOf('--game');
const project = gi > 0 ? process.argv[gi + 1] : null;
if (!project) { console.log('usage: node tools/tests/test-request-once.mjs --game <test project>'); process.exit(2); }
const results = [];
async function runCase(name, fn) {
  try { const d = await fn(); results.push({ ok: true }); console.log(`  ✔ ${name}${d ? ' · ' + d : ''}`); }
  catch (e) { results.push({ ok: false }); console.log(`  ✘ ${name} · ${e.message}`); }
}
const sleep = (ms) => new Promise((r) => setTimeout(r, ms));
const ev = async (code) => {
  const r = await evaluate(project, code);
  if (r?.ok === false) throw new Error('eval failed: ' + JSON.stringify(r).slice(0, 300));
  return String(r.result);
};
const count = async (name) => Number(await ev(`return Object.FindObjectsByType<GameObject>(FindObjectsSortMode.None).Count(g => g.name == "${name}");`));
const ops = (name) => ({ save: false, ops: [{ op: 'create', path: name }] });

try {
  await ev('UnityEditor.SceneManagement.EditorSceneManager.NewScene(UnityEditor.SceneManagement.NewSceneSetup.EmptyScene); return 1;');

  await runCase('same request id sent twice runs once and returns the first result', async () => {
    const id = newRequestId();
    const a = await call(project, 'edit', { body: ops('B4Once'), requestId: id, timeoutMs: 30000 });
    const b = await call(project, 'edit', { body: ops('B4Once'), requestId: id, timeoutMs: 30000 });
    assert.equal(a.ok, true, JSON.stringify(a));
    assert.deepEqual(b, a, 'second reply differs from the first');
    assert.equal(await count('B4Once'), 1, 'the edit ran twice');
    const c = await call(project, 'edit', { body: ops('B4Once'), timeoutMs: 30000 });
    assert.equal(c.ok, true);
    assert.equal(await count('B4Once'), 2, 'a new request id must run again');
    return '1 object, then 2 with a new id';
  });

  await runCase('same request id with different content is refused (409)', async () => {
    const id = newRequestId();
    await call(project, 'edit', { body: ops('B4Conflict'), requestId: id, timeoutMs: 30000 });
    let err = null;
    try { await call(project, 'edit', { body: ops('B4Other'), requestId: id, timeoutMs: 30000 }); } catch (e) { err = e; }
    assert.ok(err && /already used for a different command/.test(err.message), 'expected a conflict, got ' + (err?.message || 'success'));
    assert.equal(await count('B4Other'), 0);
  });

  await runCase('a request that finished before a domain reload is not run again after the reload', async () => {
    const id = newRequestId();
    const a = await call(project, 'edit', { body: ops('B4Reload'), requestId: id, timeoutMs: 30000 });
    assert.equal(a.ok, true, JSON.stringify(a));
    const s0 = await status(project, 3000);
    await ev('UnityEditor.Compilation.CompilationPipeline.RequestScriptCompilation(UnityEditor.Compilation.RequestScriptCompilationOptions.CleanBuildCache); return 1;');
    let s = null;
    for (let i = 0; i < 300; i++) { await sleep(200); s = await status(project, 2000); if (s && s.domain !== s0.domain && !s.isCompiling) break; }
    assert.ok(s && s.domain !== s0.domain, 'Unity did not reload the domain');
    assert.equal(await count('B4Reload'), 1, 'object lost across the reload (test setup)');
    const b = await call(project, 'edit', { body: ops('B4Reload'), requestId: id, timeoutMs: 30000 });
    assert.deepEqual(b, a, 're-sent request did not return the stored result');
    assert.equal(await count('B4Reload'), 1, 'the edit ran again after the domain reload');
    return 'domain ' + s0.domain + ' -> ' + s.domain + ', 1 object';
  });
} finally {
  await ev('UnityEditor.SceneManagement.EditorSceneManager.NewScene(UnityEditor.SceneManagement.NewSceneSetup.EmptyScene); return 1;').catch(() => {});
}
const failed = results.filter((r) => !r.ok);
console.log(failed.length ? `✘ ${failed.length}/${results.length} request-once tests failed` : `✔ ${results.length}/${results.length} request-once tests passed`);
process.exitCode = failed.length ? 1 : 0;
