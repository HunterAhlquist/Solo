import { sketchStrokes } from '../sketch/objects.js';
import { unzipSync, zipSync } from 'fflate';
import { parser } from '@lezer/markdown';
import * as Y from 'yjs';
import { decode, encode } from '../sync/protocol.js';
import { embeds, normalizePath, resolvePath, imageTargets, mediaType } from '../media/vault-paths.js';
import { openArt } from '../offline/art.js';
import { pageSize, paint } from '../sketch/render.js';
import { loadFont } from '../sketch/font.js';

const encoder = new TextEncoder();
const decoder = new TextDecoder('utf-8', { fatal: true, ignoreBOM: true });
const imageType = path => /\.(png|jpe?g|webp|gif)$/i.test(path);
// Match ImportController so an unsupported note doesn't reject its entire batch.
const maxPathLength = 1024;
const maxFolderDepth = 64;
const maxNoteBytes = 1048576;
const maxImageBytes = 25 * 1024 * 1024;
const maxExpandedBytes = 256 * 1024 * 1024;
const maxExportBytes = 512 * 1024 * 1024;
const metadata = new Set([
    '__macosx',
    '.ds_store',
    '.appledouble',
    '.spotlight-v100',
    '.trashes',
    '.fseventsd',
    '.temporaryitems',
    '.obsidian',
    '.git',
    '.svn',
    '.hg',
    'thumbs.db',
    'desktop.ini',
]);

function tooLarge() {
    return new Error('Export exceeds the 512 MB browser memory limit.');
}

function imageExtension(bytes) {
    if (bytes[0] === 0xff && bytes[1] === 0xd8) return '.jpg';
    if (bytes[0] === 0x52 && bytes[1] === 0x49 && bytes[8] === 0x57) return '.webp';
    if (bytes[0] === 0x47 && bytes[1] === 0x49) return '.gif';
    return '.png';
}

function imageMimeType(path) {
    if (/\.png$/i.test(path)) return 'image/png';
    if (/\.jpe?g$/i.test(path)) return 'image/jpeg';
    if (/\.gif$/i.test(path)) return 'image/gif';
    return 'image/webp';
}

export function inspectZip(bytes, existing = []) {
    const skipped = [];
    const seen = new Set();
    const videoFiles = new Set();
    const missingVideos = new Set();
    let expanded = 0;

    const files = unzipSync(bytes, {
        filter: file => {
            if (file.name.endsWith('/')) {
                return false;
            }
            const path = normalizePath(file.name);
            const omit = reason => {
                skipped.push(`${file.name}: ${reason}`);
                return false;
            };
            if (!path || file.name.split(/[\\/]/).includes('..')) {
                return omit('invalid path');
            }
            if (path.split('/').some(part => part.startsWith('._') || metadata.has(part.toLowerCase()))) {
                return false;
            }
            if (seen.has(path)) {
                throw new Error(`Duplicate zip path: ${path}`);
            }
            seen.add(path);

            if (mediaType(path) === 'video') {
                videoFiles.add(path);
                return omit('video skipped; video import is not supported yet');
            }
            if (/\.(canvas|excalidraw)(\.md)?$/i.test(path)) {
                return omit('unsupported canvas or Excalidraw content');
            }
            const isMarkdown = /\.md$/i.test(path);
            if (!isMarkdown && !imageType(path)) {
                return omit('not a markdown note or supported raster image');
            }
            if (path.length > maxPathLength) {
                return omit('path exceeds the import length limit');
            }
            if (isMarkdown && path.split('/').length > maxFolderDepth + 1) {
                return omit('too many nested folders');
            }
            if (file.originalSize > (isMarkdown ? maxNoteBytes : maxImageBytes)) {
                return omit('file exceeds the import size limit');
            }

            expanded += file.originalSize;
            if (expanded > maxExpandedBytes) {
                throw new Error('Expanded import exceeds 256 MB. Split the vault into smaller zips.');
            }
            return true;
        },
    });

    const normalized = new Map(Object.entries(files).map(([path, data]) => [normalizePath(path), data]));
    const imagePaths = [...normalized.keys()].filter(imageType);
    const notes = [];
    const wanted = new Set();

    for (const [path, data] of normalized) {
        if (!/\.md$/i.test(path)) {
            continue;
        }
        const parts = path.split('/');
        const names = parts.slice(0, -1).concat(parts.at(-1).slice(0, -3));
        const hasInvalidName = names.some(
            name => !name.trim() || name !== name.trim() || name.length > 200 ||
                /[\x00-\x1f\\/:#\[\]|]/.test(name) || name === '.' || name === '..'
        );
        if (hasInvalidName) {
            skipped.push(`${path}: unsupported file or folder name`);
            continue;
        }

        let markdown;
        try {
            markdown = decoder.decode(data);
        } catch {
            skipped.push(`${path}: note is not UTF-8`);
            continue;
        }

        notes.push({ path, markdown });
        for (const target of imageTargets(markdown)) {
            const kind = mediaType(target);
            if (kind === 'sketch') {
                continue;
            }
            if (kind === 'video') {
                if (!resolvePath([...videoFiles], target, path)) {
                    missingVideos.add(`${path}: video embed skipped (${target})`);
                }
                continue;
            }
            if (kind !== 'image') {
                skipped.push(`${path}: unsupported attachment (${target})`);
                continue;
            }
            const resolved = resolvePath(imagePaths, target, path);
            if (resolved) {
                wanted.add(resolved);
            } else {
                skipped.push(`${path}: image missing or ambiguous (${target})`);
            }
        }
    }

    const images = [...wanted].map(path => ({ path, bytes: normalized.get(path) }));
    for (const path of normalized.keys()) {
        if (imageType(path) && !wanted.has(path)) {
            skipped.push(`${path}: not embedded by an imported note`);
        }
    }

    const conflicts = notes
        .map(n => n.path)
        .concat(images.map(i => i.path))
        .filter(path => existing.includes(path));
    skipped.push(...missingVideos);

    return { notes, images, skipped, conflicts, videos: videoFiles.size + missingVideos.size };
}

export function batches(notes) {
    const result = [];
    let current = [];
    for (const note of notes) {
        const next = current.concat(note);
        if (current.length && (next.length > 100 || encoder.encode(JSON.stringify({ notes: next })).length > 5 * 1024 * 1024)) {
            result.push(current);
            current = [];
        }
        current.push(note);
    }
    if (current.length) {
        result.push(current);
    }
    return result;
}

export function markdownFromState(state) {
    if (!state.updates.length) {
        return state.seedMarkdown ?? '';
    }
    const doc = new Y.Doc();
    try {
        for (const update of state.updates) {
            Y.applyUpdate(doc, typeof update.data === 'string' ? decode(update.data) : update.data);
        }
        return doc.getText('markdown').toString();
    } finally {
        doc.destroy();
    }
}

export function exportSketch(markdown, sketch, notePath = '') {
    const path = `${sketch.path}.png`;
    const tree = parser.parse(markdown);
    markdown = markdown.replace(
        /!\[\[([^\]]+)\]\]|!\[[^\]]*\]\((?:<([^>]+)>|([^\s)]+))(?:\s+"[^"]*")?\)/g,
        (raw, wiki, angled, plain, offset) => {
            for (let node = tree.resolveInner(offset, 1); node; node = node.parent) {
                if (/^(FencedCode|CodeBlock|InlineCode)$/.test(node.name)) {
                    return raw;
                }
            }
            const target = (wiki ?? angled ?? plain).split('|')[0];
            let decoded;
            try {
                decoded = decodeURIComponent(target);
            } catch {
                return raw;
            }
            if (decoded !== sketch.path && decoded !== `${sketch.name}.sketch`) {
                return raw;
            }
            const replacement = wiki ? path : '../'.repeat(Math.max(0, notePath.split('/').length - 1)) + path;
            return raw.replace(target, replacement);
        }
    );
    return { path, markdown };
}

export function zipNames(taken) {
    const used = new Set([...taken].map(path => path.toLowerCase()));
    return (folder, title, extension) => {
        // Strip characters Windows refuses in filenames.
        const name = title.replace(/[*?"<>]/g, '-');
        let path = `${folder}${name}${extension}`;
        let suffix = 2;
        while (used.has(path.toLowerCase())) {
            path = `${folder}${name} ${suffix}${extension}`;
            suffix++;
        }
        used.add(path.toLowerCase());
        return path;
    };
}

export function exportArt(markdown, files, notePath = '') {
    const paths = [...files.keys()];
    const up = '../'.repeat(Math.max(0, notePath.split('/').length - 1));
    for (const { raw, from, to } of embeds(markdown).reverse()) {
        const path = mediaType(raw) === 'art' ? resolvePath(paths, raw, notePath) : null;
        if (!path) {
            continue;
        }
        const text = markdown.slice(from, to);
        const old = raw.split('|')[0];
        const wiki = text.startsWith('![[');
        const file = files.get(path);
        let target;
        if (wiki) {
            target = file;
        } else if (text.includes(`<${raw}>`)) {
            target = up + file;
        } else {
            target = encodeURI(up + file)
                .replace(/#/g, '%23')
                .replace(/[()]/g, c => (c === '(' ? '%28' : '%29'));
        }
        const at = text.indexOf(old, wiki ? 3 : text.indexOf(']('));
        markdown = markdown.slice(0, from) + text.slice(0, at) + target + text.slice(at + old.length) + markdown.slice(to);
    }
    return markdown;
}

async function originalImage(image) {
    const type = imageMimeType(image.path);
    const source = URL.createObjectURL(new Blob([image.bytes], { type }));
    try {
        const picture = new Image();
        picture.src = source;
        await picture.decode();
        const maxSide = Math.max(picture.naturalWidth, picture.naturalHeight);
        if (maxSide <= 2560 && image.bytes.length <= 10 * 1024 * 1024) {
            return { ...image, type };
        }
        if (type === 'image/gif') {
            throw new Error('Oversized GIF cannot be resized while preserving its animation.');
        }
        const scale = Math.min(1, 2560 / maxSide);
        const canvas = document.createElement('canvas');
        canvas.width = Math.max(1, Math.round(picture.naturalWidth * scale));
        canvas.height = Math.max(1, Math.round(picture.naturalHeight * scale));
        canvas.getContext('2d').drawImage(picture, 0, 0, canvas.width, canvas.height);
        const blob = await new Promise(resolve => canvas.toBlob(resolve, type, 0.88));
        if (!blob || blob.size > 10 * 1024 * 1024) {
            throw new Error('Converted image exceeds 10 MB.');
        }
        return { path: image.path, type, bytes: new Uint8Array(await blob.arrayBuffer()) };
    } finally {
        URL.revokeObjectURL(source);
    }
}

export async function chooseImport(existing) {
    return new Promise((resolve, reject) => {
        const input = document.createElement('input');
        input.type = 'file';
        input.accept = '.zip,application/zip';
        input.hidden = true;
        document.body.append(input);

        input.addEventListener('cancel', () => {
            input.remove();
            resolve(null);
        }, { once: true });

        input.addEventListener('change', async () => {
            const file = input.files[0];
            input.remove();
            if (!file) {
                resolve(null);
                return;
            }
            try {
                if (file.size > 100 * 1024 * 1024) {
                    throw new Error('The zip exceeds 100 MB. Split it into smaller zips.');
                }
                const plan = inspectZip(new Uint8Array(await file.arrayBuffer()), existing);
                const images = [];
                for (const image of plan.images) {
                    try {
                        images.push(await originalImage(image));
                    } catch (e) {
                        plan.skipped.push(`${image.path}: ${e.message}`);
                    }
                }
                plan.images = images;
                plan.conflicts = plan.notes
                    .map(n => n.path)
                    .concat(images.map(i => i.path))
                    .filter(path => existing.includes(path));
                resolve({
                    plan,
                    summary: {
                        notes: plan.notes.length,
                        images: images.length,
                        skipped: plan.skipped,
                        conflicts: plan.conflicts,
                        videos: plan.videos,
                    },
                });
            } catch (e) {
                reject(e);
            }
        }, { once: true });

        input.click();
    });
}

export function createTransfer(bridge, options) {
    let plan;
    let disposed = false;
    const urls = [];
    const stop = new AbortController();

    return {
        async inspect(existing) {
            const selected = await chooseImport(existing);
            plan = selected?.plan;
            return selected?.summary ?? null;
        },

        async import() {
            if (!plan) {
                return;
            }
            let done = 0;
            const total = plan.notes.length + plan.images.length;
            for (const notes of batches(plan.notes)) {
                if (disposed) return;
                await bridge.invokeMethodAsync('Notes', JSON.stringify({ notes }));
                done += notes.length;
                await bridge.invokeMethodAsync('Progress', `Imported ${done} of ${total} files`);
            }
            for (const image of plan.images) {
                if (disposed) return;
                await bridge.invokeMethodAsync('Image', image.path, image.type, encode(image.bytes));
                done++;
                await bridge.invokeMethodAsync('Progress', `Imported ${done} of ${total} files`);
                await new Promise(resolve => setTimeout(resolve, 125));
            }
            plan = null;
        },

        async export(manifest) {
            const files = Object.create(null);
            let bytes = 0;
            const font = await loadFont();
            const add = (path, data, packed) => {
                bytes += data.length;
                if (bytes > maxExportBytes) {
                    throw tooLarge();
                }
                files[path] = packed ? [data, { level: 0 }] : data;
            };

            // Export art first so preview filenames match each decoded image type.
            const art = manifest.art ?? [];
            const artFiles = new Map();
            const claim = zipNames(
                manifest.images.map(i => i.path).concat(manifest.sketches.map(s => `${s.path}.png`))
            );
            const stored = async id => new Uint8Array(await (await openArt(id, { signal: stop.signal })).arrayBuffer());

            for (const item of art) {
                if (disposed) return;
                const folder = item.path.slice(0, item.path.lastIndexOf('/') + 1);
                await bridge.invokeMethodAsync('Progress', `Exporting ${item.fileName}`);
                if (item.previewFileId) {
                    const data = await stored(item.previewFileId);
                    const path = claim(folder, item.title, imageExtension(data));
                    add(path, data, true);
                    artFiles.set(item.path, path);
                }
                if (manifest.originals) {
                    if (bytes + item.size > maxExportBytes) {
                        throw tooLarge();
                    }
                    const path = claim(folder, item.title, item.fileName.slice(item.title.length));
                    add(path, await stored(item.fileId), true);
                    if (!artFiles.has(item.path)) {
                        artFiles.set(item.path, path);
                    }
                }
            }

            for (const note of manifest.notes) {
                if (disposed) return;
                const noteState = await bridge.invokeMethodAsync('State', note.id);
                let markdown = markdownFromState(noteState);
                for (const sketch of manifest.sketches.filter(s => s.noteId === note.id)) {
                    const sketchState = await bridge.invokeMethodAsync('State', sketch.id);
                    const doc = new Y.Doc();
                    try {
                        for (const update of sketchState.updates) {
                            Y.applyUpdate(doc, decode(update.data));
                        }
                        const meta = {
                            pageSize: sketch.pageSize,
                            orientation: sketch.orientation,
                            pattern: sketch.pattern,
                            ...doc.getMap('meta').toJSON(),
                        };
                        const canvas = document.createElement('canvas');
                        pageSize(meta);
                        paint(
                            canvas.getContext('2d'),
                            sketchStrokes(doc),
                            [...doc.getMap('texts')].map(([id, text]) => ({ id, ...text.toJSON() })),
                            meta,
                            { font, frame: 0, exporting: true }
                        );
                        const blob = await new Promise(resolve => canvas.toBlob(resolve, 'image/png'));
                        const data = new Uint8Array(await blob.arrayBuffer());
                        const exported = exportSketch(markdown, sketch, note.path);
                        files[exported.path] = data;
                        bytes += data.length;
                        markdown = exported.markdown;
                    } finally {
                        doc.destroy();
                    }
                }
                const content = encoder.encode(exportArt(markdown, artFiles, note.path));
                files[note.path] = content;
                bytes += content.length;
                await bridge.invokeMethodAsync('Progress', `Exporting ${note.path}`);
            }

            for (const image of manifest.images) {
                if (disposed) return;
                const data = decode(await bridge.invokeMethodAsync('ImageBytes', image.id));
                files[image.path] = data;
                bytes += data.length;
                if (bytes > maxExportBytes) {
                    throw tooLarge();
                }
            }

            if (bytes > maxExportBytes) {
                throw tooLarge();
            }

            await bridge.invokeMethodAsync('Progress', 'Creating the ZIP…');
            const zipped = zipSync(files, { level: 6 });
            const url = URL.createObjectURL(new Blob([zipped], { type: 'application/zip' }));
            urls.push(url);
            const link = document.createElement('a');
            link.href = url;
            link.download = `${options.name}.zip`;
            document.body.append(link);
            link.click();
            link.remove();
        },

        stop() {
            disposed = true;
            stop.abort();
        },

        dispose() {
            disposed = true;
            stop.abort();
            plan = null;
            urls.forEach(url => URL.revokeObjectURL(url));
        },
    };
}
