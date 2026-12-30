// Whether any extension's version is below the one the previous release
// published, asked before anything is built.
//
//   node build/extension-versions.mjs <previous tag> '<extensions>'
//       [--baseline <manifest> --tag <tag>]
//
// build/extension-version-gate.sh is what a workflow runs; it finds the
// arguments and calls this. <previous tag> is the release a tag is measured
// against, empty when there is none. <extensions> is the `extensions` list
// build/release-inputs.sh prints, a JSON array of folder names under
// extensions/.
//
// A server is offered a package only when its version is above the one it
// runs, so a version that went down is a package no server would take, and a
// manifest that offers less than the one before it. build/release-manifest.mjs
// refuses that when it assembles the release, but by then the image has been
// pushed: the release would be half made, with a registry holding a version
// that no release describes. This is the same question asked in the first job,
// the one every other job waits for, so that a release with this fault never
// starts.
//
// It is asked of two things, because one of them is not there on every run:
//
//   * the manifests at the previous tag, on every run. That needs nothing but
//     the checkout, so it is what a pull request gets, and it is the earliest
//     the fault can be said. They are matched by id and not by folder, so a
//     folder that was renamed is still the same extension.
//   * with --baseline, the manifest the release would be merged over: the file
//     build/release-baseline.sh finds, which is the one the release job will
//     find. This is the release job's own comparison (`progress` in
//     build/release-manifest.mjs), made with the same function over the same
//     file. A tag gets both. The first is only as good as the tag agreeing
//     with what was published from it; the second cannot pass what the
//     release job would then refuse.
//
// The release job compares only the packages it rebuilt. This compares every
// extension, which asks no more of a repository whose sources agree with what
// it published, and needs nobody to say which ones a release rebuilds: an
// extension that is not rebuilt has the manifest it was published from. One
// that sits below its published entry all the same would stop the release
// that next rebuilt it, so it is said at this one.
//
// An extension the previous release did not have has nothing to be below. The
// same version as before is not a fault and is not mentioned here: the release
// says so in a notice when it replaces the entry.
import { execFileSync } from 'node:child_process';
import fs from 'node:fs/promises';
import path from 'node:path';
import { isNewer, progress, readVersion } from './release-manifest.mjs';

const manifestPath = /^extensions\/([^/]+)\/Solo\.\1\/extension\.json$/;

function git(cwd, ...args) {
    return execFileSync('git', args, { cwd, encoding: 'utf8', maxBuffer: 64 * 1024 * 1024 });
}

// id → { version, folder } for every extension at `tag`. git failing is an
// error, not an empty answer: an empty answer would pass every extension.
export function versionsAt(tag, cwd) {
    // The tag has to name a commit. Without this, a tag that does not exist
    // would be told apart from one with no extensions only by git's wording.
    try {
        git(cwd, 'rev-parse', '--verify', '--quiet', `${tag}^{commit}`);
    } catch {
        throw new Error(`${tag} names no commit here, so there is nothing to compare the versions with. A checkout without its tags (fetch-depth: 0 brings them) is the usual cause`);
    }
    const found = new Map();
    const files = git(cwd, '-c', 'core.quotePath=false', 'ls-tree', '-r', '--name-only', tag, '--', 'extensions');
    for (const file of files.split('\n')) {
        const match = manifestPath.exec(file);
        if (!match) continue;
        let manifest;
        try {
            manifest = JSON.parse(git(cwd, 'show', `${tag}:${file}`));
        } catch (error) {
            if (!(error instanceof SyntaxError)) throw error;
            // Not this run's to fix, and nothing can be measured against it.
            console.log(`::notice::${file} at ${tag} is not JSON, so nothing is compared with it.`);
            continue;
        }
        if (typeof manifest?.id === 'string' && typeof manifest.version === 'string') {
            found.set(manifest.id, { version: manifest.version, folder: match[1] });
        }
    }
    return found;
}

function folders(names) {
    let list;
    try {
        list = JSON.parse(names);
    } catch {
        throw new Error(`The extensions are not a JSON list: ${names}`);
    }
    if (!Array.isArray(list) || !list.every(name => typeof name === 'string' && /^[A-Za-z0-9._-]+$/.test(name))) {
        throw new Error(`The extensions have to be a list of folders: ${names}`);
    }
    return list;
}

async function current(name, cwd) {
    const file = path.join(cwd, 'extensions', name, `Solo.${name}`, 'extension.json');
    const { id, version } = JSON.parse(await fs.readFile(file, 'utf8'));
    return { id, version };
}

// The faults, in words for the run's log. Empty when no version went down.
export async function wentDown({ previous, names, cwd }) {
    const list = folders(names);
    if (list.length === 0) throw new Error(`The extensions have to be a list of one or more folders: ${names}`);
    if (!previous) return [];

    const before = versionsAt(previous, cwd);
    const faults = [];
    for (const name of list) {
        const { id, version } = await current(name, cwd);
        if (readVersion(version) === null) {
            faults.push(`extensions/${name} is at version ${JSON.stringify(version)}, which no server can read to offer it`);
            continue;
        }
        const was = before.get(id);
        if (was && isNewer(was.version, version)) {
            faults.push(`extensions/${name} (${id}) is at ${version}, below the ${was.version} of ${previous}. No server that has it would be offered this, so raise the version in its extension.json`);
        }
    }
    return faults;
}

// The same, against the manifest a release would be merged over. Each
// extension is asked on its own, so that every fault is reported and not only
// the first `progress` throws at.
export async function belowManifest({ baseline, tag, names, cwd }) {
    const manifest = JSON.parse(await fs.readFile(baseline, 'utf8'));
    const faults = [];
    for (const name of folders(names)) {
        const entry = await current(name, cwd);
        try {
            progress(manifest, [entry], tag);
        } catch {
            // Its own words are for a package that has been made. This is
            // before that, so the same fault is put as what to change.
            const before = manifest.extensions.find(old => old.id === entry.id);
            faults.push(`extensions/${name} (${entry.id}) is at ${entry.version}, below the ${before.version} that ${before.release} offers in the manifest ${tag} is merged over. No server that has it would be offered this, so raise the version in its extension.json`);
        }
    }
    return faults;
}

function options(rest) {
    const known = ['--baseline', '--tag'];
    const found = {};
    for (let i = 0; i < rest.length; i += 2) {
        if (!known.includes(rest[i]) || rest[i + 1] === undefined) {
            throw new Error(`Usage: extension-versions.mjs <previous tag> '<extensions>' [--baseline <manifest> --tag <tag>]`);
        }
        found[rest[i].slice(2)] = rest[i + 1];
    }
    const given = known.filter(name => found[name.slice(2)] !== undefined).length;
    if (given !== 0 && given !== known.length) {
        throw new Error('--baseline and --tag go together: the manifest, and the tag being released over it');
    }
    return given === 0 ? null : found;
}

if (process.argv[1] && import.meta.url === new URL(`file://${process.argv[1]}`).href) {
    const [previous = '', names = '', ...rest] = process.argv.slice(2);
    try {
        const release = options(rest);
        const cwd = process.cwd();
        const faults = await wentDown({ previous, names, cwd });
        if (release) faults.push(...await belowManifest({ ...release, names, cwd }));
        for (const fault of faults) console.error(`::error::${fault}.`);
        if (faults.length > 0) process.exit(1);
        console.log(previous
            ? `No extension's version is below what ${previous} published.`
            : 'No previous release, so no version to be below.');
        if (release) console.log(`Nor is any below the manifest ${release.tag} is merged over.`);
    } catch (error) {
        console.error(`::error::${error.message.replace(/\.$/, '')}.`);
        process.exit(1);
    }
}
