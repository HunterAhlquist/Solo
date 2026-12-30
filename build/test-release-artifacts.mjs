// The release train's two assembly steps: the electron-updater channel files
// and the merged release manifest. Both decide what an installed app downloads,
// and neither is exercised until a tag is pushed, so they are checked here.
import assert from 'node:assert/strict';
import { execFileSync } from 'node:child_process';
import { createHash } from 'node:crypto';
import fs from 'node:fs/promises';
import os from 'node:os';
import path from 'node:path';
import test from 'node:test';

const root = path.resolve(import.meta.dirname, '..');
const { buildFeed } = await import(path.join(root, 'build/updater-feed.mjs'));
const { merge, describeExtensions, extensionIds, retire, idShape, versionShape, readVersion, isNewer, progress } = await import(path.join(root, 'build/release-manifest.mjs'));

const BASE = 'https://github.com/owner/repo/releases/download/v1.18.0/';

async function scratch() {
    const dir = await fs.mkdtemp(path.join(os.tmpdir(), 'solo-release-'));
    test.after(() => fs.rm(dir, { recursive: true, force: true }));
    return dir;
}

async function installers(dir, files) {
    for (const [name, contents] of Object.entries(files)) {
        await fs.writeFile(path.join(dir, name), contents);
    }
}

test('the feed links absolute URLs and offers the mac zip, not the image', async () => {
    const dist = await scratch();
    await installers(dist, {
        'Solo-1.18.0-arm64.dmg': 'image',
        'Solo-1.18.0-arm64.zip': 'payload',
        'Solo-1.18.0-setup.exe': 'setup',
        'Solo-1.18.0-x64.AppImage': 'appimage',
        'Solo-1.18.0-setup.exe.blockmap': '0123456789',
    });

    const { channels, manifest } = await buildFeed({
        dist, version: '1.18.0', tag: 'v1.18.0', base: BASE, releaseDate: '2026-10-29T00:00:00.000Z',
    });
    const byFile = Object.fromEntries(channels.map(c => [c.file, c.contents]));

    assert.deepEqual(Object.keys(byFile).sort(), ['latest-linux.yml', 'latest-mac.yml', 'latest.yml']);

    // Squirrel.Mac installs from the zip; the image is listed but never the
    // one electron-updater reaches for.
    assert.match(byFile['latest-mac.yml'], /^path: Solo-1\.18\.0-arm64\.zip$/m);
    const expectedZip = createHash('sha512').update('payload').digest('base64');
    assert.ok(byFile['latest-mac.yml'].split('\n').includes(`sha512: ${expectedZip}`));

    // Absolute, so a later release's feed can still point here.
    assert.match(byFile['latest.yml'], /^ {2}- url: https:\/\/github\.com\/owner\/repo\/releases\/download\/v1\.18\.0\/Solo-1\.18\.0-setup\.exe$/m);
    assert.match(byFile['latest.yml'], /^ {4}blockMapSize: 10$/m);
    // No blockmap beside the AppImage, so no blockMapSize claimed for it.
    assert.doesNotMatch(byFile['latest-linux.yml'], /blockMapSize/);

    assert.match(byFile['latest-mac.yml'], /^releaseDate: '2026-10-29T00:00:00\.000Z'$/m);
    assert.equal(manifest.desktop.release, 'v1.18.0');
    assert.equal(manifest.desktop.channels.mac, `${BASE}latest-mac.yml`);
    assert.equal(manifest.desktop.installers.filter(i => i.primary).length, 3);
});

// What the release workflow builds now: it has no macOS leg. The feed must not
// claim a mac channel it has no installer for; the release job hands the last
// latest-mac.yml on by itself.
test('a build with no mac installers writes no mac channel', async () => {
    const dist = await scratch();
    await installers(dist, {
        'Solo-1.22.0-setup.exe': 'setup',
        'Solo-1.22.0-setup.exe.blockmap': '0123456789',
        'Solo-1.22.0.AppImage': 'appimage',
    });

    const { channels, manifest } = await buildFeed({ dist, version: '1.22.0', tag: 'v1.22.0', base: BASE });

    assert.deepEqual(channels.map(c => c.file).sort(), ['latest-linux.yml', 'latest.yml']);
    assert.deepEqual(Object.keys(manifest.desktop.channels).sort(), ['linux', 'win']);
    assert.deepEqual(manifest.desktop.installers.map(i => i.platform).sort(), ['linux', 'win']);
});

test('a mac image without a zip is refused rather than shipped unusable', async () => {
    const dist = await scratch();
    await installers(dist, { 'Solo-1.18.0-arm64.dmg': 'image' });
    await assert.rejects(
        buildFeed({ dist, version: '1.18.0', tag: 'v1.18.0', base: BASE }),
        /needs a \.zip/,
    );
});

test('a space in an installer name is refused: GitHub would rewrite it', async () => {
    const dist = await scratch();
    await installers(dist, { 'Solo Setup 1.18.0.exe': 'setup' });
    await assert.rejects(
        buildFeed({ dist, version: '1.18.0', tag: 'v1.18.0', base: BASE }),
        /GitHub will rewrite/,
    );
});

test('installer and extension names must be literal release asset names', async () => {
    const dir = await scratch();
    await installers(dir, { 'Solo#fragment.exe': 'setup' });
    await assert.rejects(buildFeed({ dist: dir, version: '1.0.0', base: BASE }), /Invalid release asset name/);
    for (const name of ['../other.zip', 'solo-test?file.zip', 'solo-test%2fextra.zip']) {
        await assert.rejects(describeExtensions({ dir, base: BASE, names: [name] }), /Invalid release asset name/);
    }
});

test('release assets are regular files on a credential-free HTTPS origin', async () => {
    const dist = await scratch();
    await installers(dist, { 'Solo.exe': 'setup' });
    for (const base of ['http://host.test/releases/', 'https://user@host.test/releases/', BASE + '?a=b', BASE + '#tag']) {
        await assert.rejects(buildFeed({ dist, version: '1.0.0', base }), /HTTPS address without credentials/);
    }
    const { manifest } = await buildFeed({ dist, version: '1.0.0', base: BASE.slice(0, -1) });
    assert.equal(manifest.desktop.installers[0].url, BASE + 'Solo.exe');
    await fs.symlink('Solo.exe', path.join(dist, 'Other.exe'));
    await assert.rejects(buildFeed({ dist, version: '1.0.0', base: BASE }), /regular file/);
});

test('release assembly stops on an unreadable input but permits a first server-only release', async () => {
    const cwd = await scratch();
    const assemble = (...args) => execFileSync(process.execPath, [
        path.join(root, 'build/release-manifest.mjs'), '--out', 'manifest.json', '--tag', 'v1.0.0',
        '--version', '1.0.0', '--base', BASE, ...args,
    ], { cwd, stdio: 'pipe' });

    assert.throws(() => assemble('--baseline', 'previous.json'));
    await fs.writeFile(path.join(cwd, 'previous.json'), '{');
    assert.throws(() => assemble('--baseline', 'previous.json'));
    assert.throws(() => assemble('--packages', 'previous.json'));
    const output = path.join(cwd, 'manifest.json');
    await assert.rejects(fs.stat(output), { code: 'ENOENT' });
    assemble('--packages', 'artifacts');
    assert.equal(JSON.parse(await fs.readFile(output)).release.version, '1.0.0');
});

test('the release job bounds package reads and decompressed manifests', async () => {
    const dir = await scratch();
    const name = 'solo-large.zip';
    const file = path.join(dir, name);
    const read = () => describeExtensions({ dir, base: BASE, names: [name] });
    await fs.writeFile(file, '');
    await fs.truncate(file, 64 * 1024 * 1024 + 1);
    await assert.rejects(read(), /package limit/);
    await fs.unlink(file);

    await fs.writeFile(path.join(dir, 'extension.json'), JSON.stringify({ name: 'a'.repeat(1024 * 1024) }));
    execFileSync('zip', ['-qX', name, 'extension.json'], { cwd: dir });
    await assert.rejects(read(), /manifest size limit/);

    // The actual inflated data is bounded even if the directory understates its size.
    const zip = await fs.readFile(file);
    const directory = zip.readUInt32LE(zip.length - 6);
    zip.writeUInt32LE(100, directory + 24);
    await fs.writeFile(file, zip);
    await assert.rejects(read(), { code: 'ERR_BUFFER_TOO_LARGE' });
});

test('the release job refuses unsupported compression and incorrect entry sizes', async () => {
    const dir = await scratch();
    const name = 'solo-test.zip';
    const file = path.join(dir, name);
    const read = () => describeExtensions({ dir, base: BASE, names: [name] });
    await fs.writeFile(path.join(dir, 'extension.json'), '{}');
    execFileSync('zip', ['-0qX', name, 'extension.json'], { cwd: dir });
    const zip = await fs.readFile(file);
    const directory = zip.readUInt32LE(zip.length - 6);
    zip.writeUInt32LE(3, directory + 24);
    await fs.writeFile(file, zip);
    await assert.rejects(read(), /Invalid size/);
    zip.writeUInt16LE(12, directory + 10);
    await fs.writeFile(file, zip);
    await assert.rejects(read(), /Unsupported compression/);
});

test('merging carries unchanged components forward and replaces rebuilt ones', () => {
    const baseline = {
        server: { version: '1.16.8', release: 'v1.16.0' },
        desktop: { version: '1.17.2', release: 'v1.17.0' },
        extensions: [
            { id: 'mcp', version: '1.6.1', release: 'v1.16.0' },
            { id: 'roadmap', version: '1.8.0', release: 'v1.16.0' },
        ],
    };

    // A release that rebuilt the server and one extension.
    const merged = merge(baseline, {
        server: { version: '1.18.0', release: 'v1.18.0' },
        extensions: [{ id: 'roadmap', version: '1.9.0', release: 'v1.18.0' }],
    });

    assert.deepEqual(merged.server, { version: '1.18.0', release: 'v1.18.0' });
    // Untouched: the installers still live in v1.17.0 and must stay reachable.
    assert.deepEqual(merged.desktop, { version: '1.17.2', release: 'v1.17.0' });
    assert.deepEqual(merged.extensions, [
        { id: 'mcp', version: '1.6.1', release: 'v1.16.0' },
        { id: 'roadmap', version: '1.9.0', release: 'v1.18.0' },
    ]);
});

test('an extension that left the repository leaves the manifest, and only that one', async () => {
    const cwd = await scratch();
    const source = async (name, manifest) => {
        await fs.mkdir(path.join(cwd, 'extensions', name, `Solo.${name}`), { recursive: true });
        await fs.writeFile(path.join(cwd, 'extensions', name, `Solo.${name}`, 'extension.json'), manifest);
    };
    // The folder is not the id: extensions/AI is `mcp`.
    await source('AI', JSON.stringify({ id: 'mcp', version: '1.6.1' }));
    await source('Roadmap', JSON.stringify({ id: 'roadmap', version: '1.9.0' }));
    const sources = path.join(cwd, 'extensions');

    const ids = await extensionIds({ sources, names: '["AI","Roadmap"]' });
    assert.deepEqual([...ids].sort(), ['mcp', 'roadmap']);

    const baseline = {
        server: { version: '1.16.8', release: 'v1.16.0' },
        extensions: [
            { id: 'design-docs', version: '1.7.2', release: 'v1.15.0' },
            { id: 'mcp', version: '1.6.1', release: 'v1.16.0' },
            { id: 'roadmap', version: '1.9.0', release: 'v1.18.0' },
        ],
    };
    const { manifest, retired } = retire(baseline, ids, 'v1.18.0');
    assert.deepEqual(manifest.extensions.map(entry => entry.id), ['mcp', 'roadmap']);
    assert.deepEqual(manifest.server, baseline.server);
    assert.deepEqual(retired, [{ id: 'design-docs', version: '1.7.2', release: 'v1.15.0' }]);
    // Nothing gone, nothing taken; and a manifest with no extensions gains no empty list.
    assert.deepEqual(retire(manifest, ids, 'v1.19.0'), { manifest, retired: [] });
    assert.deepEqual(retire({ server: baseline.server }, ids, 'v1.19.0').manifest, { server: baseline.server });
    // Packaged by this very release and yet not one of its extensions: the list is wrong, not the entry.
    assert.throws(() => retire(baseline, ids, 'v1.15.0'), /design-docs/);

    // A list that would take out entries by being short or unreadable is refused.
    for (const names of ['', '[]', 'AI', '{"AI":1}', '[1]', '["../AI"]', '["AI",""]', '["AI"', '["Gone"]']) {
        await assert.rejects(extensionIds({ sources, names }), `${names} was let through`);
    }
    await source('NoId', JSON.stringify({ version: '1.0.0' }));
    await source('Cut', '{ "id": "cu');
    await assert.rejects(extensionIds({ sources, names: '["AI","NoId"]' }), /no id/);
    await source('Shouted', JSON.stringify({ id: 'Shouted', version: '1.0.0' }));
    await assert.rejects(extensionIds({ sources, names: '["AI","Shouted"]' }), /no id the loader accepts/);
    await assert.rejects(extensionIds({ sources, names: '["AI","Cut"]' }));
    // Two folders, one id: one package would stand in for both.
    await source('Copy', JSON.stringify({ id: 'roadmap', version: '2.0.0' }));
    await assert.rejects(extensionIds({ sources, names: '["AI","Copy","Roadmap"]' }), /Copy\/ and .*Roadmap\/ both have the id roadmap/);
    await assert.rejects(extensionIds({ sources, names: '["AI","AI"]' }), /both have the id mcp/);

    // The whole run: the entry leaves the file, the run says so, and the rest is as it was.
    await fs.writeFile(path.join(cwd, 'previous.json'), JSON.stringify(baseline));
    const assemble = (...args) => execFileSync(process.execPath, [
        path.join(root, 'build/release-manifest.mjs'), '--out', 'manifest.json', '--tag', 'v1.19.0',
        '--version', '1.19.0', '--base', BASE, '--baseline', 'previous.json', ...args,
    ], { cwd, stdio: 'pipe' }).toString();
    const written = async () => JSON.parse(await fs.readFile(path.join(cwd, 'manifest.json')));

    const said = assemble('--sources', 'extensions', '--names', '["AI","Roadmap"]');
    assert.match(said, /::notice::design-docs is no longer under extensions\/.*1\.7\.2.*v1\.15\.0/);
    assert.deepEqual((await written()).extensions, baseline.extensions.slice(1));
    assert.deepEqual((await written()).server, baseline.server);

    // Not told what the repository holds, as the desktop's run is not: every entry stays.
    assert.doesNotMatch(assemble(), /::notice::/);
    assert.deepEqual((await written()).extensions, baseline.extensions);

    // Half of the two, or a list it cannot use: no manifest is written over the last one.
    await fs.rm(path.join(cwd, 'manifest.json'));
    assert.throws(() => assemble('--sources', 'extensions'));
    assert.throws(() => assemble('--names', '["AI","Roadmap"]'));
    assert.throws(() => assemble('--sources', 'extensions', '--names', '[]'));
    assert.throws(() => assemble('--sources', 'extensions', '--names', '["AI","Gone"]'));
    await assert.rejects(fs.stat(path.join(cwd, 'manifest.json')), { code: 'ENOENT' });
});

test('an extension entry is read out of the package it describes', async () => {
    const dir = await scratch();
    const staging = path.join(dir, 'staging');
    await fs.mkdir(staging);
    await fs.writeFile(path.join(staging, 'extension.json'), JSON.stringify({
        id: 'design-docs', version: '1.2.1', soloApiVersion: '>=1.10 <2.0', soloClientVersion: '>=1.11 <2.0',
    }));
    await fs.writeFile(path.join(staging, 'filler.txt'), 'x'.repeat(4096));
    execFileSync('zip', ['-qrX', path.join(dir, 'solo-design-docs-1.2.1.zip'), '.'], { cwd: staging });

    const [entry] = await describeExtensions({
        dir, tag: 'v1.18.0', base: BASE, names: ['solo-design-docs-1.2.1.zip'],
    });
    assert.equal(entry.id, 'design-docs');
    assert.equal(entry.version, '1.2.1');
    assert.equal(entry.release, 'v1.18.0');
    assert.equal(entry.url, `${BASE}solo-design-docs-1.2.1.zip`);
    assert.equal(entry.soloApiVersion, '>=1.10 <2.0');
    assert.ok(entry.size > 0);
    assert.match(entry.sha512, /^[A-Za-z0-9+/]+=*$/);
});

test('the id and version rules are the loader\'s', async () => {
    // Written a second time in build/release-manifest.mjs. If the loader's change, this is
    // where it shows.
    const loader = await fs.readFile(path.join(root, 'src/Solo.Extensions/ExtensionPackageLoader.cs'), 'utf8');
    const pattern = name => {
        const found = loader.match(new RegExp(String.raw`\[GeneratedRegex\(@"\\A(.+)\\z"\)\]\s+private static partial Regex ${name}\(\);`));
        assert.ok(found, `The loader has no ${name} of the shape expected`);
        return `^${found[1]}$`;
    };
    assert.equal(idShape.source, pattern('IdPattern'));
    assert.equal(versionShape.source, pattern('VersionPattern'));
    assert.ok(loader.includes('manifest.Version.Contains("..", StringComparison.Ordinal)'), 'The loader no longer refuses ".." in a version as it did');
});

test('versions are read and ordered as the server reads and orders them', async () => {
    // The same file Solo.Api.Tests holds SemanticVersion to (SemanticVersionParityTests).
    const cases = JSON.parse(await fs.readFile(path.join(root, 'tests/fixtures/version-order.json'), 'utf8'));
    assert.ok(cases.newer.length > 0 && cases.readable.length > 0 && cases.unreadable.length > 0);
    for (const { candidate, running, newer } of cases.newer) {
        assert.equal(isNewer(candidate, running), newer, `isNewer('${candidate}', '${running}')`);
    }
    for (const text of cases.readable) assert.notEqual(readVersion(text), null, `'${text}' was not read`);
    for (const text of cases.unreadable) assert.equal(readVersion(text), null, `'${text}' was read`);
    assert.equal(readVersion(undefined), null);
    assert.equal(readVersion(7), null);
});

test('a rebuilt extension has to move forward, or say that it did not', async () => {
    const baseline = {
        extensions: [
            { id: 'design-docs', version: '1.9.0', release: 'v2.0.0' },
            { id: 'mcp', version: '1.10.0', release: 'v2.0.0' },
            { id: 'old', version: 'not-a-version', release: 'v1.0.0' },
            { id: 'roadmap', version: '1.10.6', release: 'v1.9.0' },
        ],
    };
    const entry = (id, version) => ({ id, version, release: 'v2.1.0' });

    // Above what was offered: an update, and nothing to say. So is an extension that is new.
    assert.deepEqual(progress(baseline, [entry('roadmap', '1.10.7'), entry('mcp', '1.11.0'), entry('new', '0.1.0')], 'v2.1.0'), []);
    assert.deepEqual(progress({}, [entry('roadmap', '1.0.0')], 'v2.1.0'), []);

    // The same version, build metadata included: nobody who has it is offered it, and the run says so.
    for (const version of ['1.10.6', '1.10.6+rebuilt', 'v1.10.6']) {
        const [notice] = progress(baseline, [entry('roadmap', version)], 'v2.1.0');
        assert.match(notice, /roadmap was rebuilt at .* the version v1\.9\.0 already offers/);
    }
    assert.equal(progress(baseline, [entry('roadmap', '1.10.6'), entry('mcp', '1.10.0'), entry('design-docs', '1.9.1')], 'v2.1.0').length, 2);

    // Below it: no server would take the package, and the release stops.
    for (const version of ['1.10.5', '1.9.99', '1.10.6-rc.1', '0.99.0']) {
        assert.throws(() => progress(baseline, [entry('roadmap', version)], 'v2.1.0'), /below the 1\.10\.6 that v1\.9\.0 offers/, version);
    }

    // The job run a second time meets its own entry; an old manifest's unreadable version measures nothing.
    assert.deepEqual(progress(baseline, [entry('mcp', '1.10.0')], 'v2.0.0'), []);
    assert.deepEqual(progress(baseline, [entry('old', '0.0.1')], 'v2.1.0'), []);

    // The whole run: a notice for the same version and the manifest still written; nothing written for a lower one.
    const dir = await scratch();
    const pack = async (folder, name, manifest) => {
        const staging = await fs.mkdtemp(path.join(dir, 'staging-'));
        await fs.mkdir(path.join(dir, folder), { recursive: true });
        await fs.writeFile(path.join(staging, 'extension.json'), JSON.stringify(manifest));
        execFileSync('zip', ['-qrX', path.join(dir, folder, name), '.'], { cwd: staging });
    };
    await fs.writeFile(path.join(dir, 'previous.json'), JSON.stringify(baseline));
    const assemble = (...args) => execFileSync(process.execPath, [
        path.join(root, 'build/release-manifest.mjs'), '--out', path.join(dir, 'manifest.json'), '--tag', 'v2.1.0',
        '--version', '2.1.0', '--base', BASE, '--baseline', path.join(dir, 'previous.json'), ...args,
    ], { cwd: dir, stdio: 'pipe' }).toString();

    await pack('same', 'solo-roadmap-1.10.6.zip', { id: 'roadmap', version: '1.10.6' });
    assert.match(assemble('--packages', path.join(dir, 'same')), /::notice::roadmap was rebuilt at 1\.10\.6/);
    const written = JSON.parse(await fs.readFile(path.join(dir, 'manifest.json')));
    assert.equal(written.extensions.find(e => e.id === 'roadmap').release, 'v2.1.0');
    await fs.rm(path.join(dir, 'manifest.json'));

    await pack('up', 'solo-roadmap-1.11.0.zip', { id: 'roadmap', version: '1.11.0' });
    assert.doesNotMatch(assemble('--packages', path.join(dir, 'up')), /::notice::/);
    await fs.rm(path.join(dir, 'manifest.json'));

    await pack('down', 'solo-roadmap-1.10.5.zip', { id: 'roadmap', version: '1.10.5' });
    assert.throws(() => assemble('--packages', path.join(dir, 'down')));
    await assert.rejects(fs.stat(path.join(dir, 'manifest.json')), { code: 'ENOENT' });
});

test('a package is the one its name says, and a release holds one of an extension', async () => {
    const dir = await scratch();
    const pack = async (name, manifest) => {
        const staging = await fs.mkdtemp(path.join(dir, 'staging-'));
        await fs.writeFile(path.join(staging, 'extension.json'), JSON.stringify(manifest));
        execFileSync('zip', ['-qrX', path.join(dir, name), '.'], { cwd: staging });
    };
    const describe = (names, label) => describeExtensions({ dir, tag: 'v1.18.0', base: BASE, names, label });

    await pack('solo-roadmap-1.9.0.zip', { id: 'roadmap', version: '1.9.0' });
    await pack('solo-mcp-1.6.1.zip', { id: 'mcp', version: '1.6.1' });
    assert.deepEqual((await describe(['solo-mcp-1.6.1.zip', 'solo-roadmap-1.9.0.zip'])).map(entry => entry.id), ['mcp', 'roadmap']);

    // Another extension's package under this one's name: what two folders with one id come to.
    await pack('solo-design-docs-1.2.1.zip', { id: 'roadmap', version: '1.9.0' });
    await assert.rejects(describe(['solo-design-docs-1.2.1.zip']), /holds roadmap 1\.9\.0, whose package is solo-roadmap-1\.9\.0\.zip/);
    // The right extension at another version than its name says.
    await pack('solo-mcp-1.7.0.zip', { id: 'mcp', version: '1.6.1' });
    await assert.rejects(describe(['solo-mcp-1.7.0.zip']), /whose package is solo-mcp-1\.6\.1\.zip/);
    // A hyphen that could be the id's or the version's is settled by what is inside.
    await pack('solo-tool-1-0-2.zip', { id: 'tool', version: '1-0-2' });
    assert.deepEqual((await describe(['solo-tool-1-0-2.zip']))[0].id, 'tool');
    // A version the loader takes and the updater cannot read: published, it is offered to nobody.
    for (const version of ['1.2.3.4', 'kit-1.0', 'release', '1.x']) {
        await pack(`solo-roadmap-${version}.zip`, { id: 'roadmap', version });
        await assert.rejects(describe([`solo-roadmap-${version}.zip`]), /no server can read/, version);
    }
    // No id or no version to name it by.
    await pack('solo-none-1.0.0.zip', { version: '1.0.0' });
    await assert.rejects(describe(['solo-none-1.0.0.zip']), /an id and a version/);
    await pack('solo-half-.zip', { id: 'half', version: '' });
    await assert.rejects(describe(['solo-half-.zip']), /an id and a version/);
    // The id of an object inside is not the manifest's: read as JSON, it has none.
    await pack('solo-inner-1.0.0.zip', { nav: [{ id: 'inner' }], version: '1.0.0' });
    await assert.rejects(describe(['solo-inner-1.0.0.zip']), /an id and a version/);
    // Named as its manifest says, and still nothing a server would load: every rule the loader
    // has for the two fields.
    const unloadable = [
        ['Roadmap', '1.0.0'], ['-roadmap', '1.0.0'], ['road_map', '1.0.0'], ['a'.repeat(65), '1.0.0'],
        ['roadmap', '1..0'], ['roadmap', '-1.0'], ['roadmap', '1.0_0'], ['roadmap', '1'.repeat(33)],
        [7, '1.0.0'], ['roadmap', 1],
    ];
    for (const [id, version] of unloadable) {
        const name = `solo-${id}-${version}.zip`;
        await pack(name, { id, version });
        await assert.rejects(describe([name]), /the loader accepts/, `${id} ${version} was described`);
    }
    const longest = `1.0.0-${'a'.repeat(26)}`;
    assert.equal(longest.length, 32);
    await pack(`solo-${'a'.repeat(64)}-${longest}.zip`, { id: 'a'.repeat(64), version: longest });
    assert.equal((await describe([`solo-${'a'.repeat(64)}-${longest}.zip`])).length, 1);

    // An agent's preview has its word after the version, and then every package has it.
    await pack('solo-roadmap-1.9.0-lumen.zip', { id: 'roadmap', version: '1.9.0' });
    assert.equal((await describe(['solo-roadmap-1.9.0-lumen.zip'], 'lumen'))[0].asset, 'solo-roadmap-1.9.0-lumen.zip');
    await assert.rejects(describe(['solo-roadmap-1.9.0-lumen.zip']), /whose package is/);
    await assert.rejects(describe(['solo-roadmap-1.9.0.zip'], 'lumen'), /whose package is solo-roadmap-1\.9\.0-lumen\.zip/);

    // Two packages of one extension in one release: with and without the word is the one way
    // both names can be right, so the second is refused for the name, and the check on the id
    // stands behind it for a name check that changes.
    await assert.rejects(describe(['solo-roadmap-1.9.0.zip', 'solo-roadmap-1.9.0-lumen.zip']), /whose package is/);

    // The whole run stops and writes nothing.
    const assemble = (...args) => execFileSync(process.execPath, [
        path.join(root, 'build/release-manifest.mjs'), '--out', path.join(dir, 'manifest.json'), '--tag', 'v1.19.0',
        '--version', '1.19.0', '--base', BASE, ...args,
    ], { cwd: dir, stdio: 'pipe' });
    const wrong = path.join(dir, 'wrong');
    await fs.mkdir(wrong);
    await fs.copyFile(path.join(dir, 'solo-design-docs-1.2.1.zip'), path.join(wrong, 'solo-design-docs-1.2.1.zip'));
    assert.throws(() => assemble('--packages', wrong));
    await assert.rejects(fs.stat(path.join(dir, 'manifest.json')), { code: 'ENOENT' });
    const labelled = path.join(dir, 'labelled');
    await fs.mkdir(labelled);
    await fs.copyFile(path.join(dir, 'solo-roadmap-1.9.0-lumen.zip'), path.join(labelled, 'solo-roadmap-1.9.0-lumen.zip'));
    assert.throws(() => assemble('--packages', labelled));
    assemble('--packages', labelled, '--package-label', 'lumen');
    assert.equal(JSON.parse(await fs.readFile(path.join(dir, 'manifest.json'))).extensions[0].asset, 'solo-roadmap-1.9.0-lumen.zip');
});
