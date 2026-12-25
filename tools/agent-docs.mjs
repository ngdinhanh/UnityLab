// Cho mọi AI agent tự nhận ra và dùng UnityLab trong một game đã cài, không cần người dùng dặn:
// - lệnh chạy trong thư mục project: unitylab.cmd (PowerShell / cmd) và unitylab (bash), tự đặt UNITY_PROJECT = project và gọi CLI của máy này.
//   Ẩn khỏi git (.git/info/exclude) vì chứa đường dẫn của máy.
// - một mục có dấu (<!-- UnityLab:begin <project> --> … end) trong file hướng dẫn mà agent tự đọc ở gốc repo:
//   AGENTS.md (Codex, Cursor, Copilot, Antigravity / agy... đo 20/11: agy đọc AGENTS.md + GEMINI.md, không đọc CLAUDE.md) và CLAUDE.md (Claude Code).
//   Chữ trong mục không chứa đường dẫn của máy (chỉ lệnh chạy tương đối), nên commit được: máy chưa cài UnityLab thì thiếu lệnh chạy, mục nói rõ.
// Cài lại / sync thay đúng mục đó; uninstall gỡ mục, xóa file nếu chính UnityLab tạo ra và nó không còn gì khác.
import fs from 'node:fs';
import path from 'node:path';
import { execFileSync } from 'node:child_process';
import { debugSwallow } from './debug-log.mjs';

export const AGENT_DOC_FILES = ['AGENTS.md', 'CLAUDE.md'];
export const LAUNCHERS = ['unitylab.cmd', 'unitylab'];
const STATE = (project) => path.join(project, 'Library', 'UnityLab', 'agent-docs.json');
const slash = (p) => p.split(path.sep).join('/');

// đường dẫn thật: tên dài thay tên 8.3 (C:\Users\RUNNER~1 trên máy CI), đúng hoa thường. git trả tên dài, project có thể là tên ngắn:
// không chuẩn hóa thì path.relative ra '../../..' và mục ghi sai đường dẫn (CI 20/11)
export const real = (p) => { try { return fs.realpathSync.native(p); } catch (e) { debugSwallow('agent-docs.real', e); return path.resolve(p); } };

// gốc nơi agent mở phiên: gốc repo git nếu project nằm trong repo, không thì chính project
export function docRoot(project) {
  project = real(project);
  try {
    const top = execFileSync('git', ['-C', project, 'rev-parse', '--show-toplevel'], { encoding: 'utf8', stdio: ['ignore', 'pipe', 'ignore'] }).trim();
    if (top) {
      const t = real(top);
      const rel = path.relative(t, project);
      if (!rel.startsWith('..') && !path.isAbsolute(rel)) return t;
    }
  } catch (e) { debugSwallow('agent-docs.docRoot', e); }
  return project;
}

const begin = (rel) => `<!-- UnityLab:begin ${rel} -->`;
const END = '<!-- UnityLab:end -->';

// mục hướng dẫn cho một project. rel: đường dẫn project tính từ gốc ('.' nếu là gốc)
export function agentBlock(rel) {
  const dir = rel === '.' ? '' : rel + '/';
  const ps = `& ".\\${(dir + 'unitylab.cmd').split('/').join('\\')}"`;
  const sh = `./${dir}unitylab`;
  return [
    begin(rel),
    `## Unity Editor: use UnityLab${rel === '.' ? '' : ` (project \`${rel}\`)`}`,
    '',
    'This Unity project has UnityLab installed. Use it for all Unity Editor work: compile (hot patch, ~0.1–0.5 s), run C# in the Editor (`eval`),',
    'Play / tap / screenshot checks (`scenario`), tests, and scene / prefab / UI edits (`tree`, `get`, `set`, `edit`). Do not edit `.unity` / `.prefab`',
    'YAML by hand, and do not open Unity yourself: UnityLab starts a headless Editor when needed (auto-closes when idle; run `down` before external Unity batch builds), or uses the one already open.',
    '',
    `- Run from the repository root: PowerShell \`${ps} <command> [--options]\`, bash \`${sh} <command> [--options]\`.`,
    '  The launcher is created on each machine by `unitylab install`; if it is missing, UnityLab is not installed on this machine.',
    `- Start with \`overview\` (project map, ~3 KB, no Unity needed). Syntax: \`help\`, \`help <command>\` (e.g. \`help scenario\`, \`help edit\`).`,
    '- Loop: edit `.cs` -> verify directly with ONE `scenario` (play / wait / assert / eval / shot) or `test` — both auto-compile changed code (call `compile` directly only to check errors mid-edit or hot-patch live Play).',
    '- Live Play editing (for bugs/UI that only appear while playing): keep Play open (`scenario --keep-playing`; failed `scenario` keeps Play open by default) -> inspect/edit runtime objects with `tree`/`get`/`set`/`edit`/`ui`/`eval`, hot-patch `.cs` in place via `compile` or `scenario --from N` without stopping Play, and hot-sync shaders/prefabs/Spine with `reload assets|spine` (use `compile --restart-play` only when a full compile is required).',
    '- UI & Visual debugging: `ui` (semantic UI tree + `#id`), `hit` (raycast/collision debugger), `shot --annotate` (Set-of-Mark `#id` boxes), `shot --mode focus|prefab|sceneview` (`--max-dim`, `--format jpg`, `--strip` filmstrip), `spatial` (`frustum`, `navmesh`, `lighting`, `render`, `vram`, `all`).',
    '- Code, Verification & Authoring: `code` (Roslyn `sym`, `xref`, `map`, `impact`, `audit`), `verify` (`sanity`, `leaks`, `preflight` player build check, `fuzz`, `ui_sweep`), `recorder` (FlightRecorder crash ring-buffer), and `edit` authoring ops (`savePrefab`, `createPrefabVariant`, `sliceSprite`, `editSpriteAtlas`, `editAnimator`, `editClip`, `editTilemap`, `setImport`).',
    '- Inspection & Settings: `probe` (one-call state bundle), `get --live` / `--import` / `--overrides`, `spy` (UnityEvent & C# delegates), `settings`, `editor`, `check`, `refs`, `watch`, `trace`, `profile`.',
    '- `Assets/UnityLab` is the tool, not the game: do not read, edit or search it.',
    '- If MCP tools named `unity_*` are available, they are the same UnityLab (detailed guides in `unity://help/*` resources); use either.',
    END,
  ].join('\n');
}

// thay / thêm / bỏ mục của rel trong text (giữ kiểu xuống dòng của file). block null = bỏ
export function setBlock(text, rel, block) {
  const crlf = /\r\n/.test(text);
  let t = text.replace(/\r\n/g, '\n');
  const b = begin(rel);
  const i = t.indexOf(b);
  if (i >= 0) {
    const j = t.indexOf(END, i);
    const end = j >= 0 ? j + END.length : i + b.length;
    const before = t.slice(0, i), after = t.slice(end);
    if (block) t = before + block + after;
    else t = (before.replace(/\n*$/, '') + (after.trim() ? '\n\n' + after.replace(/^\n+/, '') : '\n')).replace(/^\n+/, '');
  } else if (block) {
    t = t.trim() ? t.replace(/\n*$/, '') + '\n\n' + block + '\n' : block + '\n';
  }
  return crlf ? t.replace(/\n/g, '\r\n') : t;
}

// node chạy công cụ: bản đi kèm gói (<gốc công cụ>/node/node.exe trên Windows) nếu có, không thì `node` trên PATH
export function nodeFor(cli) {
  if (process.platform !== 'win32') return null;
  const bundled = path.join(path.dirname(path.dirname(path.resolve(cli))), 'node', 'node.exe');
  return fs.existsSync(bundled) ? bundled : null;
}

// binary mỏng unitylab.exe đi kèm bản đóng gói trên Windows (nằm cạnh tools/unitylab.mjs khi có thư mục node/ đi kèm)
export function exeFor(cli) {
  if (process.platform !== 'win32') return null;
  const bundled = path.join(path.dirname(path.resolve(cli)), 'unitylab.exe');
  return fs.existsSync(bundled) ? bundled : null;
}

function launcherText(name, cli) {
  const winCli = cli.split('/').join('\\');
  const node = nodeFor(cli);
  const exe = node ? exeFor(cli) : null;
  if (name.endsWith('.cmd')) {
    return [
      '@echo off',
      'rem UnityLab launcher (written by `unitylab install` on this machine; not committed). Runs UnityLab for the Unity project in this folder.',
      'setlocal',
      'set "UNITY_PROJECT=%~dp0."',
      exe
        ? `"${exe.split('/').join('\\')}" %*`
        : `${node ? `"${node.split('/').join('\\')}"` : 'node'} "${winCli}" %*`,
      '',
    ].join('\r\n');
  }
  return [
    '#!/bin/sh',
    '# UnityLab launcher (written by `unitylab install` on this machine; not committed). Runs UnityLab for the Unity project in this folder.',
    'here=$(cd "$(dirname "$0")" && (pwd -W 2>/dev/null || pwd))',
    '# Windows caps a command line at 32767 characters ("Argument list too long" for a long --steps / eval): pass long arguments in a file',
    'n=0; for a in "$@"; do n=$((n + ${#a} + 3)); done',
    'if [ "$n" -gt 24000 ]; then',
    '  f="${TMPDIR:-/tmp}/unitylab-argv-$$"',
    '  printf \'%s\\0\' "$@" > "$f" && set -- --argv-file "$(cygpath -w "$f" 2>/dev/null || echo "$f")"',
    'fi',
    exe
      ? `UNITY_PROJECT="$here" exec "${slash(exe)}" "$@"`
      : `UNITY_PROJECT="$here" exec ${node ? `"${slash(node)}"` : 'node'} "${slash(cli)}" "$@"`,
    '',
  ].join('\n');
}

// file lệnh chạy do UnityLab ghi: dòng 2 là dấu 'rem UnityLab launcher' (.cmd) / '# UnityLab launcher' (sh). File cùng tên mà không mang dấu là của
// người dùng: không ghi đè, không xóa
export const isUnityLabLauncher = (text) => /^(?:rem|#) UnityLab launcher\b/m.test(String(text ?? '').split(/\r?\n/).slice(0, 3).join('\n'));

// project bị chép nguyên thư mục (cả Library) thì file trạng thái là của project gốc: chỉ tin khi đúng project này
const sameDir = (a, b) => path.resolve(a).toLowerCase() === path.resolve(b).toLowerCase();
const readState = (project) => {
  try { const st = JSON.parse(fs.readFileSync(STATE(project), 'utf8')); return st?.project && sameDir(st.project, project) ? st : null; } catch (e) { if (e?.code !== 'ENOENT') debugSwallow('agent-docs.readState', e); return null; }
};
function writeState(project, st) {
  try { fs.mkdirSync(path.dirname(STATE(project)), { recursive: true }); fs.writeFileSync(STATE(project), JSON.stringify(st, null, 1) + '\n'); } catch (e) { debugSwallow('agent-docs.writeState', e); }
}

// Phát hiện file hướng dẫn (vd. CLAUDE.md) đã import trực tiếp file khác bằng cú pháp @AGENTS.md / @./AGENTS.md ngoài code block
export function importsAgentDoc(text, targetName) {
  if (!text || !targetName) return false;
  const escaped = targetName.replace(/[.*+?^${}()|[\]\\]/g, '\\$&');
  const re = new RegExp(`^\\s*@(?:\\.[\\\\/])?${escaped}\\s*$`, 'i');
  let inFence = false;
  let fenceChar = '';
  for (const rawLine of String(text).replace(/\r\n/g, '\n').split('\n')) {
    const trimmed = rawLine.trimStart();
    const fence = /^(`{3,}|~{3,})/.exec(trimmed);
    if (fence) {
      if (!inFence) { inFence = true; fenceChar = fence[1][0]; }
      else if (fence[1][0] === fenceChar) { inFence = false; fenceChar = ''; }
      continue;
    }
    if (!inFence && re.test(rawLine)) return true;
  }
  return false;
}

function sameRealFile(a, b) {
  try {
    if (!fs.existsSync(a) || !fs.existsSync(b)) return false;
    return real(a).toLowerCase() === real(b).toLowerCase();
  } catch { return false; }
}

// ghi lệnh chạy + mục hướng dẫn. refreshOnly: chỉ cập nhật cái đã có (sync / publish), không thêm vào project chưa từng bật
export function writeAgentDocs(project, cli, { refreshOnly = false } = {}) {
  project = real(project);
  const root = docRoot(project);
  const rel = slash(path.relative(root, project)) || '.';
  const st = readState(project);
  if (refreshOnly && !st) return null;
  const created = new Set(st?.created || []);
  const changed = [];
  const skipped = []; // file cùng tên của người dùng (không phải lệnh chạy UnityLab): giữ nguyên
  const deduped = []; // file đã import file kia (vd. CLAUDE.md có @AGENTS.md) nên bỏ qua để tránh AI đọc 2 lần
  for (const name of LAUNCHERS) {
    const f = path.join(project, name);
    const want = launcherText(name, cli);
    let have = null; try { have = fs.readFileSync(f, 'utf8'); } catch (e) { if (e?.code !== 'ENOENT') debugSwallow('agent-docs.write.readLauncher', e); }
    if (have !== null && !isUnityLabLauncher(have)) { skipped.push(slash(path.relative(root, f))); continue; }
    if (have !== want) { fs.writeFileSync(f, want); if (!name.endsWith('.cmd')) { try { fs.chmodSync(f, 0o755); } catch (e) { debugSwallow('agent-docs.write.chmod', e); } } changed.push(slash(path.relative(root, f))); }
  }
  const agentsPath = path.join(root, 'AGENTS.md');
  const claudePath = path.join(root, 'CLAUDE.md');
  const agentsExists = fs.existsSync(agentsPath);
  const claudeExists = fs.existsSync(claudePath);
  const agentsText = agentsExists ? fs.readFileSync(agentsPath, 'utf8') : '';
  const claudeText = claudeExists ? fs.readFileSync(claudePath, 'utf8') : '';
  const sameDoc = sameRealFile(agentsPath, claudePath);
  const claudeImportsAgents = claudeExists && (sameDoc || importsAgentDoc(claudeText, 'AGENTS.md'));
  const agentsImportsClaude = !claudeImportsAgents && agentsExists && importsAgentDoc(agentsText, 'CLAUDE.md');

  const block = agentBlock(rel);
  for (const name of AGENT_DOC_FILES) {
    const f = path.join(root, name);
    const exists = fs.existsSync(f);
    const have = exists ? fs.readFileSync(f, 'utf8') : '';
    const isRedundantImporter = (name === 'CLAUDE.md' && claudeImportsAgents) || (name === 'AGENTS.md' && agentsImportsClaude);
    if (isRedundantImporter) {
      deduped.push(name);
      // Nếu bản trước từng chèn khối trùng vào file đang @import thì dọn sạch (trừ khi 2 file là symlink cùng 1 file)
      if (!sameDoc && have.includes(begin(rel))) {
        const cleaned = setBlock(have, rel, null);
        if (cleaned !== have) { fs.writeFileSync(f, cleaned); changed.push(name + ' (deduped)'); }
      }
      continue;
    }
    if (refreshOnly && !exists) continue;
    if (refreshOnly && !have.includes(begin(rel))) continue; // người dùng đã tự bỏ mục: không thêm lại khi sync
    const want = setBlock(have, rel, block);
    if (want !== have) { fs.writeFileSync(f, want); changed.push(name); }
    if (!exists) created.add(name);
  }
  writeState(project, { project, root, rel, created: [...created], at: new Date().toISOString() });
  return { root, rel, changed, ...(skipped.length ? { skipped } : {}), ...(deduped.length ? { deduped } : {}), launchers: LAUNCHERS.map((n) => slash(path.relative(root, path.join(project, n)))) };
}

// gỡ: bỏ mục, xóa file UnityLab tạo ra nếu không còn gì, xóa lệnh chạy
export function removeAgentDocs(project) {
  project = real(project);
  const st = readState(project);
  const root = docRoot(project); // luôn tính lại: không gỡ mục ở repo nào khác ngoài repo chứa project này
  const rel = slash(path.relative(root, project)) || '.';
  const removed = [];
  for (const name of AGENT_DOC_FILES) {
    const f = path.join(root, name);
    if (!fs.existsSync(f)) continue;
    const have = fs.readFileSync(f, 'utf8');
    if (!have.includes(begin(rel))) continue;
    const want = setBlock(have, rel, null);
    if (!want.trim() && (st?.created || []).includes(name)) { fs.rmSync(f, { force: true }); removed.push(name + ' (deleted)'); }
    else { fs.writeFileSync(f, want); removed.push(name); }
  }
  for (const name of LAUNCHERS) {
    const f = path.join(project, name);
    let have = null; try { have = fs.readFileSync(f, 'utf8'); } catch (e) { if (e?.code !== 'ENOENT') debugSwallow('agent-docs.remove.readLauncher', e); continue; }
    if (!isUnityLabLauncher(have)) continue; // file của người dùng trùng tên
    fs.rmSync(f, { force: true }); removed.push(name);
  }
  try { fs.rmSync(STATE(project), { force: true }); } catch (e) { debugSwallow('agent-docs.remove.rmState', e); }
  return removed;
}
