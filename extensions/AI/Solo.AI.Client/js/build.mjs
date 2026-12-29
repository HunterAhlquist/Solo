import { build } from 'esbuild';
import { readFile, writeFile, mkdir, readdir } from 'node:fs/promises';
import { join } from 'node:path';
import { drawingPlugin } from './drawing.mjs';

// Beside mcp.css, which is written by hand, so the folder is added to and never cleared.
const output = process.argv[2] ?? '../../Solo.AI/content';
await mkdir(output, { recursive: true });
const shared = { bundle: true, format: 'esm', target: ['safari16.4', 'chrome111', 'firefox115'], minify: true, legalComments: 'eof', plugins: [drawingPlugin] };
await build({ ...shared, entryPoints: ['assistant.js'], outfile: `${output}/assistant.js` });
await build({ ...shared, entryPoints: ['face/solid.js'], outfile: `${output}/solid.js` });

const lock = JSON.parse(await readFile('package-lock.json', 'utf8')), notices = [];
for (const path of Object.keys(lock.packages).filter(p => p.startsWith('node_modules/') && !p.includes('esbuild'))) {
    const pkg = JSON.parse(await readFile(join(path, 'package.json'), 'utf8'));
    const license = (await readdir(path)).find(f => /^licen[sc]e(\.|$)/i.test(f));
    if (!license) throw new Error(`No license file for ${pkg.name}`);
    notices.push(`${pkg.name} ${pkg.version} (${pkg.license})\n${await readFile(join(path, license), 'utf8')}`);
}
await writeFile(`${output}/THIRD-PARTY-LICENSES.txt`, notices.join('\n\n--------------------\n\n'));
