// Kiểm không cần Unity cho C6: gợi ý chỗ gần nhất khi "old" của bước replace không khớp, sha của file cho ifSha.
// Chạy: node tools/tests/test-replace-guard.mjs
import assert from 'node:assert/strict';
import crypto from 'node:crypto';
import { replaceMissHint, fileSha } from '../client.mjs';

const results = [];
function runCase(name, fn) {
  try { fn(); results.push({ ok: true }); console.log(`  ✔ ${name}`); }
  catch (e) { results.push({ ok: false }); console.log(`  ✘ ${name} · ${e.message}`); }
}

const src = [
  'using UnityEngine;',
  '',
  'public class Shop : MonoBehaviour',
  '{',
  '    public int price = 10;',
  '    public void Buy(int count)',
  '    {',
  '        if (count <= 0) return;',
  '        Debug.Log("bought " + count);',
  '    }',
  '}',
].join('\r\n');

runCase('block that differs only in indentation / line endings points at its line', () => {
  const h = replaceMissHint(src, 'public void Buy(int count)\n{\n  if (count <= 0) return;');
  assert.match(h ?? '', /line 6 if whitespace/, h);
});
runCase('single line with extra spaces inside', () => {
  const h = replaceMissHint(src, 'price  =  10;');
  assert.match(h ?? '', /line 5 if whitespace/, h);
});
runCase('typo in old reports the closest line', () => {
  const h = replaceMissHint(src, 'Debug.Log("bougth " + count);');
  assert.match(h ?? '', /closest line 9 \(\d+% similar/, h);
  assert.match(h, /Debug\.Log\("bought " \+ count\);/);
});
runCase('nothing similar: no hint', () => {
  assert.equal(replaceMissHint(src, 'NavMeshAgent.SetDestination(target)'), null);
});
runCase('fileSha is sha1 hex of the utf8 text', () => {
  assert.equal(fileSha('xin chào'), crypto.createHash('sha1').update(Buffer.from('xin chào', 'utf8')).digest('hex'));
});

const failed = results.filter((r) => !r.ok);
console.log(failed.length ? `✘ ${failed.length}/${results.length} replace-guard tests failed` : `✔ ${results.length}/${results.length} replace-guard tests passed`);
process.exitCode = failed.length ? 1 : 0;
