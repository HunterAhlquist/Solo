// build/extension-versions.mjs, against a repository made for the purpose: a
// release tagged, then the versions moved in each direction.
import assert from 'node:assert/strict';
import { execFileSync } from 'node:child_process';
import fs from 'node:fs';
import os from 'node:os';
import path from 'node:path';
import test from 'node:test';
import { fileURLToPath } from 'node:url';
import { belowManifest, versionsAt, wentDown } from './extension-versions.mjs';

const script = fileURLToPath(new URL('./extension-versions.mjs', import.meta.url));

function repository(t) {
    const cwd = fs.mkdtempSync(path.join(os.tmpdir(), 'solo-extension-versions-'));
    t.after(() => fs.rmSync(cwd, { recursive: true, force: true }));
    const git = (...args) => execFileSync('git', [
        '-c', 'user.name=test', '-c', 'user.email=test@example.invalid',
        '-c', 'commit.gpgsign=false', '-c', 'tag.gpgsign=false', ...args,
    ], { cwd, encoding: 'utf8', stdio: ['ignore', 'pipe', 'pipe'] });
    git('init', '--quiet');
    const write = (name, manifest) => {
        const dir = path.join(cwd, 'extensions', name, `Solo.${name}`);
        fs.mkdirSync(dir, { recursive: true });
        fs.writeFileSync(path.join(dir, 'extension.json'),
            typeof manifest === 'string' ? manifest : JSON.stringify(manifest));
    };
    const commit = message => {
        git('add', '--all');
        git('commit', '--quiet', '--allow-empty', '--message', message);
    };
    return { cwd, git, write, commit };
}

// One release, v1.0.0, holding AI at 1.10.0 and Roadmap at 1.4.2.
function released(t) {
    const repo = repository(t);
    repo.write('AI', { id: 'mcp', version: '1.10.0' });
    repo.write('Roadmap', { id: 'roadmap', version: '1.4.2' });
    repo.commit('release');
    repo.git('tag', 'v1.0.0');
    return repo;
}

const both = '["AI","Roadmap"]';

test('the versions a release held are read from its tag, by id', t => {
    const { cwd, write, commit } = released(t);
    write('AI', { id: 'mcp', version: '9.0.0' });
    commit('later');

    assert.deepEqual([...versionsAt('v1.0.0', cwd)], [
        ['mcp', { version: '1.10.0', folder: 'AI' }],
        ['roadmap', { version: '1.4.2', folder: 'Roadmap' }],
    ]);
});

test('versions that stayed or rose are no fault', async t => {
    const { cwd, write } = released(t);
    assert.deepEqual(await wentDown({ previous: 'v1.0.0', names: both, cwd }), []);

    write('AI', { id: 'mcp', version: '1.10.1' });
    write('Roadmap', { id: 'roadmap', version: '2.0.0-rc1' });
    assert.deepEqual(await wentDown({ previous: 'v1.0.0', names: both, cwd }), []);
});

test('a version below the previous release is named, with both versions', async t => {
    const { cwd, write } = released(t);
    write('AI', { id: 'mcp', version: '1.9.9' });

    const faults = await wentDown({ previous: 'v1.0.0', names: both, cwd });
    assert.equal(faults.length, 1);
    assert.match(faults[0], /extensions\/AI \(mcp\) is at 1\.9\.9, below the 1\.10\.0 of v1\.0\.0/);
});

// 1.10.0-rc1 sorts below 1.10.0, and a string comparison would not say so.
test('a prerelease of the released version counts as below it', async t => {
    const { cwd, write } = released(t);
    write('AI', { id: 'mcp', version: '1.10.0-rc1' });
    assert.equal((await wentDown({ previous: 'v1.0.0', names: both, cwd })).length, 1);
});

test('a renamed folder is still compared, because the id is what is matched', async t => {
    const { cwd, write } = released(t);
    fs.rmSync(path.join(cwd, 'extensions', 'AI'), { recursive: true });
    write('Assistant', { id: 'mcp', version: '1.0.0' });

    const faults = await wentDown({ previous: 'v1.0.0', names: '["Assistant","Roadmap"]', cwd });
    assert.equal(faults.length, 1);
    assert.match(faults[0], /extensions\/Assistant \(mcp\) is at 1\.0\.0, below the 1\.10\.0/);
});

test('an extension the previous release did not have starts where it likes', async t => {
    const { cwd, write } = released(t);
    write('New', { id: 'new', version: '0.1.0' });
    assert.deepEqual(await wentDown({ previous: 'v1.0.0', names: '["AI","New","Roadmap"]', cwd }), []);
});

test('the working tree is what is measured, committed or not', async t => {
    const { cwd, write, commit } = released(t);
    write('Roadmap', { id: 'roadmap', version: '1.4.1' });
    assert.equal((await wentDown({ previous: 'v1.0.0', names: both, cwd })).length, 1);
    commit('lowered');
    assert.equal((await wentDown({ previous: 'v1.0.0', names: both, cwd })).length, 1);
});

test('a version no server can read is a fault whatever came before', async t => {
    const { cwd, write } = released(t);
    write('New', { id: 'new', version: '1.2.3.4' });
    const faults = await wentDown({ previous: 'v1.0.0', names: '["New"]', cwd });
    assert.match(faults[0], /extensions\/New is at version "1\.2\.3\.4"/);
});

test('with no previous release there is nothing to be below', async t => {
    const { cwd } = released(t);
    assert.deepEqual(await wentDown({ previous: '', names: both, cwd }), []);
});

// An empty answer here would pass every extension, so it has to be an error.
test('a previous tag that is not there is an error, not a pass', async t => {
    const { cwd } = released(t);
    await assert.rejects(wentDown({ previous: 'v0.9.0', names: both, cwd }), /v0\.9\.0 names no commit here/);
});

test('a manifest the previous release could not have read is skipped, not fatal', async t => {
    const repo = repository(t);
    repo.write('AI', '{ not json');
    repo.write('Roadmap', { id: 'roadmap', version: '1.4.2' });
    repo.commit('release');
    repo.git('tag', 'v1.0.0');
    repo.write('AI', { id: 'mcp', version: '0.0.1' });
    repo.write('Roadmap', { id: 'roadmap', version: '1.4.1' });

    const faults = await wentDown({ previous: 'v1.0.0', names: both, cwd: repo.cwd });
    assert.equal(faults.length, 1);
    assert.match(faults[0], /extensions\/Roadmap/);
});

test('only extension.json in its own project folder is an extension manifest', t => {
    const repo = released(t);
    fs.mkdirSync(path.join(repo.cwd, 'extensions', 'AI', 'Solo.AI.Tests'), { recursive: true });
    fs.writeFileSync(path.join(repo.cwd, 'extensions', 'AI', 'Solo.AI.Tests', 'extension.json'),
        JSON.stringify({ id: 'mcp', version: '99.0.0' }));
    repo.commit('a fixture');
    repo.git('tag', 'v1.1.0');
    assert.equal(versionsAt('v1.1.0', repo.cwd).get('mcp').version, '1.10.0');
});

// What the release job is handed as its baseline: the previous release's
// manifest, with entries from whichever release last rebuilt each extension.
function manifest(cwd, extensions) {
    const file = path.join(cwd, 'baseline.json');
    fs.writeFileSync(file, JSON.stringify({ schema: 1, release: 'v1.0.0', extensions }));
    return file;
}

const published = [
    { id: 'mcp', version: '1.10.0', release: 'v1.0.0' },
    { id: 'roadmap', version: '1.4.2', release: 'v0.9.0' },
];

test('against the manifest, a rebuilt extension below its entry is a fault', async t => {
    const { cwd, write } = released(t);
    const baseline = manifest(cwd, published);
    assert.deepEqual(await belowManifest({ baseline, tag: 'v1.1.0', rebuilt: both, cwd }), []);

    write('Roadmap', { id: 'roadmap', version: '1.4.1' });
    const faults = await belowManifest({ baseline, tag: 'v1.1.0', rebuilt: both, cwd });
    assert.equal(faults.length, 1);
    assert.match(faults[0], /extensions\/Roadmap \(roadmap\) is at 1\.4\.1, below the 1\.4\.2 that v0\.9\.0 offers/);
});

// The case the tag alone cannot see: what was published is above what the
// tag's sources say, and the new version sits between the two.
test('the manifest is believed over the tag when they disagree', async t => {
    const { cwd, write } = released(t);
    const baseline = manifest(cwd, [{ id: 'mcp', version: '1.11.0', release: 'v1.0.0' }]);
    write('AI', { id: 'mcp', version: '1.10.5' });

    assert.deepEqual(await wentDown({ previous: 'v1.0.0', names: both, cwd }), []);
    assert.equal((await belowManifest({ baseline, tag: 'v1.1.0', rebuilt: both, cwd })).length, 1);
});

test('every fault against the manifest is reported, not only the first', async t => {
    const { cwd, write } = released(t);
    const baseline = manifest(cwd, published);
    write('AI', { id: 'mcp', version: '1.0.0' });
    write('Roadmap', { id: 'roadmap', version: '1.0.0' });
    assert.equal((await belowManifest({ baseline, tag: 'v1.1.0', rebuilt: both, cwd })).length, 2);
});

// These are the release job's own rules (`progress`), so that this passes
// exactly what it would pass: an entry that is only carried forward is not
// compared, and neither is one an earlier run of this same tag wrote.
test('only what the release rebuilds is compared, and not with its own entry', async t => {
    const { cwd, write } = released(t);
    write('AI', { id: 'mcp', version: '1.0.0' });

    const baseline = manifest(cwd, published);
    assert.deepEqual(await belowManifest({ baseline, tag: 'v1.1.0', rebuilt: '["Roadmap"]', cwd }), []);
    assert.deepEqual(await belowManifest({ baseline, tag: 'v1.1.0', rebuilt: '[]', cwd }), []);
    assert.deepEqual(await belowManifest({ baseline, tag: 'v1.0.0', rebuilt: both, cwd }), []);
    assert.deepEqual(await belowManifest({ baseline: manifest(cwd, undefined), tag: 'v1.1.0', rebuilt: both, cwd }), []);
});

test('a manifest that cannot be read is an error, not a pass', async t => {
    const { cwd } = released(t);
    fs.writeFileSync(path.join(cwd, 'broken.json'), '{');
    await assert.rejects(belowManifest({ baseline: path.join(cwd, 'broken.json'), tag: 'v1.1.0', rebuilt: both, cwd }));
    await assert.rejects(belowManifest({ baseline: path.join(cwd, 'absent.json'), tag: 'v1.1.0', rebuilt: both, cwd }));
});

test('the extensions have to be a list of folders', async t => {
    const { cwd } = released(t);
    for (const names of ['', '[]', '"AI"', '["../AI"]', '[1]']) {
        await assert.rejects(wentDown({ previous: 'v1.0.0', names, cwd }), /extensions/, names);
    }
});

test('run as a command it fails the job and says which extension', t => {
    const { cwd, write } = released(t);
    const run = (...args) => {
        try {
            return { code: 0, out: execFileSync('node', [script, ...args], { cwd, encoding: 'utf8', stdio: ['ignore', 'pipe', 'pipe'] }) };
        } catch (error) {
            return { code: error.status, out: error.stderr };
        }
    };

    assert.deepEqual(run('v1.0.0', both), { code: 0, out: "No extension's version is below what v1.0.0 published.\n" });
    assert.equal(run('', both).code, 0);

    write('AI', { id: 'mcp', version: '1.9.0' });
    const lowered = run('v1.0.0', both);
    assert.equal(lowered.code, 1);
    assert.match(lowered.out, /^::error::extensions\/AI \(mcp\) is at 1\.9\.0, below the 1\.10\.0 of v1\.0\.0\./);

    assert.equal(run('v0.9.0', both).code, 1);
    assert.equal(run('v1.0.0').code, 1);
});

test('given the manifest too, the command makes both comparisons', t => {
    const { cwd, write } = released(t);
    const baseline = manifest(cwd, [{ id: 'mcp', version: '1.11.0', release: 'v1.0.0' }]);
    const run = (...args) => {
        try {
            return { code: 0, out: execFileSync('node', [script, ...args], { cwd, encoding: 'utf8', stdio: ['ignore', 'pipe', 'pipe'] }) };
        } catch (error) {
            return { code: error.status, out: error.stderr };
        }
    };
    const release = ['--baseline', baseline, '--tag', 'v1.1.0', '--rebuilt'];

    // Above the tag's 1.10.0 and below the manifest's 1.11.0.
    write('AI', { id: 'mcp', version: '1.10.5' });
    assert.equal(run('v1.0.0', both).code, 0);
    const lowered = run('v1.0.0', both, ...release, '["AI"]');
    assert.equal(lowered.code, 1);
    assert.match(lowered.out, /^::error::extensions\/AI \(mcp\) is at 1\.10\.5, below the 1\.11\.0 that v1\.0\.0 offers/);

    write('AI', { id: 'mcp', version: '1.11.1' });
    const passed = run('v1.0.0', both, ...release, '["AI"]');
    assert.equal(passed.code, 0);
    assert.match(passed.out, /Nor is any that v1\.1\.0 rebuilds below the manifest it is merged over\./);

    // Half of the three, or a word that is none of them, is a mistake in the
    // workflow, and must not read as "no manifest to compare with".
    assert.equal(run('v1.0.0', both, '--baseline', baseline).code, 1);
    assert.equal(run('v1.0.0', both, '--manifest', baseline, '--tag', 'v1.1.0', '--rebuilt', '[]').code, 1);
    assert.equal(run('v1.0.0', both, '--baseline', baseline, '--tag', 'v1.1.0', '--rebuilt').code, 1);
});
