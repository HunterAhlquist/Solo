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

    await edits.sent('one', boss.id, hash('fifth version'), 'tag 2');

    // The page asks what is open just as the app saves: that finds the change first, and is no reason not to tell of it.
    fs.writeFileSync(boss.file, 'sixth version');
    assert.equal((await edits.list('one')).find(edit => edit.id === boss.id).changed.hash, hash('sixth version'));
    assert.equal((await next()).changed.hash, hash('sixth version'));
    await wait(200);
    edits.checkAll();
    await wait(100);
    assert.ok(!events.some(event => event.kind === 'changed'), 'and it is told once');

    // Out of reach, as Windows says of a file another program holds: that is no word on what is in it.
    const opened = async () => { const edit = (await edits.list('one')).find(edit => edit.id === boss.id); return [edit.changed?.hash, edit.busy]; };
    const reach = async (code, check) => {
        const { stat, lstat } = fs.promises;
        const failIfBoss = fallback => async (file, ...rest) => {
            if (file === boss.file) throw Object.assign(new Error(code), { code });
            return fallback(file, ...rest);
        };
        fs.promises.stat = failIfBoss(stat);
        fs.promises.lstat = failIfBoss(lstat);
        try { await check(); } finally { fs.promises.stat = stat; fs.promises.lstat = lstat; }
    };
    await reach('EBUSY', async () => {
        assert.deepEqual(await opened(), [hash('sixth version'), true], 'The copy taken before is not forgotten');
        assert.ok((await edits.unsent('one')).includes('Boss.psd'));
    });
    await edits.sent('one', boss.id, hash('sixth version'), 'tag 2');
    assert.deepEqual(await opened(), [undefined, false]);
    for (const code of ['EBUSY', 'EPERM', 'EACCES']) {
        await reach(code, async () => {
            assert.deepEqual(await opened(), [undefined, true], code);
            assert.ok((await edits.unsent('one')).includes('Boss.psd'), code);
        });
    }
    // A folder that can't be read is that file's trouble, and none of the others'.
    const { readdirSync } = fs;
    fs.readdirSync = (target, ...rest) => { if (target === path.dirname(boss.file)) throw Object.assign(new Error('EACCES'), { code: 'EACCES' }); return readdirSync(target, ...rest); };
    try {
        const all = await edits.list('one');
        assert.deepEqual(all.map(edit => [edit.name, edit.busy]).sort(), [['Boss.psd', true], ['Other.psd', false]]);
        assert.deepEqual(await edits.unsent('one'), ['Boss.psd']);
        const again = start();
        assert.equal((await again.list('one')).length, 2, 'nor in the way of starting');
        again.close();
    } finally {
        fs.readdirSync = readdirSync;
    }
    // Moved out of the way for the new one to take its place, and then really deleted.
    fs.renameSync(boss.file, path.join(path.dirname(boss.file), '.Boss.psd.saving'));
    assert.deepEqual(await opened(), [undefined, true]);
    fs.rmSync(path.join(path.dirname(boss.file), '.Boss.psd.saving'));
    assert.deepEqual(await opened(), [undefined, false]);
    fs.writeFileSync(boss.file, 'seventh version');
    assert.equal((await next()).changed.hash, hash('seventh version'));

    await edits.sent('one', boss.id, hash('seventh version'), 'tag 2');
    // Undone while the change was on its way: by the time that arrives, what is in the file is the change.
    fs.writeFileSync(boss.file, 'eighth version');
    change = await next();
    fs.writeFileSync(boss.file, 'seventh version');
    await wait(300);
    assert.ok(!events.some(event => event.kind === 'changed'));
    await edits.sent('one', boss.id, change.changed.hash, 'tag 2');
    assert.equal((await next()).changed.hash, hash('seventh version'));

    // An app that only saves its own format, beside. Exports and backups are the artist's own business.
    const folder = path.dirname(boss.file);
    fs.writeFileSync(path.join(folder, 'Boss.png'), 'export');
    fs.writeFileSync(path.join(folder, 'Boss.psd~'), 'backup');
    fs.writeFileSync(path.join(folder, 'Boss.af'), 'affinity');
    assert.equal((await next('beside')).other, 'Boss.af');
    events = [];
    // None of it was sent, so whoever is about to delete the folder hears of it.
    assert.deepEqual((await edits.list('one')).find(edit => edit.id === boss.id).beside.sort(), ['Boss.af', 'Boss.png']);
    assert.deepEqual((await edits.unsent('one')).sort(), ['Boss.af', 'Boss.png', 'Boss.psd']);
    await wait(50);
    events = [];
    await assert.rejects(edits.beside('one', boss.id, '../edits.json', true));

    // Symlinks placed inside an edit folder are never followed, offered as beside files, or copied.
    const outsideSecret = path.join(root, 'outside-secret.txt');
    fs.writeFileSync(outsideSecret, 'top-secret-outside-file');
    const besideLink = path.join(folder, 'Symlink.af');
    fs.symlinkSync(outsideSecret, besideLink);
    await assert.rejects(edits.beside('one', boss.id, 'Symlink.af', true));
    assert.ok(!(await edits.list('one')).find(edit => edit.id === boss.id).beside.includes('Symlink.af'));
    fs.rmSync(besideLink);

    const savedOriginal = fs.readFileSync(boss.file);
    fs.rmSync(boss.file);
    fs.symlinkSync(outsideSecret, boss.file);
    await wait(200);
    const afterSymlink = (await edits.list('one')).find(edit => edit.id === boss.id);
    assert.equal(afterSymlink.busy, true, 'A symlink replacing the edited file is refused rather than copied');
    assert.notEqual(afterSymlink.changed?.hash, hash('top-secret-outside-file'));
    fs.rmSync(boss.file);
    fs.writeFileSync(boss.file, savedOriginal);
    await wait(200);
    events = [];

    await edits.beside('one', boss.id, 'Boss.af', true);
    change = await next();
    assert.deepEqual([change.name, change.changed.hash], ['Boss.af', hash('affinity')]);
    await wait(200);
    assert.ok(!events.some(event => event.kind === 'beside'), 'The file it was is not offered');
    // It holds a version nobody has, so it counts as one until it is what was sent.
    assert.deepEqual((await edits.unsent('one')).sort(), ['Boss.af', 'Boss.png', 'Boss.psd']);
    fs.writeFileSync(boss.file, 'eighth version');
    assert.deepEqual((await edits.unsent('one')).sort(), ['Boss.af', 'Boss.png']);
    // Asked at every upload, so it is not read again until it is saved again.
    const { createReadStream } = fs;
    let reads = 0;
    fs.createReadStream = (file, ...rest) => { if (file === boss.file) reads++; return createReadStream(file, ...rest); };
    try {
        await edits.list('one');
        await edits.list('one');
        assert.equal(reads, 0);
        fs.writeFileSync(boss.file, 'ninth, never sent');
        assert.ok((await edits.unsent('one')).includes('Boss.psd'));
        assert.equal(reads, 1);
        // Written over with as many bytes, and its time put back.
        fs.writeFileSync(boss.file, 'eighth version');
        // Whole seconds, which every file system gives back as they were set.
        const time = new Date(1700000000000);
        fs.utimesSync(boss.file, time, time);
        const before = fs.statSync(boss.file);
        assert.ok(!(await edits.unsent('one')).includes('Boss.psd'));
        await wait(20);
        fs.writeFileSync(boss.file, 'eighth, redone');
        fs.utimesSync(boss.file, time, time);
        const after = fs.statSync(boss.file);
        assert.deepEqual([after.size, after.mtimeMs, after.ino], [before.size, before.mtimeMs, before.ino]);
        assert.ok((await edits.unsent('one')).includes('Boss.psd'));
    } finally {
        fs.createReadStream = createReadStream;
    }
    fs.writeFileSync(boss.file, 'eighth version');
    // Emptied to be written again: not a file without changes.
    fs.writeFileSync(path.join(folder, 'Boss.af'), '');
    assert.equal((await edits.list('one')).find(edit => edit.id === boss.id).busy, true);
    fs.writeFileSync(path.join(folder, 'Boss.af'), 'affinity');
    assert.equal((await edits.list('one')).find(edit => edit.id === boss.id).busy, false);
    await wait(200);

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
    // Offered by the page that asked, so it isn't told again as if it was saved just now.
    events = [];
    edits.checkAll();
    await wait(200);
    assert.ok(!events.some(event => event.kind === 'changed'));
    assert.deepEqual(await edits.unsent('one'), ['Boss.af', 'Boss.png']);
    // Watched again from then on.
    fs.writeFileSync(path.join(folder, 'Boss.af'), 'and on');
    assert.equal((await next()).changed.hash, hash('and on'));
    // Held by its app, it can't be deleted, and is not forgotten for that: not when the page asks,
    // not by the sweep, and not when its instance is removed, which is made up for on the next start.
    const { rmSync } = fs;
    const hold = file => { fs.rmSync = (target, ...rest) => { if (target === file) throw Object.assign(new Error('EBUSY'), { code: 'EBUSY' }); return rmSync(target, ...rest); }; };
    const recorded = () => JSON.parse(fs.readFileSync(path.join(root, 'edits.json'))).map(edit => edit.id);
    try {
        hold(folder);
        assert.throws(() => edits.forget('one', boss.id), /in use/);
        assert.equal((await edits.list('one'))[0].changed.hash, hash('and on'), 'with what it holds still to be sent');
        await wait(200);
        events = [];
        fs.writeFileSync(path.join(folder, 'Boss.af'), 'and on and on');
        assert.equal((await next()).changed.hash, hash('and on and on'), 'and still watched');

        const old = await open('Old.psd', 'long done');
        edits.edits.get(old.id).touched = 0;
        edits.save();
        edits.close();
        hold(path.dirname(old.file));
        edits = start();
        await edits.ready;
        assert.ok(recorded().includes(old.id));

        hold(folder);
        edits.forgetInstance('one');
        assert.deepEqual(recorded(), [boss.id]);
        assert.ok(fs.existsSync(folder));
    } finally {
        fs.rmSync = rmSync;
    }
    edits.close();
    edits = start();
    await edits.ready;
    assert.deepEqual(recorded(), []);
    assert.deepEqual(await edits.list('one'), []);
    assert.ok(!fs.existsSync(folder));
    edits.close();
    console.log('PASS: files open in other apps are limited to art, noticed once and whole however they are saved, kept until sent, and private to their instance.');
} finally {
    fs.rmSync(root, { recursive: true, force: true });
}
