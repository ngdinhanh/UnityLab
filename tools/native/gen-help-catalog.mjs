// Generates tools/native/help_catalog.json from tools/cli/help-text.mjs & tools/cli-app.mjs
// so Native Rust `unitylab.exe help`, `<cmd> --help`, and unknown-command suggestions are 100%
// byte-identical to Node. Run: node tools/native/gen-help-catalog.mjs
import fs from 'node:fs';
import path from 'node:path';
import { fileURLToPath } from 'node:url';
import { HELP, COMMAND_HELP } from '../cli/help-text.mjs';
import { INTERNAL_COMMANDS } from '../cli/cli-helpers.mjs';

const ROOT = path.resolve(path.dirname(fileURLToPath(import.meta.url)), '..', '..');
const OUT = path.join(ROOT, 'tools', 'native', 'help_catalog.json');

const cliAppSrc = fs.readFileSync(path.join(ROOT, 'tools', 'cli-app.mjs'), 'utf8');
const m = /const VALID_COMMANDS\s*=\s*\[([\s\S]*?)\];/.exec(cliAppSrc);
if (!m) throw new Error('VALID_COMMANDS not found in tools/cli-app.mjs');
const validCommands = [...m[1].matchAll(/'([^']+)'/g)].map((x) => x[1]);

const helpRepo = HELP;
const helpPackaged = HELP.replace(
  'warm | hotstats | usage | errors | selftest | difftest | bench | playcheck | publish | rollback | list | meta | pack | gh-release',
  'warm | hotstats | usage | errors | playcheck'
);

const catalog = {
  helpRepo,
  helpPackaged,
  validCommands,
  internalCommands: [...INTERNAL_COMMANDS],
  commandHelp: COMMAND_HELP,
};

const json = JSON.stringify(catalog);
fs.writeFileSync(OUT, json, 'utf8');
console.log(`✔ Wrote ${OUT} (${(Buffer.byteLength(json, 'utf8') / 1024).toFixed(1)} KB, ${validCommands.length} valid cmds, ${Object.keys(COMMAND_HELP).length} topics)`);
