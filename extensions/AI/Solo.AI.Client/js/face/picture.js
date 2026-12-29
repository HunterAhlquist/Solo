// The face as a picture: in the app bar always, and everywhere when a browser has no WebGL.
import { bounds, path } from './outline.js';

const svg = 'http://www.w3.org/2000/svg';

export function picture(sheet, frame) {
    const box = bounds(sheet), root = document.createElementNS(svg, 'svg'), shape = document.createElementNS(svg, 'path');
    root.setAttribute('viewBox', `0 0 ${box.width} ${box.height}`);
    root.setAttribute('aria-hidden', 'true');
    // Its points are square, and stay so at any size.
    shape.setAttribute('shape-rendering', 'crispEdges');
    shape.setAttribute('fill', 'currentColor');
    shape.setAttribute('fill-rule', 'evenodd');
    shape.setAttribute('d', path(sheet, frame));
    root.append(shape);
    return root;
}

/** Stands in for Solid, with the same movements and no depth. */
export class Flat {
    #frame = -1; #paths = new Map();
    constructor(sheet, element) {
        this.sheet = sheet; this.element = element; this.box = bounds(sheet);
        this.root = picture(sheet, 0);
        element.replaceChildren(this.root);
    }
    prepare() {}
    draw({ place, body, frame, colour }) {
        if (frame !== this.#frame) {
            this.#frame = frame;
            if (!this.#paths.has(frame)) this.#paths.set(frame, path(this.sheet, frame));
            this.root.firstChild.setAttribute('d', this.#paths.get(frame));
        }
        const unit = place.width / 0.4, height = place.width * this.box.height / this.box.width;
        const x = place.x - place.width / 2 + body.position[0] * unit, y = place.y - height / 2 - body.position[1] * unit;
        this.root.style.width = `${place.width}px`;
        this.element.style.color = `rgb(${colour.map(v => Math.round(v * 255)).join(' ')})`;
        this.element.style.transform = `translate(${x}px, ${y}px)`;
    }
    dispose() { this.element.replaceChildren(); }
}
