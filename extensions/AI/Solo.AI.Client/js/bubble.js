// The bubble's outline: one closed line that is a speech bubble at 0 and a thought at 1. Both are the
// same rounded rectangle with something added outward along its edge — a tail, or a row of bumps — so
// that one becomes the other by adding less of the first and more of the second.
import { eased } from './face/motion.js';

const corner = 20, tail = { long: 13, wide: 26 }, bump = { high: 9, wide: 46 };

/** How far inside its box the line runs, which is the room the bumps have. */
export const margin = bump.high;

/** Points along a rounded rectangle from the top left, clockwise, with the way out from each. */
function* edge(left, top, right, bottom, radius, step = 2.5) {
    const along = function* (x, y, toX, toY, nx, ny) {
        const length = Math.hypot(toX - x, toY - y), n = Math.max(1, Math.round(length / step));
        for (let i = 0; i < n; i++) yield { x: x + (toX - x) * i / n, y: y + (toY - y) * i / n, nx, ny, by: length / n };
    };
    const round = function* (x, y, from) {
        const length = radius * Math.PI / 2, n = Math.max(6, Math.round(length / step));
        for (let i = 0; i < n; i++) {
            const a = from + Math.PI / 2 * i / n, nx = Math.cos(a), ny = Math.sin(a);
            yield { x: x + nx * radius, y: y + ny * radius, nx, ny, by: length / n };
        }
    };
    yield* along(left + radius, top, right - radius, top, 0, -1);
    yield* round(right - radius, top + radius, -Math.PI / 2);
    yield* along(right, top + radius, right, bottom - radius, 1, 0);
    yield* round(right - radius, bottom - radius, 0);
    yield* along(right - radius, bottom, left + radius, bottom, 0, 1);
    yield* round(left + radius, bottom - radius, Math.PI / 2);
    yield* along(left, bottom - radius, left, top + radius, -1, 0);
    yield* round(left + radius, top + radius, Math.PI);
}

/** `tailAt` is how far down the right side the tail points out, toward the face. */
export function outline(width, height, tailAt, thought) {
    const points = [...edge(margin, margin, width - margin - tail.long, height - margin, Math.min(corner, height / 3))];
    const around = points.reduce((sum, p) => sum + p.by, 0), bumps = Math.max(8, Math.round(around / bump.wide));
    let so = 0;
    return 'M' + points.map(p => {
        const u = so / around * bumps % 1;
        so += p.by;
        let out = thought * bump.high * Math.sqrt(Math.max(0, 1 - (2 * u - 1) ** 2));
        if (p.nx === 1) {
            const off = Math.abs(p.y - tailAt) / (tail.wide / 2);
            if (off < 1) out += (1 - thought) * tail.long * (1 - off) ** 1.35;
        }
        return `${(p.x + p.nx * out).toFixed(1)} ${(p.y + p.ny * out).toFixed(1)}`;
    }).join('L') + 'Z';
}

/** Draws it into `shape`, a path in an svg that fills `frame`, and keeps it the size of its frame. */
export class Bubble {
    #at = 0; #from = 0; #to = 0; #start = 0; #running = 0;
    constructor(frame, shape, tailAt, still) {
        this.frame = frame; this.shape = shape; this.tailAt = tailAt; this.still = still;
        this.watch = new ResizeObserver(() => this.draw());
        this.watch.observe(frame);
        this.draw();
    }
    draw() {
        const { width, height } = { width: this.frame.clientWidth, height: this.frame.clientHeight };
        if (width > 60 && height > 60) this.shape.setAttribute('d', outline(width, height, this.tailAt(), this.#at));
    }
    turn(thought, over = 420) {
        this.#from = this.#at; this.#to = thought ? 1 : 0; this.#start = performance.now();
        cancelAnimationFrame(this.#running);
        const step = now => {
            const t = this.still() ? 1 : Math.min(Math.max((now - this.#start) / over, 0), 1);
            this.#at = this.#from + (this.#to - this.#from) * eased(t);
            this.draw();
            if (t < 1) this.#running = requestAnimationFrame(step);
        };
        step(this.#start);
    }
    dispose() { cancelAnimationFrame(this.#running); this.watch.disconnect(); }
}
