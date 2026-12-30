import { createHash } from 'node:crypto';
import { createReadStream } from 'node:fs';
import { lstat } from 'node:fs/promises';
import path from 'node:path';

export async function sha512(file) {
    const hash = createHash('sha512');
    for await (const chunk of createReadStream(file)) hash.update(chunk);
    return hash.digest('base64');
}

export function releaseDirectory(base) {
    const url = new URL(base);
    if (url.protocol !== 'https:' || url.username || url.password || url.search || url.hash) {
        throw new Error('Release assets require an HTTPS address without credentials, query or fragment.');
    }
    // Otherwise resolving an asset would replace the tag at the end of the path.
    if (!url.pathname.endsWith('/')) url.pathname += '/';
    return url;
}

// An asset name doubles as a URL segment and a plain YAML scalar in the updater.
export async function releaseAsset(directory, name, base) {
    if (/\s/.test(name)) throw new Error('Asset name has whitespace, which GitHub will rewrite.');
    if (!/^[A-Za-z0-9][A-Za-z0-9._+-]*$/.test(name)) throw new Error('Invalid release asset name.');

    const file = path.join(directory, name);
    const stat = await lstat(file);
    if (!stat.isFile()) throw new Error(`Release asset ${name} must be a regular file.`);
    return { file, size: stat.size, url: new URL(name, base).href };
}
