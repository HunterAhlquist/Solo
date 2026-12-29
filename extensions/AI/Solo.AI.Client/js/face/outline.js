// The drawing as shapes: its size, and the closed lines round each of its parts.
// Ported from the native app's Guy.swift, which the comments there explain at length.

/** The box every frame fits in. The face is measured by it, so it doesn't shift as it changes expression. */
export function bounds({ width, height, frames }) {
    let left = width, top = height, right = -1, bottom = -1;
    for (const frame of frames) frame.forEach((filled, i) => {
        if (!filled) return;
        const x = i % width, y = Math.floor(i / width);
        left = Math.min(left, x); right = Math.max(right, x); top = Math.min(top, y); bottom = Math.max(bottom, y);
    });
    return { x: left, y: top, width: right - left + 1, height: bottom - top + 1 };
}

/**
 * Each closed line as its corners, y downward. The outside of a part goes clockwise and a hole the
 * other way. Two points that meet only at a corner are two parts.
 */
export function loops(filled, width, height) {
    const has = (x, y) => x >= 0 && y >= 0 && x < width && y < height && filled[y * width + x];
    const leaving = new Map();
    const side = (x, y, toX, toY) => {
        const key = y * 1000 + x;
        if (!leaving.has(key)) leaving.set(key, []);
        leaving.get(key).push([toX, toY]);
    };
    for (let y = 0; y < height; y++) for (let x = 0; x < width; x++) {
        if (!has(x, y)) continue;
        if (!has(x, y - 1)) side(x, y, x + 1, y);
        if (!has(x + 1, y)) side(x + 1, y, x + 1, y + 1);
        if (!has(x, y + 1)) side(x + 1, y + 1, x, y + 1);
        if (!has(x - 1, y)) side(x, y + 1, x, y);
    }
    const found = [];
    while (leaving.size) {
        const start = Math.min(...leaving.keys());
        let here = [start % 1000, Math.floor(start / 1000)], heading = [0, 0];
        const loop = [];
        do {
            const key = here[1] * 1000 + here[0], ways = leaving.get(key);
            if (!ways) break;
            // Where two parts meet at a corner there are two ways on: turning right stays with this one.
            const right = ways.findIndex(w => w[0] - here[0] === -heading[1] && w[1] - here[1] === heading[0]);
            const [next] = ways.splice(Math.max(right, 0), 1);
            if (!ways.length) leaving.delete(key);
            const way = [next[0] - here[0], next[1] - here[1]];
            if (way[0] !== heading[0] || way[1] !== heading[1]) loop.push(here);
            heading = way;
            here = next;
        } while (here[1] * 1000 + here[0] !== start);
        if (loop.length >= 4) found.push(loop);
    }
    return found;
}

/** Twice the area inside a loop: positive for the outside of a part, negative for a hole. */
export const area = loop => loop.reduce((sum, [x, y], i) => {
    const [nx, ny] = loop[(i + 1) % loop.length];
    return sum + x * ny - nx * y;
}, 0);

/** A frame as an SVG path in the drawing's own points, about the box all frames share. */
export function path(sheet, index) {
    const box = bounds(sheet);
    return loops(sheet.frames[index], sheet.width, sheet.height)
        .map(loop => 'M' + loop.map(([x, y]) => `${x - box.x} ${y - box.y}`).join('L') + 'Z').join('');
}
