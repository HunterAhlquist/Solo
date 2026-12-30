// Runs the shell's checks: every scripts/check-*.mjs, each in a process of its
// own, so one that stubs Electron's modules or takes a port leaves nothing
// behind for the next.
//
//   npm test                 every check that needs no window; what CI runs,
//                            on Windows and Linux
//   npm run test:windowed    the ones that start the real app and look at it;
//                            they need a display, and the glass ones a Mac
//   npm test -- updater      only the checks whose name contains the word
//
// A check is found by its file name, so a new one runs here, and in CI, without
// being listed anywhere. One that opens a window is named below instead.
import { spawnSync } from 'node:child_process';
import { readdirSync } from 'node:fs';
import path from 'node:path';
import { fileURLToPath } from 'node:url';

const windowed = new Set([
    'check-glass-loading.mjs',
    'check-glass-theme-sync.mjs',
    'check-settings-window.mjs',
]);

const scripts = path.dirname(fileURLToPath(import.meta.url));
const args = process.argv.slice(2);
const wantWindowed = args.includes('--windowed');
const words = args.filter(arg => !arg.startsWith('--'));

const checks = readdirSync(scripts)
    .filter(name => /^check-.*\.mjs$/.test(name))
    .filter(name => windowed.has(name) === wantWindowed)
    .filter(name => words.length === 0 || words.some(word => name.includes(word)))
    .sort();

if (checks.length === 0) {
    console.error(`No check matches ${words.join(', ') || 'that'}.`);
    process.exit(1);
}

const failed = [];
for (const check of checks) {
    console.log(`\n── ${check}`);
    const result = spawnSync(process.execPath, [path.join(scripts, check)], {
        cwd: path.dirname(scripts),
        stdio: 'inherit',
    });
    if (result.status !== 0) failed.push(check);
}

console.log(`\n${checks.length - failed.length} of ${checks.length} checks passed.`);
if (failed.length > 0) {
    console.error(`Failed: ${failed.join(', ')}`);
    process.exit(1);
}
