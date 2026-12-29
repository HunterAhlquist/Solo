// Reads SoloGuy.aseprite when the package is built, so the browser gets frames and not a parser.
// The same file as the native app's (src/Solo.iOS/…/Models), which reads it as it runs.
import { inflateSync } from 'node:zlib';
import { readFile } from 'node:fs/promises';

/** Frames as rows of booleans, and the frames each tag covers: the part of the format a small drawing needs. */
export function parse(b) {
    if (b.readUInt16LE(4) !== 0xA5E0 || b.readUInt16LE(12) !== 32) throw new Error('Not a full-colour Aseprite file.');
    const count = b.readUInt16LE(6), width = b.readUInt16LE(8), height = b.readUInt16LE(10);
    const visible = [], cels = [], tags = {};
    let at = 128;
    for (let frame = 0; frame < count; frame++) {
        const size = b.readUInt32LE(at), chunks = b.readUInt32LE(at + 12) || b.readUInt16LE(at + 6);
        cels.push(new Map());
        let chunk = at + 16;
        for (let i = 0; i < chunks; i++) {
            const length = b.readUInt32LE(chunk), kind = b.readUInt16LE(chunk + 4), body = chunk + 6;
            if (kind === 0x2004) visible.push((b.readUInt16LE(body) & 1) === 1);
            if (kind === 0x2005) {
                const layer = b.readUInt16LE(body), form = b.readUInt16LE(body + 7);
                if (form === 1) cels[frame].set(layer, cels[b.readUInt16LE(body + 16)].get(layer)); // another frame's over again
                else if (form === 0 || form === 2) {
                    const raw = b.subarray(body + 20, chunk + length);
                    cels[frame].set(layer, {
                        x: b.readInt16LE(body + 2), y: b.readInt16LE(body + 4),
                        width: b.readUInt16LE(body + 16), height: b.readUInt16LE(body + 18),
                        pixels: form === 2 ? inflateSync(raw) : raw,
                    });
                }
            }
            if (kind === 0x2018) {
                let tag = body + 10;
                for (let n = b.readUInt16LE(body); n > 0; n--) {
                    const letters = b.readUInt16LE(tag + 17);
                    tags[b.toString('utf8', tag + 19, tag + 19 + letters)] = [b.readUInt16LE(tag), b.readUInt16LE(tag + 2)];
                    tag += 19 + letters;
                }
            }
            chunk += length;
        }
        at += size;
    }
    const frames = cels.map(layers => {
        const filled = new Array(width * height).fill(0);
        for (const [layer, cel] of layers) {
            if (!cel || !visible[layer]) continue;
            for (let row = 0; row < cel.height; row++) for (let column = 0; column < cel.width; column++) {
                const x = cel.x + column, y = cel.y + row;
                if (cel.pixels[(row * cel.width + column) * 4 + 3] > 0 && x >= 0 && y >= 0 && x < width && y < height) filled[y * width + x] = 1;
            }
        }
        return filled;
    });
    return { width, height, frames, tags };
}

export const read = async path => parse(await readFile(path));

/** For esbuild: `import guy from './assets/SoloGuy.aseprite'` is the drawing. */
export const drawingPlugin = {
    name: 'aseprite',
    setup(build) {
        build.onLoad({ filter: /\.aseprite$/ }, async args => ({ contents: JSON.stringify(await read(args.path)), loader: 'json' }));
    },
};
