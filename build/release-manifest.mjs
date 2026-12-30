// `release-manifest.json`, the machine-readable description of a release.
//
// A release train rebuilds only what changed, so a release's own assets are an
// incomplete picture of the product: release N may hold new extension packages
// while the current installers and image still live in release N-2. The
// manifest closes that gap. The newest release's manifest always describes
// every component at its current version, and every entry names the release
// whose assets it points at — so an entry carried forward keeps working.
//
// That makes one file the update feed for all three updaters:
//
//   * the server compares `server.version` with its own and notifies;
//   * the extension host compares `extensions[].version` with what is installed
//     and downloads `extensions[].url`;
//   * the desktop shell reads `desktop.channels`, which are the
//     electron-updater channel files (see build/updater-feed.mjs).
//
// A third-party extension publishes the same shape on its own GitHub release,
// with only an `extensions` entry, so the host reads one format either way.
//
// Both release workflows merge into this file, serialised by a shared
// concurrency group. Whichever runs first seeds the manifest from the previous
// release, so neither has to run for the other to produce a complete one.
//
//   node build/release-manifest.mjs --out release-manifest.json \
//     --tag v1.18.0 --version 1.18.0 --prerelease false \
//     --base https://github.com/owner/repo/releases/download/v1.18.0/ \
//     --baseline previous/release-manifest.json \
//     --packages artifacts --fragment server.json
//
// `--packages` describes every `solo-*.zip` in a directory as an extension
// entry, which is what the release job holds: only the extensions that changed
// were downloaded into it. `--package-label` is the word the workflow added to
// their names, when it added one. `--fragment` adds a prepared entry — the
// server's, or the desktop's from build/updater-feed.mjs.
//
// `--sources extensions --names '["AI","Roadmap"]'` names the extensions the
// repository holds now, as build/release-inputs.sh found them. An entry carried
// forward for one that is not among them leaves the manifest, and the run says
// so. Without the two, every carried entry stays, which is what the desktop's
// run wants: it knows nothing of the extensions.
import fs from 'node:fs/promises';
import { inflateRawSync } from 'node:zlib';
import { releaseAsset, releaseDirectory, sha512 } from './release-asset.mjs';

// Same ceiling as ExtensionPackageLoader. Only extension.json needs to be expanded here.
const maxPackageBytes = 64 * 1024 * 1024;
const maxManifestBytes = 1024 * 1024;

export const SCHEMA = 1;

// What ExtensionPackageLoader.Validate accepts for the two fields a package is
// named by and an entry is keyed by, checked again here because they are about
// to become a download URL and a key in the manifest. This is not what decides
// that a package can be installed. build/pack-extension.sh decides that, when
// it makes the package, by putting it to the host's own loader and version
// parser (tests/Solo.Extension.PackageCheck); a package that reaches this file
// has been through it. The test for this file holds the two patterns to the
// loader's.
export const idShape = /^[a-z0-9][a-z0-9-]{0,63}$/;
export const versionShape = /^[A-Za-z0-9][A-Za-z0-9.+-]{0,31}$/;
const loadableId = id => typeof id === 'string' && idShape.test(id);
const loadableVersion = version => typeof version === 'string' && versionShape.test(version) && !version.includes('..');

async function readJson(file) {
    return JSON.parse(await fs.readFile(file, 'utf8'));
}

// Merges a fragment over a baseline. `server`, `desktop` and `contract` are
// whole-component entries: a run that rebuilt one replaces it outright, and one
// that did not leaves the carried-forward entry alone. Extensions merge by id
// for the same reason — a release that rebuilt one extension must not drop the
// other three from the manifest.
export function merge(baseline, fragment) {
    const merged = { ...baseline };
    for (const key of ['server', 'desktop', 'contract']) {
        if (fragment[key] != null) merged[key] = fragment[key];
    }
    if (fragment.extensions != null) {
        const byId = new Map((baseline.extensions ?? []).map(entry => [entry.id, entry]));
        for (const entry of fragment.extensions) byId.set(entry.id, entry);
        merged.extensions = [...byId.values()].sort((a, b) => a.id.localeCompare(b.id));
    }
    return merged;
}

// The ids of the extensions the repository holds: each folder named has its
// manifest at Solo.<Name>/extension.json, and the id is in it. An entry is
// keyed by that id, not by the folder (extensions/AI is `mcp`). A list that is
// empty or not a list of folder names, and a manifest that cannot be read or
// gives no id, are errors: an id left out here is an entry taken out below.
// So are two folders with one id, which build/release-inputs.sh refuses first:
// their packages have one name, and the manifest one entry for the two.
export async function extensionIds({ sources, names }) {
    let list;
    try {
        list = JSON.parse(names);
    } catch {
        throw new Error(`--names is not a JSON list: ${names}`);
    }
    if (!Array.isArray(list) || list.length === 0
        || !list.every(name => typeof name === 'string' && /^[A-Za-z0-9._-]+$/.test(name))) {
        throw new Error(`--names has to be a list of one or more extension folders: ${names}`);
    }
    const folders = new Map();
    for (const name of list) {
        const file = `${sources}/${name}/Solo.${name}/extension.json`;
        const { id } = await readJson(file);
        if (!loadableId(id)) throw new Error(`${file} has no id the loader accepts; it gives ${JSON.stringify(id)}.`);
        if (folders.has(id)) throw new Error(`${sources}/${folders.get(id)}/ and ${sources}/${name}/ both have the id ${id}.`);
        folders.set(id, name);
    }
    return new Set(folders.keys());
}

// Takes out the entries of extensions the repository no longer holds. The
// carry-forward has no other end: an extension deleted from extensions/ is
// simply never rebuilt, so its last entry would be handed on from release to
// release, and every manifest would go on describing it as part of the
// product. An entry this release made itself cannot be for an extension that
// is gone, so that is an error and not something to tidy away.
export function retire(manifest, ids, tag) {
    const kept = [], retired = [];
    for (const entry of manifest.extensions ?? []) {
        if (ids.has(entry.id)) {
            kept.push(entry);
        } else if (entry.release === tag) {
            throw new Error(`This release packaged ${entry.id}, which is none of the extensions it was told of.`);
        } else {
            retired.push(entry);
        }
    }
    return { manifest: manifest.extensions ? { ...manifest, extensions: kept } : manifest, retired };
}

// An extension package is a zip with its extension.json at the root, so the
// manifest entry is read out of the package itself rather than restated in the
// workflow. Keeping the compatibility ranges here lets an updater refuse an
// extension version the running server could not load.
//
// The file's name is checked against what is inside it. build/pack-extension.sh
// names a package solo-<id>-<version>.zip from the same manifest, and
// build/release-inputs.sh has refused two extensions that would share that
// name; this is the last place where the packages themselves are in hand. A
// name that is not its manifest's, or two packages with one id, means one
// package stands where another should, and the entries below would be merged
// by id with the later simply taking the earlier's place. `label` is what the
// workflow added to each name for an agent's preview (solo-<id>-<version>-<label>.zip).
export async function describeExtensions({ dir, tag, base, names, label }) {
    const baseUrl = releaseDirectory(base);
    const entries = [];
    const packages = new Map();
    for (const name of names) {
        const { file, size, url } = await releaseAsset(dir, name, baseUrl);
        if (size > maxPackageBytes) throw new Error(`${name} exceeds the extension package limit.`);
        const manifest = await readZipEntry(file, 'extension.json');
        const { id, version, soloApiVersion, soloClientVersion } = JSON.parse(manifest);
        if (!loadableId(id) || !loadableVersion(version)) {
            throw new Error(`The extension.json in ${name} has to give an id and a version the loader accepts; it gives ${JSON.stringify(id)} and ${JSON.stringify(version)}.`);
        }
        const expected = `solo-${id}-${version}${label ? `-${label}` : ''}.zip`;
        if (name !== expected) {
            throw new Error(`${name} holds ${id} ${version}, whose package is ${expected}.`);
        }
        if (packages.has(id)) {
            throw new Error(`${packages.get(id)} and ${name} are both ${id}; a release holds one package of an extension.`);
        }
        packages.set(id, name);
        entries.push({
            id,
            version,
            release: tag,
            asset: name,
            url,
            size,
            sha512: await sha512(file),
            ...(soloApiVersion ? { soloApiVersion } : {}),
            ...(soloClientVersion ? { soloClientVersion } : {}),
        });
    }
    return entries;
}

// A stored or deflated entry from a zip's central directory. Small enough to do
// here rather than take a dependency on an archive library in the release job.
async function readZipEntry(file, wanted) {
    const buffer = await fs.readFile(file);
    const end = buffer.lastIndexOf(Buffer.from('PK\x05\x06', 'latin1'));
    if (end < 0) throw new Error(`${file} is not a zip.`);
    let offset = buffer.readUInt32LE(end + 16);
    const count = buffer.readUInt16LE(end + 10);
    for (let i = 0; i < count; i++) {
        const method = buffer.readUInt16LE(offset + 10);
        const compressed = buffer.readUInt32LE(offset + 20);
        const nameLength = buffer.readUInt16LE(offset + 28);
        const extraLength = buffer.readUInt16LE(offset + 30);
        const commentLength = buffer.readUInt16LE(offset + 32);
        const localOffset = buffer.readUInt32LE(offset + 42);
        const name = buffer.toString('utf8', offset + 46, offset + 46 + nameLength);
        if (name === wanted) {
            // The local header repeats the name and extra fields, whose lengths
            // can differ from the central directory's.
            const localNameLength = buffer.readUInt16LE(localOffset + 26);
            const localExtraLength = buffer.readUInt16LE(localOffset + 28);
            const start = localOffset + 30 + localNameLength + localExtraLength;
            const data = buffer.subarray(start, start + compressed);
            const expected = buffer.readUInt32LE(offset + 24);
            if (expected > maxManifestBytes) throw new Error(`${wanted} exceeds the manifest size limit.`);
            if (method !== 0 && method !== 8) throw new Error(`Unsupported compression for ${wanted}.`);
            const bytes = method === 0 ? data : inflateRawSync(data, { maxOutputLength: maxManifestBytes });
            if (bytes.length !== expected) throw new Error(`Invalid size for ${wanted}.`);
            return bytes.toString('utf8');
        }
        offset += 46 + nameLength + extraLength + commentLength;
    }
    throw new Error(`${file} has no ${wanted}.`);
}

async function main(argv) {
    const args = { fragment: [] };
    for (let i = 0; i < argv.length; i += 2) {
        const key = argv[i].replace(/^--/, '');
        if (key === 'fragment') args.fragment.push(argv[i + 1]);
        else args[key] = argv[i + 1];
    }
    for (const required of ['out', 'tag', 'version']) {
        if (!args[required]) throw new Error(`Missing --${required}.`);
    }

    // The baseline is the manifest already on this release if the other
    // workflow got here first, else the previous release's, else nothing. The
    // caller resolves which, and passes an absent path for a first release.
    let manifest = args.baseline ? await readJson(args.baseline) : {};
    for (const fragment of args.fragment) {
        manifest = merge(manifest, await readJson(fragment));
    }

    if (args.packages) {
        if (!args.base) throw new Error('--packages needs --base to build each download URL.');
        // A server-only build may have no artifacts directory.
        const files = await fs.readdir(args.packages).catch(error => {
            if (error.code === 'ENOENT') return [];
            throw error;
        });
        const names = files.filter(name => name.startsWith('solo-') && name.endsWith('.zip')).sort();
        if (names.length > 0) {
            manifest = merge(manifest, {
                extensions: await describeExtensions({
                    dir: args.packages, tag: args.tag, base: args.base, names, label: args['package-label'],
                }),
            });
        }
    }

    if (args.sources || args.names) {
        if (!args.sources || !args.names) throw new Error('--sources and --names go together.');
        const ids = await extensionIds({ sources: args.sources, names: args.names });
        const result = retire(manifest, ids, args.tag);
        manifest = result.manifest;
        for (const entry of result.retired) {
            console.log(`::notice::${entry.id} is no longer under ${args.sources}/, so its entry (${entry.version}, from ${entry.release}) leaves the manifest.`);
        }
    }

    // Always this release's own, whatever a carried-forward baseline said.
    manifest.schema = SCHEMA;
    manifest.release = {
        tag: args.tag,
        version: args.version,
        prerelease: args.prerelease === 'true',
        published: new Date().toISOString(),
    };

    const ordered = {
        schema: manifest.schema,
        release: manifest.release,
        ...(manifest.server ? { server: manifest.server } : {}),
        ...(manifest.desktop ? { desktop: manifest.desktop } : {}),
        ...(manifest.extensions ? { extensions: manifest.extensions } : {}),
        ...(manifest.contract ? { contract: manifest.contract } : {}),
    };
    await fs.writeFile(args.out, JSON.stringify(ordered, null, 2) + '\n');
    console.log(JSON.stringify(ordered, null, 2));
}

if (process.argv[1] && import.meta.url === new URL(`file://${process.argv[1]}`).href) {
    main(process.argv.slice(2)).catch(error => {
        console.error(`::error::${error.message}`);
        process.exit(1);
    });
}
