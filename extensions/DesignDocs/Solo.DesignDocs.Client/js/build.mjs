import { build } from 'esbuild';
import { readFile, writeFile, copyFile, mkdir, readdir, rm } from 'node:fs/promises';
import { join } from 'node:path';

const output = '../../Solo.DesignDocs/content';
await rm(output, { recursive: true, force: true });
await mkdir(output, { recursive: true });
await build({ entryPoints: ['index.js'], bundle: true, format: 'esm', target: ['safari15.4', 'chrome111'],
    outfile: `${output}/design-docs.js`, minify: true, legalComments: 'eof' });
await build({ entryPoints: ['editor/spelling-worker.js'], bundle: true, format: 'esm', target: ['safari15.4', 'chrome111'],
    loader: {'.aff':'text','.dic':'text'}, outfile: `${output}/spelling-worker.js`, minify: true, legalComments: 'eof' });
await build({ entryPoints: ['media/art-worker.js'], bundle: true, format: 'esm', target: ['safari15.4', 'chrome111'],
    outfile: `${output}/art-worker.js`, minify: true, legalComments: 'eof' });
// What the server draws a sketch with. Beside its sources and not in content/, which anyone may fetch.
const drawing = '../../Solo.DesignDocs/Drawing/Generated';
await rm(drawing, { recursive: true, force: true });
await mkdir(drawing, { recursive: true });
await build({ entryPoints: ['server/sketch.js'], bundle: true, format: 'iife', globalName: 'solo', target: ['es2022'],
    // Jint has no crypto, which yjs wants for a new document's id. This one is only ever read.
    banner: {js: 'var crypto={getRandomValues:array=>array,randomUUID:()=>""};'},
    outfile: `${drawing}/sketch.js`, minify: true, legalComments: 'eof' });
for (const [folder, file] of [['400Regular', 'Roboto_400Regular.ttf'], ['700Bold', 'Roboto_700Bold.ttf']])
    await copyFile(`node_modules/@expo-google-fonts/roboto/${folder}/${file}`, `${drawing}/${file}`);
await copyFile('design-docs.css', `${output}/design-docs.css`);
for(const file of ['explosion.gif','explosion.wav','NOTICE.txt','MATERIAL-SYMBOLS-LICENSE.txt'])await copyFile(`assets/${file}`, `${output}/${file}`);

const lock = JSON.parse(await readFile('package-lock.json', 'utf8'));
const notices = [];
for (const path of Object.keys(lock.packages).filter(p => p.startsWith('node_modules/'))) {
    if (path.includes('@esbuild/') || lock.packages[path].dev) continue;
    const pkg = JSON.parse(await readFile(join(path, 'package.json'), 'utf8'));
    const files = await readdir(path);
    const license = files.find(f => /^licen[sc]e(\.|$)/i.test(f));
    if (!license) throw new Error(`No license file for ${pkg.name}`);
    notices.push(`${pkg.name} ${pkg.version} (${pkg.license})\n${await readFile(join(path, license), 'utf8')}`);
    if (files.includes('LICENSE_FONT')) notices.push(`${pkg.name}, the font (OFL-1.1)\n${await readFile(join(path, 'LICENSE_FONT'), 'utf8')}`);
}
// The server half's own libraries, from NuGet.
notices.push(await readFile('server/LICENSES.txt', 'utf8'));
await writeFile(`${output}/THIRD-PARTY-LICENSES.txt`, notices.join('\n\n--------------------\n\n'));
