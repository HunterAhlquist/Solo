import test from 'node:test';
import assert from 'node:assert/strict';
import { readFile } from 'node:fs/promises';
import { read, parse } from '../drawing.mjs';
import { area, bounds, loops, path } from '../face/outline.js';
import { Body, flying, pull, reach, still, times, turn } from '../face/motion.js';
import { Mood } from '../face/mood.js';
import { outline, margin } from '../bubble.js';

const file = new URL('../assets/SoloGuy.aseprite', import.meta.url).pathname, sheet = await read(file);
const near = (a, b, by = 1e-9) => assert.ok(Math.abs(a - b) <= by, `${a} is not ${b}`);

test('the drawing has a frame for everything the face does', () => {
    assert.deepEqual([sheet.width, sheet.height], [16, 16]);
    assert.deepEqual(Object.keys(sheet.tags).sort(), ['Idle', 'Remembering', 'Smile', 'Talk', 'Tap', 'Thinking']);
    assert.ok(sheet.frames.every(f => f.length === 256 && f.includes(1)));
    assert.equal(new Set(sheet.frames.map(String)).size, sheet.frames.length, 'two frames are the same');
    assert.throws(() => parse(Buffer.alloc(400)));
});

test("it is the native app's drawing", async t => {
    const native = await readFile(new URL('../../../../../src/Solo.iOS/Solo/Features/Onboarding/Models/SoloGuy.aseprite', import.meta.url)).catch(() => null);
    if (!native) return t.skip('No native app in this checkout.');
    assert.ok(native.equals(await readFile(file)), 'The two copies of SoloGuy.aseprite have parted. Copy the newer one over the other.');
});

test('an outline encloses exactly the points that are filled', () => {
    sheet.frames.forEach((frame, i) => {
        const round = loops(frame, 16, 16);
        near(round.reduce((sum, l) => sum + area(l), 0) / 2, frame.filter(Boolean).length);
        assert.match(path(sheet, i), /^M[\dMLZ ]+Z$/);
    });
    // Two points that touch at a corner are two parts, and a ring has a hole.
    assert.equal(loops([1, 0, 0, 1], 2, 2).length, 2);
    assert.deepEqual(loops([1, 1, 1, 1, 0, 1, 1, 1, 1], 3, 3).map(l => Math.sign(area(l))), [1, -1]);
});

test('a flight starts and ends exactly where it should', () => {
    const from = { x: 900, y: 30, width: 24, flat: 1, tilt: still }, to = { x: 1200, y: 700, width: 72, flat: 0, tilt: turn(5, -13, 5) };
    for (const [share, place] of [[0, from], [1, to], [-1, from], [2, to]]) {
        const at = flying(from, to, share);
        for (const key of ['x', 'y', 'width', 'flat']) near(at[key], place[key], 1e-6);
        at.tilt.forEach((v, i) => near(v, place.tilt[i], 1e-6));
    }
    // It rises before it goes, is larger on the way, and stands up early.
    assert.ok(flying(from, to, 0.12).y < from.y);
    assert.equal(flying(from, to, 0.5).flat, 0);
    assert.ok(flying(to, from, 0.5).flat < 0.001 && flying(to, from, 0.75).flat > 0.4);
    // Nowhere to go, nothing made of it.
    const stay = flying(to, to, 0.5);
    near(stay.width, to.width); near(stay.y, to.y);
});

test('halfway is where the native app has it', () => {
    // OnboardingGuide.flying(from:to:share:) for these places at 0.5, worked out from its formula by hand.
    const at = flying({ x: 0, y: 0, width: 40, flat: 0, tilt: still }, { x: 400, y: 0, width: 80, flat: 0, tilt: still }, 0.5);
    const t = 0.5 / 0.82, e = t * t * (3 - 2 * t), u = 1 - e;
    near(at.x, 3 * u * u * e * -32 + 3 * u * e * e * 448 + e ** 3 * 400, 1e-9);
    near(at.y, 3 * u * u * e * -120 + 3 * u * e * e * -108, 1e-9);
    near(at.width, (40 + 40 * e) * 1.16, 1e-9);
    const lean = turn(-9 * Math.sin(Math.PI), 24, -14);
    at.tilt.forEach((v, i) => near(v, lean[i], 1e-9));
});

test('it can be pulled only so far, and comes back to rest', () => {
    assert.deepEqual(pull(0, 0), [0, 0, 0]);
    assert.ok(Math.hypot(...pull(50, 50).slice(0, 2)) <= reach);
    near(pull(0.01, 0)[0], 0.01, 0.0003);
    const body = new Body(), rest = { tilt: turn(5, -13, 5), flat: 1 };
    body.held = pull(2, 1);
    for (let i = 0; i < 60; i++) body.step(1 / 60, rest);
    near(body.position[0], body.held[0], 0.002);
    body.held = null;
    let low = 0;
    for (let i = 0; i < 180; i++) { body.step(1 / 60, rest); low = Math.min(low, body.position[0]); }
    assert.ok(low < -0.005, 'it should pass home once before it settles');
    near(body.position[0], 0, 0.001);
    body.facing.forEach((v, i) => near(Math.abs(v), Math.abs(rest.tilt[i]), 0.002));
    // A minute away is one frame, not a minute of motion.
    body.held = [reach, 0, 0]; body.step(60, rest);
    assert.ok(Math.abs(body.position[0]) < 0.1);
});

test('turning one way and back is not turning', () => times(turn(10, 20, 30), turn(10, 20, 30).map((v, i) => i < 3 ? -v : v)).forEach((v, i) => near(v, still[i])));

const tagged = (name, n = 0) => sheet.tags[name][0] + n;
test('it thinks for one to two seconds at a time, and never the same twice', () => {
    const mood = new Mood(sheet); mood.set('thinking', 0);
    let last = mood.look(0), since = 0, changes = 0;
    for (let time = 0; time < 120000; time += 10) {
        const now = mood.look(time);
        assert.ok(now >= sheet.tags.Thinking[0] && now <= sheet.tags.Thinking[1]);
        if (now === last) continue;
        assert.ok(time - since >= 1000 && time - since <= 2010, `${time - since} ms`);
        last = now; since = time; changes++;
    }
    assert.ok(changes > 60);
});

test('taking hold of it shows only where it is not busy', () => {
    const mood = new Mood(sheet, () => 0.5);
    mood.set('idle', 0); mood.grab(); assert.equal(mood.look(10), tagged('Tap'));
    mood.release(100); assert.equal(mood.look(2099), tagged('Tap')); assert.equal(mood.look(2101), tagged('Idle'));
    for (const [name, tag] of [['remembering', 'Remembering'], ['talking', 'Talk']]) { mood.set(name, 3000); mood.grab(); assert.equal(mood.look(3010), tagged(tag)); mood.release(3020); }
    mood.set('thinking', 4000); mood.grab(); assert.ok(mood.look(4001) >= tagged('Thinking'));
    // Let go while it was busy: that is over with, not saved up.
    mood.release(4100); mood.set('idle', 4200); assert.equal(mood.look(4201), tagged('Idle'));
});

test('it blinks briefly, and talks when told', () => {
    const mood = new Mood(sheet, () => 0.5); mood.set('idle', 0);
    assert.equal(mood.look(3800), tagged('Idle')); assert.equal(mood.look(3900), tagged('Idle', 1));
    assert.equal(mood.look(4020), tagged('Idle', 1)); assert.equal(mood.look(4031), tagged('Idle'));
    mood.set('talking', 5000); assert.equal(mood.look(5000), tagged('Talk')); mood.mouth(true); assert.equal(mood.look(5001), tagged('Talk', 1));
});

test('the bubble stays in its box as speech and as a thought', () => {
    for (const thought of [0, 0.5, 1]) {
        const at = outline(400, 600, 480, thought).slice(1, -1).split('L').map(p => p.split(' ').map(Number));
        assert.ok(at.every(([x, y]) => x >= -0.1 && x <= 400.1 && y >= -0.1 && y <= 600.1));
        const right = Math.max(...at.map(([x]) => x));
        if (thought === 0) { assert.ok(right > 388); assert.ok(at.filter(([x]) => x > 400 - margin - 12).every(([, y]) => Math.abs(y - 480) < 14)); }
    }
});
