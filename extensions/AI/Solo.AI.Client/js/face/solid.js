// The face in 3D: each frame of the drawing raised off the page, lit from inside and by a painted room.
// Loaded only when the assistant is opened, because three.js is most of this package's script.
import {
    BufferGeometry, Color, DirectionalLight, ExtrudeGeometry, Group, Mesh, MeshStandardMaterial, CanvasTexture,
    EquirectangularReflectionMapping, NoToneMapping, Path, PerspectiveCamera, PMREMGenerator, Scene, Shape,
    SRGBColorSpace, WebGLRenderer,
} from 'three';
import { area, bounds, loops } from './outline.js';

// The native stage's: how big a unit is on the screen, how far off the eye is, how wide the face is.
const pointsPerUnit = 250, distance = 5, width = 0.4, thickness = 1.6;

const inside = ([x, y], loop) => loop.reduce((is, [ax, ay], i) => {
    const [bx, by] = loop[(i + 1) % loop.length];
    return (ay > y) !== (by > y) && x < (bx - ax) * (y - ay) / (by - ay) + ax ? !is : is;
}, false);

function geometry(sheet, index) {
    const box = bounds(sheet), point = width / box.width;
    const place = ([x, y]) => [(x - box.x - box.width / 2) * point, (box.height / 2 - y + box.y) * point];
    const found = loops(sheet.frames[index], sheet.width, sheet.height);
    const parts = found.filter(l => area(l) > 0).map(loop => ({ loop, shape: draw(new Shape(), loop.map(place)) }));
    for (const hole of found.filter(l => area(l) < 0)) {
        // A corner of a hole is on the edge of what it is in, so ask from just inside it.
        const within = [hole[0][0] + 0.5, hole[0][1] + 0.5];
        parts.find(p => inside(within, p.loop))?.shape.holes.push(draw(new Path(), hole.map(place)));
    }
    if (!parts.length) return new BufferGeometry();
    const bevel = point * 0.16, solid = new ExtrudeGeometry(parts.map(p => p.shape), {
        depth: point * thickness - 2 * bevel, bevelEnabled: true, bevelSize: bevel, bevelThickness: bevel,
        // Cut into the edge and not laid on it: the outline stays the drawing's own.
        bevelOffset: -bevel, bevelSegments: 3, curveSegments: 1,
    });
    solid.computeBoundingBox();
    return solid;
}
function draw(shape, points) {
    points.forEach(([x, y], i) => i ? shape.lineTo(x, y) : shape.moveTo(x, y));
    shape.closePath();
    return shape;
}

/** Bright overhead, dim below, with soft panels at head height for the edges to catch: Stage.studio. */
function studio(renderer) {
    const canvas = document.createElement('canvas'), c = canvas.getContext('2d');
    canvas.width = 512; canvas.height = 256;
    const sky = c.createLinearGradient(0, 0, 0, 256);
    sky.addColorStop(0, '#e6e6e6'); sky.addColorStop(0.5, '#6b6b6b'); sky.addColorStop(1, '#1a1a1a');
    c.fillStyle = sky; c.fillRect(0, 0, 512, 256);
    c.fillStyle = 'rgba(255,255,255,.9)';
    for (let panel = 0; panel < 4; panel++) { c.beginPath(); c.roundRect?.(panel * 128 + 34, 54, 60, 52, 10); c.fill(); }
    const picture = new CanvasTexture(canvas), maker = new PMREMGenerator(renderer);
    picture.mapping = EquirectangularReflectionMapping; picture.colorSpace = SRGBColorSpace;
    const room = maker.fromEquirectangular(picture).texture;
    picture.dispose(); maker.dispose();
    return room;
}

/** Draws the face into a canvas a little larger than it, which goes where the face goes. */
export class Solid {
    #meshes = new Map(); #renderer; #scene = new Scene(); #camera = new PerspectiveCamera(); #anchor = new Group();
    #body = new Group(); #mesh; #material; #key; #size = 0; #lost;

    constructor(sheet, canvas, onLost) {
        this.sheet = sheet; this.canvas = canvas;
        this.#renderer = new WebGLRenderer({ canvas, alpha: true, antialias: true, powerPreference: 'low-power' });
        this.#renderer.toneMapping = NoToneMapping;
        this.#material = new MeshStandardMaterial({ roughness: 0.3, metalness: 0 });
        this.#scene.environment = studio(this.#renderer);
        this.#key = new DirectionalLight(0xffffff, 0);
        this.#key.position.set(-2, 3, 4);
        this.#mesh = new Mesh(new BufferGeometry(), this.#material);
        this.#body.add(this.#mesh); this.#anchor.add(this.#body); this.#scene.add(this.#anchor, this.#key);
        this.#lost = e => { e.preventDefault(); onLost(); };
        canvas.addEventListener('webglcontextlost', this.#lost);
    }

    /** Everything built before it is needed, so that the first change of expression isn't a stall. */
    prepare() { this.sheet.frames.forEach((_, i) => this.#frame(i)); this.#renderer.compile(this.#scene, this.#camera); }

    #frame(index) {
        if (!this.#meshes.has(index)) this.#meshes.set(index, geometry(this.sheet, index));
        return this.#meshes.get(index);
    }

    /** `size` is the side of the canvas, `view` the window's. The colour is CSS's, as [r, g, b] from 0 to 1. */
    draw({ place, body, frame, colour, dark, size, view }) {
        if (size !== this.#size) {
            this.#size = size;
            this.#renderer.setPixelRatio(Math.min(devicePixelRatio, 3));
            this.#renderer.setSize(size, size);
        }
        // The canvas is a window onto one view as large as the page, so the face is seen from the side
        // when it is off to one side, however small the part of it that is drawn.
        const left = Math.round(place.x - size / 2), top = Math.round(place.y - size / 2);
        this.canvas.style.transform = `translate(${left}px, ${top}px)`;
        this.#camera.position.z = distance;
        this.#camera.fov = 2 * Math.atan(view.height / pointsPerUnit / (2 * distance)) * 180 / Math.PI;
        this.#camera.aspect = view.width / view.height;
        this.#camera.setViewOffset(view.width, view.height, left, top, size, size);

        this.#anchor.position.set((place.x - view.width / 2) / pointsPerUnit, (view.height / 2 - place.y) / pointsPerUnit, 0);
        this.#anchor.scale.setScalar(place.width / pointsPerUnit / width);
        this.#body.position.fromArray(body.position);
        this.#body.quaternion.fromArray(body.facing);
        this.#mesh.geometry = this.#frame(frame);
        // Flat, it has no depth to speak of and its front is on the plane a picture of it would be.
        const depth = Math.max(0.02, 1 - place.flat);
        this.#mesh.scale.z = depth;
        this.#mesh.position.z = -(this.#mesh.geometry.boundingBox?.max.z ?? 0) * depth;

        // Lying down it stops taking the room's light and gives off exactly its own colour, which is
        // the picture's. Nothing changes hands but the element it is drawn in.
        const up = 1 - place.flat, tint = new Color().setRGB(...colour, SRGBColorSpace);
        this.#material.emissive.copy(tint);
        this.#material.emissiveIntensity = (dark ? 0.42 : 0.5) * up + place.flat;
        this.#material.color.copy(tint).multiplyScalar(up);
        this.#scene.environmentIntensity = 0.9 * up;
        this.#key.intensity = 0.9 * up;
        this.#renderer.render(this.#scene, this.#camera);
    }

    dispose() {
        this.canvas.removeEventListener('webglcontextlost', this.#lost);
        this.#meshes.forEach(g => g.dispose());
        this.#material.dispose();
        this.#scene.environment?.dispose();
        this.#renderer.dispose();
        this.#renderer.forceContextLoss();
    }
}
