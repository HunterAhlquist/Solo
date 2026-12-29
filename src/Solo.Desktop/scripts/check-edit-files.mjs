// Files of the page's open in another app: what may be opened, that every way an app
// saves is noticed once and whole, that nothing unsent is ever lost, and that one
// instance's page can't reach another's files.
import assert from 'node:assert/strict';
import { createHash } from 'node:crypto';
import { createRequire } from 'node:module';
import fs from 'node:fs';
import { tmpdir } from 'node:os';
import path from 'node:path';

const require = createRequire(import.meta.url);
const { FileEdits } = require('../main/edit-files');
const root = fs.mkdtempSync(path.join(tmpdir(), 'solo-edit-files-'));
const wait = ms => new Promise(resolve => setTimeout(resolve, ms));
const hash = bytes => createHash('sha256').update(bytes).digest('hex');
const bytes = text => new TextEncoder().encode(text);

let events = [], launched = [], answers = [], refuse = false;
const start = () => new FileEdits({
    root, settle: 80, send: (instance, event) => events.push({ instance, ...event }),
    ask: async type => { answers.push(type); return 'app-' + answers.length; },
    launch: async (app, file) => { if (refuse && app === refuse) throw new Error('gone'); launched.push([app, file]); },
});
let edits = start();
const open = async (name, text, instance = 'one', tag = 'tag') => {
    const id = edits.begin(instance, { name, tag, size: bytes(text).length });
    for (const part of [text.slice(0, 2), text.slice(2)]) await edits.append(instance, id, bytes(part));
    assert.equal(await edits.open(instance, id), true);
    return { id, file: launched.at(-1)[1] };
};
const read = async (id, change, instance = 'one') => {
    const parts = [];
    for (let at = 0; at < change.size; at += 5) parts.push(await edits.bytes(instance, id, change.hash, at, 5));
    return Buffer.concat(parts).toString();
};
const next = async (kind = 'changed') => {
    for (let i = 0; i < 60; i++) {
        const at = events.findIndex(event => event.kind === kind);
        if (at >= 0) return events.splice(at, 1)[0];
        await wait(50);
    }
    assert.fail(`No ${kind} event`);
};

try {
    // What may be opened, and under which name.
    for (const name of ['run.exe', 'x.psd.command', 'page.html', 'noext', '.psd.app', 'a.lnk', '', null]) {
        assert.throws(() => edits.begin('one', { name, tag: '', size: 1 }), `${name} was let through`);
    }
    const names = { '../../evil/..\\x:y?.PSD': '-..-evil-..-x-y-.PSD', 'CON.psd': 'Untitled CON.psd', '...psd': 'Untitled.psd', 'Bösse „1“.kra': 'Bösse „1“.kra' };
    for (const [given, expected] of Object.entries(names)) {
        const id = edits.begin('one', { name: given, tag: '', size: 1 });
        const file = edits.file(edits.edits.get(id));
        assert.equal(path.basename(file), expected);
        assert.equal(path.dirname(path.dirname(file)), root);
        edits.forget('one', id);
    }
    const short = edits.begin('one', { name: 'a.psd', tag: '', size: 5 });
    await edits.append('one', short, bytes('abc'));
    await assert.rejects(edits.open('one', short), /whole/);
    await assert.rejects(edits.append('one', short, bytes('abc')));
    edits.forget('one', short);

    const boss = await open('Boss.psd', 'first version');
    assert.equal(fs.readFileSync(boss.file, 'utf8'), 'first version');
    assert.deepEqual(answers, ['psd'], 'The first of a type asks');
    await open('Other.psd', 'another');
    assert.deepEqual(answers, ['psd'], 'and the next does not');
    assert.equal(await edits.open('one', boss.id, true), true);
    assert.equal(answers.length, 2, 'unless asked to');
    refuse = 'app-2';
    assert.equal(await edits.open('one', boss.id), true, 'An app that is gone asks for another');
    assert.equal(launched.at(-1)[0], 'app-3');
    refuse = false;

    // Written over in place, in pieces: told once, when it is whole.
    const handle = fs.openSync(boss.file, 'w');
    for (const part of ['sec', 'ond ', 'version']) { fs.writeSync(handle, part); await wait(40); }
    fs.closeSync(handle);
    let change = await next();
    assert.deepEqual([change.instance, change.id, change.tag, change.changed.size], ['one', boss.id, 'tag', 14]);
    assert.equal(await read(boss.id, change.changed), 'second version');
    await wait(300);
    assert.equal(events.length, 0, 'One save is one change');
    await edits.sent('one', boss.id, change.changed.hash, 'tag 2');

    // Written beside and put in its place, as Photoshop and Krita do.
    fs.writeFileSync(boss.file + '.tmp', 'third version');
    fs.renameSync(boss.file + '.tmp', boss.file);
    change = await next();
    assert.deepEqual([change.tag, change.changed.hash], ['tag 2', hash('third version')]);
    // Saved again before that was read: the old one can't be mixed with the new.
    fs.writeFileSync(boss.file, 'fourth version');
    const later = await next();
    await assert.rejects(edits.bytes('one', boss.id, change.changed.hash, 0, 5), /saved again/);
    assert.equal(await read(boss.id, later.changed), 'fourth version');
    await edits.sent('one', boss.id, later.changed.hash, 'tag 2');
    // Saved without a change, or put back to what was sent.
    fs.writeFileSync(boss.file, 'fourth version');
    await wait(300);
    assert.equal(events.length, 0, 'The same bytes are no change');
    // Deleted and written again.
    fs.rmSync(boss.file);
    await wait(200);
    fs.writeFileSync(boss.file, 'fifth version');
    assert.equal((await next()).changed.hash, hash('fifth version'));

    // An app that only saves its own format, beside. Exports and backups are the artist's own business.
    const folder = path.dirname(boss.file);
    fs.writeFileSync(path.join(folder, 'Boss.png'), 'export');
    fs.writeFileSync(path.join(folder, 'Boss.psd~'), 'backup');
    fs.writeFileSync(path.join(folder, 'Boss.af'), 'affinity');
    assert.equal((await next('beside')).other, 'Boss.af');
    events = [];
    await assert.rejects(edits.beside('one', boss.id, '../edits.json', true));
    await edits.beside('one', boss.id, 'Boss.af', true);
    change = await next();
    assert.deepEqual([change.name, change.changed.hash], ['Boss.af', hash('affinity')]);
    await wait(200);
    assert.ok(!events.some(event => event.kind === 'beside'), 'The file it was is not offered');

    // Another instance's page.
    for (const attempt of [() => edits.append('two', boss.id, bytes('x')), () => edits.open('two', boss.id), () => edits.bytes('two', boss.id, change.changed.hash, 0, 5),
        () => edits.sent('two', boss.id, 'x', ''), () => edits.beside('two', boss.id, 'Boss.psd', true), async () => edits.forget('two', boss.id), async () => edits.retag('two', boss.id, '')]) {
        await assert.rejects(attempt(), /no longer open/);
    }
    assert.deepEqual(await edits.list('two'), []);

    // Closed with that still unsent, and saved over once more while it was: both are there on the next start.
    edits.close();
    fs.writeFileSync(path.join(folder, 'Boss.af'), 'affinity, later');
    const clean = [...edits.edits.values()].find(edit => edit.name === 'Other.psd');
    const saved = JSON.parse(fs.readFileSync(path.join(root, 'edits.json')));
    for (const edit of saved) edit.touched -= 8 * 24 * 60 * 60 * 1000;
    fs.writeFileSync(path.join(root, 'edits.json'), JSON.stringify(saved));
    fs.writeFileSync(path.join(root, 'edits.json.new'), '{ cut sh');
    events = [];
    edits = start();
    const listed = await edits.list('one');
    assert.deepEqual(listed.map(edit => [edit.name, edit.tag, edit.changed?.hash]), [['Boss.af', 'tag 2', hash('affinity, later')]]);
    assert.ok(!fs.existsSync(path.join(root, clean.id)), 'One untouched for a week is gone');
    assert.equal(await read(boss.id, listed[0].changed), 'affinity, later');
    assert.deepEqual(await edits.unsent('one'), ['Boss.af']);
    // Watched again from then on.
    fs.writeFileSync(path.join(folder, 'Boss.af'), 'and on');
    assert.equal((await next()).changed.hash, hash('and on'));
    edits.forgetInstance('one');
    assert.deepEqual(await edits.list('one'), []);
    assert.ok(!fs.existsSync(folder));
    edits.close();
    console.log('PASS: files open in other apps are limited to art, noticed once and whole however they are saved, kept until sent, and private to their instance.');
} finally {
    fs.rmSync(root, { recursive: true, force: true });
}
