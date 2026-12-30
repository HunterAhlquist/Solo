// The assistant's face and bubble. Blazor owns the panel's contents and says what is going on; this owns
// where the face is, how it looks and what happens when it is touched.
import sheet from './assets/SoloGuy.aseprite';
import { bounds } from './face/outline.js';
import { Body, eased, flight, flying, pull, still, turn } from './face/motion.js';
import { frame, Mood } from './face/mood.js';
import { Flat, picture } from './face/picture.js';
import { Bubble } from './bubble.js';

const box = bounds(sheet), ratio = box.width / box.height;
// Turned toward its words, which are to its left. Remembering, it looks up from them.
const tilts = { chat: turn(5, -13, 5), history: turn(-6, -10, 6) };
const lying = 260;

/** Done once they apply: without them the panel would lie open across the app bar for a moment. */
export function ensureStyles(url) {
    let link = document.querySelector(`link[href="${url}"]`);
    if (link?.sheet) return Promise.resolve();
    if (!link) {
        link = Object.assign(document.createElement('link'), { rel: 'stylesheet', href: url });
        document.head.append(link);
    }
    return new Promise((done, failed) => { link.addEventListener('load', () => done()); link.addEventListener('error', () => failed(new Error('no stylesheet'))); });
}

/** The picture in the app bar. Its points are two pixels, so it is moved by the part of one it is off by. */
export function drawButton(element) {
    element.replaceChildren(picture(sheet, frame(sheet, 'Smile')));
    const align = () => {
        if (!element.isConnected) return removeEventListener('resize', align);
        element.style.transform = '';
        const { left, top } = element.getBoundingClientRect(), off = v => (Math.round(v * devicePixelRatio) / devicePixelRatio - v).toFixed(3);
        element.style.transform = `translate(${off(left)}px, ${off(top)}px)`;
    };
    align();
    addEventListener('resize', align);
}

const calm = matchMedia('(prefers-reduced-motion: reduce)');
let ink;
/** Any CSS colour as three numbers from 0 to 1: the page's own are written in several ways. */
function rgb(css) {
    ink ??= Object.assign(document.createElement('canvas'), { width: 1, height: 1 }).getContext('2d', { willReadFrequently: true });
    ink.fillStyle = '#000'; ink.fillStyle = css; ink.clearRect(0, 0, 1, 1); ink.fillRect(0, 0, 1, 1);
    return [...ink.getImageData(0, 0, 1, 1).data].slice(0, 3).map(v => v / 255);
}

class Assistant {
    #face; #body = new Body(); #mood = new Mood(sheet); #at = 'button'; #flight = null; #last = 0; #running = 0;
    #bubble; #ended = null; #drag = null; #gone = false; #watch = []; #colours = null; #pace = 1;

    constructor(root, button) {
        this.root = root; this.button = button; this.mark = button.querySelector('[data-face-mark]') ?? button;
        this.canvas = root.querySelector('[data-face-solid]'); this.flat = root.querySelector('[data-face-flat]');
        const frame = root.querySelector('[data-bubble]');
        // By layout and not by where they are drawn: the bubble is still growing when this is first asked.
        this.#bubble = new Bubble(frame, root.querySelector('[data-bubble-line]'), () => {
            const slot = this.#slot('chat');
            return Math.min(slot.offsetTop + slot.offsetHeight / 2 - frame.offsetTop, frame.offsetHeight - 40);
        }, () => calm.matches);
        this.#touch(); this.#follow(); this.#keys();
        // A theme or a scheme changes the colours without telling anyone.
        const themes = new MutationObserver(() => this.#colours = null);
        themes.observe(document.documentElement, { attributes: true });
        themes.observe(document.head, { childList: true, subtree: true, characterData: true });
        this.#watch.push(() => themes.disconnect());
    }

    // --- told by Blazor

    /** From the app bar to its place by the bubble. The picture goes in the frame the solid one appears. */
    async open() {
        this.#at = 'button';
        this.root.dataset.open = '';
        await this.#ready();
        if (this.#gone) return;
        this.#body.settle();
        this.#mood.set('smile', performance.now());
        this.#send('chat');
        this.write();
        this.mark.style.visibility = 'hidden';
        this.#run();
        await this.#arrival();
    }
    /** Back to the app bar, lying down as it lands, and then it is the picture again. */
    async close() {
        delete this.root.dataset.open;
        this.#drop();
        this.#mood.set('smile', performance.now());
        this.#send('button');
        this.#run();
        await this.#arrival();
        if (this.#gone || this.#at !== 'button') return;
        await new Promise(done => setTimeout(done, calm.matches ? 0 : lying));
        if (this.#gone || this.#at !== 'button') return;
        this.mark.style.visibility = '';
        cancelAnimationFrame(this.#running); this.#running = 0;
        this.canvas.style.visibility = this.flat.style.visibility = 'hidden';
    }
    view(name) {
        if (this.#at === 'button' || this.#at === name) return;
        this.#bubble.turn(name === 'history');
        this.root.dataset.view = name;
        this.#send(name);
    }
    mood(name) { this.#mood.set(name, performance.now()); }
    mouth(open) { this.#mood.mouth(open); }
    pace(value) { this.#pace = value; }
    /** Into the box, but not where it would bring up a keyboard nobody asked for. To the notice while that is what comes first. */
    write() {
        const notice = this.root.querySelector('[data-notice]');
        if (notice) notice.focus();
        else if (matchMedia('(hover: hover) and (pointer: fine)').matches) this.#box.focus({ preventScroll: true });
    }
    /** To the newest message, whatever was being read. */
    bottom() { this.#stick = true; this.#scrolled?.(); }

    // --- the face

    async #ready() {
        if (this.#face) return;
        try {
            // Its own file, so that a page nobody opens the assistant on never loads it.
            const { Solid } = await import(new URL('./solid.js' + new URL(import.meta.url).search, import.meta.url).href);
            this.#face ??= new Solid(sheet, this.canvas, () => this.#fallBack());
        } catch (error) {
            console.info('The assistant has no 3D here:', error?.message ?? error);
            this.#face ??= new Flat(sheet, this.flat);
        }
        this.#face.prepare();
    }
    #fallBack() {
        if (this.#gone || this.#face instanceof Flat) return;
        this.canvas.style.visibility = 'hidden';
        this.#face = new Flat(sheet, this.flat);
        if (this.#running) this.flat.style.visibility = 'visible';
    }

    #slot(name) { return this.root.querySelector(`[data-face-slot="${name}"]`); }

    /** Where it rests, measured each frame: the window and the bubble change size as they like. */
    #place(name) {
        const element = name === 'button' ? this.mark : this.#slot(name), it = element.getBoundingClientRect();
        const width = Math.min(it.width, it.height * ratio);
        return { x: it.left + it.width / 2, y: it.top + it.height / 2, width, flat: name === 'button' ? 1 : 0, tilt: tilts[name] ?? still, lit: name === 'button' ? 0 : 1 };
    }
    #now(time) {
        const to = this.#place(this.#at);
        if (!this.#flight) return to;
        const { from, start } = this.#flight, share = (time - start) / (flight.seconds * this.#pace * 1000);
        if (share >= 1) { this.#flight = null; this.#ended?.(); this.#ended = null; return to; }
        const place = flying(from, to, share);
        place.lit = from.lit + (to.lit - from.lit) * eased(Math.min(share / flight.arrival, 1));
        return place;
    }
    #send(name) {
        const now = performance.now(), from = this.#now(now);
        this.#at = name;
        this.#ended?.(); this.#ended = null;
        this.#flight = calm.matches ? null : { from, start: now };
    }
    #arrival() { return this.#flight ? new Promise(done => this.#ended = done) : Promise.resolve(); }

    #paint() {
        if (this.#colours) return this.#colours;
        const [r, g, b] = rgb(getComputedStyle(this.root.querySelector('[data-bubble-line]')).fill);
        const dark = r * 0.21 + g * 0.72 + b * 0.07 < 0.5;
        // White in the dark, as on the icon. By day the accent: white would be lost on a light ground.
        return this.#colours = { dark, bar: rgb(getComputedStyle(this.button).color), here: dark ? [1, 1, 1] : rgb(getComputedStyle(this.canvas).color) };
    }

    #run() {
        const element = this.#face instanceof Flat ? this.flat : this.canvas;
        // Said outright: it is still on its way home when the panel it is in has been hidden.
        element.style.visibility = 'visible';
        if (this.#running) return;
        this.#last = performance.now();
        const step = time => {
            this.#running = requestAnimationFrame(step);
            const place = this.#now(time), { bar, here, dark } = this.#paint();
            this.#body.step((time - this.#last) / 1000, calm.matches ? { tilt: place.tilt, flat: 1 } : place);
            this.#last = time;
            // Down on the page it is exactly square to it, whatever the spring still had to say.
            if (place.flat > 0.985 && !this.#body.held) this.#body.settle(place.tilt);
            const colour = bar.map((v, i) => v + (here[i] - v) * place.lit);
            const glow = (dark ? 0.5 : 0.45) * (1 - place.flat);
            this.canvas.style.filter = glow > 0.01
                ? `drop-shadow(0 0 ${(place.width * 0.16).toFixed(1)}px rgb(${colour.map(v => Math.round(v * 255)).join(' ')} / ${glow.toFixed(3)}))` : 'none';
            this.#face.draw({
                place, body: this.#body, frame: this.#mood.look(time), colour, dark,
                // Room for it pulled aside, turned, near the eye and glowing.
                size: Math.ceil(this.#place('chat').width * 3 / 2) * 2, view: { width: innerWidth, height: innerHeight },
            });
        };
        this.#running = requestAnimationFrame(step);
    }

    // --- taken hold of

    #touch() {
        const down = e => {
            const slot = e.target.closest?.('[data-face-slot]');
            if (!slot || slot.dataset.faceSlot !== this.#at || this.#flight || e.button) return;
            slot.setPointerCapture(e.pointerId);
            this.#drag = { id: e.pointerId, x: e.clientX, y: e.clientY };
            this.#body.held = [0, 0, 0]; this.#mood.grab();
            this.root.dataset.held = '';
        };
        const move = e => {
            if (this.#drag?.id !== e.pointerId) return;
            const unit = this.#place(this.#at).width / 0.4;
            this.#body.held = pull((e.clientX - this.#drag.x) / unit, -(e.clientY - this.#drag.y) / unit);
        };
        const up = e => { if (this.#drag?.id === e.pointerId) this.#drop(); };
        for (const [kind, act] of [['pointerdown', down], ['pointermove', move], ['pointerup', up], ['pointercancel', up]])
            this.root.addEventListener(kind, act);
    }
    #drop() {
        if (!this.#drag) return;
        this.#drag = null; this.#body.held = null; this.#mood.release(performance.now());
        delete this.root.dataset.held;
    }

    // --- the keyboard

    get #box() { return this.root.querySelector('textarea'); }
    #keys() {
        const pressed = e => {
            if (e.isComposing) return;
            if (e.key === 'Enter' && !e.shiftKey && e.target === this.#box) {
                e.preventDefault();
                // With nothing written the button may be the one that stops the answer, and that takes a click.
                if (this.#box.value.trim()) this.#box.form.requestSubmit();
            } else if (e.key === 'Escape') {
                const way = this.root.querySelector(this.root.dataset.view === 'history' ? '[data-back]' : '[data-close]');
                if (way && !way.disabled) { e.preventDefault(); way.click(); this.button.focus(); }
            }
        };
        this.root.addEventListener('keydown', pressed);
    }

    // --- the newest words stay in view, unless someone has gone back to read

    #stick = true; #scrolled;
    #follow() {
        const scroller = this.root.querySelector('[data-transcript]'), words = scroller.firstElementChild;
        this.#scrolled = () => { if (this.#stick) scroller.scrollTop = scroller.scrollHeight; };
        const read = () => this.#stick = scroller.scrollHeight - scroller.scrollTop - scroller.clientHeight < 48;
        // The wheel and the finger, and not the scrolling this does itself.
        scroller.addEventListener('scroll', read, { passive: true });
        const grown = new ResizeObserver(this.#scrolled);
        grown.observe(words); grown.observe(scroller);
        this.#watch.push(() => grown.disconnect());
    }

    dispose() {
        this.#gone = true;
        cancelAnimationFrame(this.#running);
        this.#ended?.();
        this.#watch.forEach(stop => stop());
        this.#bubble.dispose(); this.#face?.dispose();
        this.mark.style.visibility = '';
    }
}

export const create = (root, button) => new Assistant(root, button);
