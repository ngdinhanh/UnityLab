// Chạy lại commit thật trên bản chép để thử. Bản chép phải đang khớp HEAD của repo game (file .cs / asmdef repo theo dõi); lịch sử git chỉ
// ĐỌC (git show / diff), file được ghi vào bản chép. Đi ngược từ HEAD theo first-parent: mỗi bước cả cây mã là một trạng thái có thật
// trong lịch sử. Với commit C: đưa các file C đổi về bản C^ -> biên dịch đủ (mốc) -> ghi bản C -> compile (vá nóng như agent) -> biên dịch
// đủ cùng mã nguồn để đối chiếu (vá nóng báo xong mà biên dịch đủ lỗi, hay ngược lại, là khác nhau = lỗi). Packages / ProjectSettings
// giữ như HEAD. Xong (hoặc lần sau nếu bị ngắt: nhật ký Library/UnityLab/replay-journal.json) thì trả mọi
// file đã đụng về bản HEAD, cả .meta.
import fs from 'node:fs';
import path from 'node:path';
import os from 'node:os';
import crypto from 'node:crypto';
import { execFileSync } from 'node:child_process';
import { compile, compileSummary } from './client.mjs';

const git = (repo, args) => execFileSync('git', ['-C', repo, ...args], { encoding: 'utf8', maxBuffer: 256 * 1024 * 1024 });
const showBuf = (repo, rev, p) => { try { return execFileSync('git', ['-C', repo, 'show', `${rev}:${p}`], { maxBuffer: 64 * 1024 * 1024, stdio: ['ignore', 'pipe', 'ignore'] }); } catch { return null; } };
const CODE = /\.(cs|asmdef|asmref|rsp|dll)$/; // .dll: plugin gỡ / thêm trong lịch sử (bản cũ cần nó mới biên dịch được)

function projectPrefix(repo) {
  if (fs.existsSync(path.join(repo, 'ProjectSettings'))) return '';
  for (const e of fs.readdirSync(repo, { withFileTypes: true }))
    if (e.isDirectory() && fs.existsSync(path.join(repo, e.name, 'ProjectSettings'))) return e.name + '/';
  throw new Error(`${repo}: no Unity project (ProjectSettings) found`);
}

// ghi các file (đường dẫn trong repo) về bản ở rev, kèm .meta; không có ở rev thì xóa
function setFiles(repo, project, pre, files, rev) {
  for (const p of files) {
    const local = path.join(project, p.slice(pre.length));
    for (const [rp, lp] of [[p, local], [p + '.meta', local + '.meta']]) {
      const b = showBuf(repo, rev, rp);
      if (b == null) fs.rmSync(lp, { force: true });
      else { fs.mkdirSync(path.dirname(lp), { recursive: true }); fs.writeFileSync(lp, b); }
    }
  }
}

// trả các file đã sao lưu (không theo dõi) về chỗ cũ
function putBack(project) {
  const dir = path.join(project, 'Library', 'UnityLab', 'replay-backup');
  if (!fs.existsSync(dir)) return;
  const walk = (d) => { for (const e of fs.readdirSync(d, { withFileTypes: true })) { const p = path.join(d, e.name); if (e.isDirectory()) walk(p); else { const dst = path.join(project, path.relative(dir, p)); fs.mkdirSync(path.dirname(dst), { recursive: true }); fs.copyFileSync(p, dst); } } };
  walk(dir);
  fs.rmSync(dir, { recursive: true, force: true });
}

// sha của blob git cho nội dung file (thử cả bản CRLF -> LF: bản chép lấy từ working tree có core.autocrlf)
const blobSha = (buf) => crypto.createHash('sha1').update(`blob ${buf.length}\0`).update(buf).digest('hex');

// Bản chép phải khớp HEAD của repo game ở mọi file mã (và .meta của chúng) dưới Assets/: replay ghi bản HEAD vào mọi file đã đụng khi xong,
// nên bản chép cũ hơn HEAD sẽ thành cây mã lẫn lộn, còn sửa dở chưa commit trong bản chép sẽ mất. -> danh sách file lệch (tối đa max)
export function copyMismatchesHead(project, repo, pre, head, { max = 10 } = {}) {
  const out = [];
  const ls = git(repo, ['ls-tree', '-r', head, '--', pre + 'Assets']);
  for (const line of ls.split('\n')) {
    const m = /^\d+ blob ([0-9a-f]{40})\t(.+)$/.exec(line);
    if (!m) continue;
    const [, sha, p] = m;
    const base = p.endsWith('.meta') ? p.slice(0, -5) : p;
    if (!CODE.test(base)) continue;
    const local = path.join(project, p.slice(pre.length));
    let buf;
    try { buf = fs.readFileSync(local); } catch { out.push(`${p} (missing in the copy)`); if (out.length >= max) break; continue; }
    if (blobSha(buf) === sha) continue;
    const lf = Buffer.from(buf.toString('latin1').replace(/\r\n/g, '\n'), 'latin1');
    if (blobSha(lf) === sha) continue;
    out.push(`${p} (differs from ${head.slice(0, 9)})`);
    if (out.length >= max) break;
  }
  return out;
}

function assertCopyMatchesHead(project, repo, pre, head, force, log) {
  const bad = copyMismatchesHead(project, repo, pre, head);
  if (!bad.length) return;
  const msg = `the test copy does not match HEAD of ${repo} (replay writes HEAD back into every file it touches, so a stale copy ends up mixed and local edits are lost):\n  ${bad.join('\n  ')}${bad.length >= 10 ? '\n  ...' : ''}\n` +
    'Refresh the copy from the game repo (or commit the edits), or pass --force to run anyway';
  if (!force) throw new Error(msg);
  log('  ! ' + msg.split('\n')[0] + ' (--force: running anyway)');
}

const alive = (pid) => { try { process.kill(pid, 0); return true; } catch (e) { return e.code === 'EPERM'; } };

export function restoreFromJournal(project, repo) {
  const j = path.join(project, 'Library', 'UnityLab', 'replay-journal.json');
  if (!fs.existsSync(j)) return 0;
  const { files, pre, pid, head } = JSON.parse(fs.readFileSync(j, 'utf8'));
  // một replay khác còn chạy trên project này: hai tiến trình cùng ghi file là hỏng cây mã
  if (pid && pid !== process.pid && alive(pid)) throw new Error(`another replay (PID ${pid}) is running on ${project}`);
  setFiles(repo, project, pre, files, head || 'HEAD');
  putBack(project);
  fs.rmSync(j, { force: true });
  return files.length;
}

export async function replay(project, repo, { n = 50, maxFiles = 25, force = false, log = () => {} } = {}) {
  const t0 = Date.now();
  const pre = projectPrefix(repo);
  const journal = path.join(project, 'Library', 'UnityLab', 'replay-journal.json');
  const restored = restoreFromJournal(project, repo);
  if (restored) log(`  restored ${restored} files left by an interrupted replay`);
  const touched = new Set();
  const backupDir = path.join(project, 'Library', 'UnityLab', 'replay-backup');
  const head = git(repo, ['rev-parse', 'HEAD']).trim(); // mốc cố định: repo game có commit mới giữa chừng thì vẫn trả về đúng bản lúc đầu
  assertCopyMatchesHead(project, repo, pre, head, force, log);
  const saveJournal = () => fs.writeFileSync(journal, JSON.stringify({ pid: process.pid, head, pre, files: [...touched] }));
  saveJournal(); // giữ chỗ ngay từ đầu (khóa)
  const commits = git(repo, ['log', '--first-parent', '--format=%H %s', '-n', '2000', head]).split('\n').filter(Boolean);
  const results = [];
  let failsInRow = 0; // bản trước commit không biên dịch được liên tiếp (lịch sử cần gói khác): quá 12 lần thì dừng
  const first = await compile(project, { hot: false, wait: true });
  if (!first.ok) throw new Error('the test copy does not compile before the replay: ' + compileSummary(first).join(' | '));
  try {
    for (const line of commits) {
      if (results.filter((x) => !x.skipped).length >= n) break;
      const [sha, ...rest] = line.split(' ');
      const subject = rest.join(' ').slice(0, 80);
      const all = git(repo, ['diff', '--name-only', `${sha}^1`, sha]).split('\n').filter(Boolean);
      // Packages / ProjectSettings không lùi theo (gói giữ như HEAD): bản cũ cần gói khác thì không biên dịch được -> bỏ qua commit đó
      const files = all.filter((p) => p.startsWith(pre + 'Assets/') && CODE.test(p));
      if (!files.length) continue;
      for (const p of files) {
        if (touched.has(p)) continue;
        touched.add(p);
        // file có trong bản chép mà repo ở mốc không có (không theo dõi): sao lưu, trả lại khi xong
        for (const rp of [p, p + '.meta']) {
          const local = path.join(project, rp.slice(pre.length));
          if (fs.existsSync(local) && showBuf(repo, head, rp) == null) {
            const b = path.join(backupDir, rp.slice(pre.length));
            fs.mkdirSync(path.dirname(b), { recursive: true });
            fs.copyFileSync(local, b);
          }
        }
      }
      saveJournal();
      const res = { sha: sha.slice(0, 9), subject, files: files.length };
      results.push(res);
      if (files.length > maxFiles) {
        // không chạy lại, chỉ lùi cây về trước commit
        setFiles(repo, project, pre, files, sha + '^1');
        res.skipped = `${files.length} code files (more than ${maxFiles}: a full compile anyway)`;
        log(`  - ${res.sha} ${subject}  skipped: ${res.skipped}`);
        continue;
      }
      setFiles(repo, project, pre, files, sha + '^1');
      const base = await compile(project, { hot: false, wait: true });
      if (!base.ok) {
        if (++failsInRow > 12) { log('  stop: 12 older versions in a row do not compile with the current packages'); results.pop(); break; }
        res.skipped = 'the version before the commit does not compile: ' + compileSummary(base).join(' | ').slice(0, 200) + ' ' + JSON.stringify({ ok: base.ok, compiled: base.compiled, error: base.error, note: base.note, skipped: base.skipped }).slice(0, 300);
        log(`  - ${res.sha} ${subject}  skipped: ${res.skipped}`);
        continue;
      }
      failsInRow = 0;
      setFiles(repo, project, pre, files, sha);
      const t1 = Date.now();
      const r = await compile(project, {});
      res.ms = Date.now() - t1;
      res.kind = r.ok && r.hot ? 'hot' : r.partial ? 'partial' : r.ok ? 'full' : 'errors';
      res.reason = r.hot ? '' : res.kind === 'partial' ? (r.partial.deferred || []).map((d) => d.what + ': ' + d.reason).join(' | ') : (r.hotNote || compileSummary(r).join(' | '));
      const full = await compile(project, { hot: false, wait: true });
      res.fullOk = !!full.ok;
      res.differs = !!r.ok !== !!full.ok;
      if (res.differs) res.reason += ` · FULL COMPILE ${full.ok ? 'OK' : 'FAILED: ' + compileSummary(full).join(' | ').slice(0, 300)}`;
      log(`  ${res.differs ? '✘' : res.kind === 'hot' ? '◆' : res.kind === 'partial' ? '◇' : '·'} ${res.sha} ${subject}  ${res.kind} ${res.ms} ms${res.reason ? '  ' + String(res.reason).slice(0, 220) : ''}`);
      setFiles(repo, project, pre, files, sha + '^1'); // tiếp tục lùi
    }
  } finally {
    setFiles(repo, project, pre, [...touched], head);
    putBack(project);
    fs.rmSync(journal, { force: true });
    const back = await compile(project, { hot: false, wait: true }).catch(() => ({ ok: false }));
    if (!back.ok) log('  ✘ the test copy does not compile after restoring HEAD');
  }
  return { results, ms: Date.now() - t0 };
}


// Chạy lại thay đổi của commit thật trên mã HEAD (khi lịch sử không lùi được: bản cũ cần gói / file sinh ra không còn). Với commit C (mới
// tới cũ): lấy patch của C cho các file mã, gỡ ngược nó khỏi bản chép (đang = HEAD) bằng `git apply -R` ở thư mục tạm -> biên dịch đủ (mốc)
// -> ghi lại bản HEAD (= "sửa đúng như commit C") -> compile (vá nóng như agent) -> biên dịch đủ để đối chiếu -> trả bản HEAD. Commit mà
// patch không gỡ ngược sạch được (file đã đổi nhiều sau đó) hay bản gỡ không biên dịch được thì bỏ qua.
export async function replayOntoHead(project, repo, { n = 50, maxFiles = 25, force = false, log = () => {} } = {}) {
  const t0 = Date.now();
  const pre = projectPrefix(repo);
  const journal = path.join(project, 'Library', 'UnityLab', 'replay-journal.json');
  const restored = restoreFromJournal(project, repo);
  if (restored) log(`  restored ${restored} files left by an interrupted replay`);
  const head = git(repo, ['rev-parse', 'HEAD']).trim();
  assertCopyMatchesHead(project, repo, pre, head, force, log);
  const tmp = fs.mkdtempSync(path.join(os.tmpdir(), 'unitylab-replay-'));
  const results = [];
  const first = await compile(project, { hot: false, wait: true });
  if (!first.ok) throw new Error('the test copy does not compile before the replay: ' + compileSummary(first).join(' | '));
  const commits = git(repo, ['log', '--no-merges', '--format=%H %s', '-n', '1500', head, '--', pre + 'Assets']).split('\n').filter(Boolean);
  try {
    for (const line of commits) {
      if (results.filter((x) => !x.skipped).length >= n) break;
      const [sha, ...rest] = line.split(' ');
      const subject = rest.join(' ').slice(0, 80);
      // file .cs commit sửa (M), thêm (A: gỡ ngược = xóa, làm lại = thêm file mới) hay xóa (D: gỡ ngược = có lại); đổi tên: bỏ
      let st;
      try {
        st = git(repo, ['diff', '--name-status', '--no-renames', `${sha}^1`, sha]).split('\n').filter(Boolean).map((l) => l.split('\t'))
          .filter(([, p]) => p && p.startsWith(pre + 'Assets/') && /\.cs$/.test(p));
      } catch { continue; } // commit gốc (không có commit cha)
      if (st.some(([k]) => !'MAD'.includes(k))) continue;
      const files = st.map(([, p]) => p);
      if (!files.length || files.length > maxFiles) continue;
      const local = files.map((p) => path.join(project, p.slice(pre.length)));
      // bản chép phải có file M / A (như HEAD) và không có file D
      if (st.some(([k], i) => (k === 'D') === fs.existsSync(local[i]))) continue;
      const res = { sha: sha.slice(0, 9), subject, files: files.length };
      // gỡ ngược patch của C ở thư mục tạm (bản chép giữ nguyên tới khi chắc gỡ được)
      fs.rmSync(path.join(tmp, 'w'), { recursive: true, force: true });
      fs.mkdirSync(path.join(tmp, 'w'), { recursive: true });
      for (let i = 0; i < files.length; i++) {
        if (!fs.existsSync(local[i])) continue;
        const dst = path.join(tmp, 'w', files[i]);
        fs.mkdirSync(path.dirname(dst), { recursive: true });
        fs.copyFileSync(local[i], dst);
      }
      const patch = execFileSync('git', ['-C', repo, 'diff', '--binary', `${sha}^1`, sha, '--', ...files], { maxBuffer: 64 * 1024 * 1024 });
      fs.writeFileSync(path.join(tmp, 'p.diff'), patch);
      try { execFileSync('git', ['apply', '-R', '--ignore-whitespace', path.join(tmp, 'p.diff')], { cwd: path.join(tmp, 'w'), stdio: 'pipe' }); }
      catch { continue; } // không gỡ ngược sạch: thay đổi sau đó đè lên
      // trạng thái HEAD của từng file + .meta (null: không có) để trả lại đúng, kể cả GUID
      const head2 = local.map((p) => (fs.existsSync(p) ? fs.readFileSync(p) : null));
      const meta2 = local.map((p) => (fs.existsSync(p + '.meta') ? fs.readFileSync(p + '.meta') : null));
      const putHead = () => local.forEach((p, i) => {
        if (head2[i] == null) { fs.rmSync(p, { force: true }); fs.rmSync(p + '.meta', { force: true }); return; }
        fs.mkdirSync(path.dirname(p), { recursive: true });
        fs.writeFileSync(p, head2[i]);
        if (meta2[i] != null) fs.writeFileSync(p + '.meta', meta2[i]);
      });
      fs.writeFileSync(journal, JSON.stringify({ pid: process.pid, head, pre, files }));
      results.push(res);
      try {
        files.forEach((p, i) => {
          const src = path.join(tmp, 'w', p);
          if (fs.existsSync(src)) { fs.mkdirSync(path.dirname(local[i]), { recursive: true }); fs.copyFileSync(src, local[i]); }
          else { fs.rmSync(local[i], { force: true }); fs.rmSync(local[i] + '.meta', { force: true }); }
        });
        const base = await compile(project, { hot: false, wait: true });
        if (!base.ok) { res.skipped = 'the code without this commit does not compile: ' + compileSummary(base).join(' | ').slice(0, 160); continue; }
        putHead();
        const t1 = Date.now();
        const r = await compile(project, {});
        res.ms = Date.now() - t1;
        res.kind = r.ok && r.hot ? 'hot' : r.partial ? 'partial' : r.ok ? 'full' : 'errors';
        res.reason = r.hot ? '' : res.kind === 'partial' ? (r.partial.deferred || []).map((d) => d.what + ': ' + d.reason).join(' | ') : (r.hotNote || compileSummary(r).join(' | '));
        const full = await compile(project, { hot: false, wait: true });
        res.fullOk = !!full.ok;
        res.differs = !!r.ok !== !!full.ok;
        if (res.differs) res.reason += ` · FULL COMPILE ${full.ok ? 'OK' : 'FAILED: ' + compileSummary(full).join(' | ').slice(0, 300)}`;
      } finally {
        putHead();
        fs.rmSync(journal, { force: true });
        log(`  ${res.skipped ? '-' : res.differs ? '✘' : res.kind === 'hot' ? '◆' : res.kind === 'partial' ? '◇' : '·'} ${res.sha} ${subject}  ${res.skipped || res.kind + ' ' + res.ms + ' ms'}${res.reason ? '  ' + String(res.reason).slice(0, 220) : ''}`);
      }
    }
  } finally {
    fs.rmSync(tmp, { recursive: true, force: true });
    const back = await compile(project, { hot: false, wait: true }).catch(() => ({ ok: false }));
    if (!back.ok) log('  ✘ the test copy does not compile at the end');
  }
  return { results, ms: Date.now() - t0 };
}

export function replaySummary(r) {
  const done = r.results.filter((x) => !x.skipped);
  const c = (k) => done.filter((x) => x.kind === k).length;
  const lines = [`${done.length} commits replayed (${r.results.length - done.length} skipped): hot ${c('hot')} · partial ${c('partial')} · full compile ${c('full')} · compile errors ${c('errors')} · ` +
    `differs from a full compile: ${done.filter((x) => x.differs).length} · ${Math.round(r.ms / 1000)} s`];
  for (const x of done.filter((x) => x.differs)) lines.push(`  ✘ ${x.sha} ${x.subject}: ${x.reason}`);
  const reasons = {};
  for (const x of done.filter((x) => x.kind !== 'hot')) {
    const shape = (x.reason || '?').replace(/\S+\.cs\(\d+(,\d+)?\)/g, '<file>').replace(/[A-Z]\w+(\.\w+)+(::\S+)?/g, '<name>').slice(0, 140);
    (reasons[shape] ??= []).push(x.sha);
  }
  for (const [k, v] of Object.entries(reasons).sort((a, b) => b[1].length - a[1].length)) lines.push(`  ${v.length} × ${k}   e.g. ${v[0]}`);
  return lines;
}
