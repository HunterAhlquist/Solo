// Whether any extension's version is below the one the previous release
// published, asked before anything is built.
//
//   node build/extension-versions.mjs <previous tag> '<extensions>'
//
// <previous tag> is the release a tag is measured against, as ci.yml works it
// out; empty when there is none. <extensions> is the `extensions` list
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
// starts. It runs on pull requests too, which is the earliest it can be said.
//
// The previous versions are read from the manifests at the previous tag, by
// id and not by folder, so a folder that was renamed is still the same
// extension. An extension the previous release did not have has nothing to be
// below. The same version as before is not a fault and is not mentioned here:
// the release says so in a notice when it replaces the entry (see `progress`
// in build/release-manifest.mjs).
import { execFileSync } from 'node:child_process';
import fs from 'node:fs/promises';
import path from 'node:path';
import { isNewer, readVersion } from './release-manifest.mjs';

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

// The faults, in words for the run's log. Empty when no version went down.
export async function wentDown({ previous, names, cwd }) {
    let list;
    try {
        list = JSON.parse(names);
    } catch {
        throw new Error(`The extensions are not a JSON list: ${names}`.replace(/\.$/, ''));
    }
    if (!Array.isArray(list) || list.length === 0
        || !list.every(name => typeof name === 'string' && /^[A-Za-z0-9._-]+$/.test(name))) {
        throw new Error(`The extensions have to be a list of one or more folders: ${names}`);
    }
    if (!previous) return [];

    const before = versionsAt(previous, cwd);
    const faults = [];
    for (const name of list) {
        const file = path.join(cwd, 'extensions', name, `Solo.${name}`, 'extension.json');
        const { id, version } = JSON.parse(await fs.readFile(file, 'utf8'));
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

if (process.argv[1] && import.meta.url === new URL(`file://${process.argv[1]}`).href) {
    const [previous = '', names = ''] = process.argv.slice(2);
    try {
        const faults = await wentDown({ previous, names, cwd: process.cwd() });
        for (const fault of faults) console.error(`::error::${fault}.`);
        if (faults.length > 0) process.exit(1);
        console.log(previous
            ? `No extension's version is below what ${previous} published.`
            : 'No previous release, so no version to be below.');
    } catch (error) {
        console.error(`::error::${error.message}.`);
        process.exit(1);
    }
}
