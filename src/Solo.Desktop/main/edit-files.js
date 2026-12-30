// Files of the page's, open in another app. The page hands one over; it is kept
// in a folder to itself, opened in the app the person chose for its type, and
// watched, and the page is told whenever what is in it has changed. What the
// file is, and where it goes back to, is the page's business: it keeps a note
// of its own (`tag`) with it, which nothing here reads.
//
// Opening a file runs whatever is set to open it, and both its name and its
// bytes may come from another person. So the types are a fixed list, here and
// not in the page, and the app is only ever chosen in a dialog of this shell's.
const { dialog, shell } = require('electron');
const { spawn } = require('child_process');
const crypto = require('crypto');
const fs = require('fs');
const path = require('path');
const { pipeline } = require('stream/promises');

// The formats of art apps, and what most of them can also save as.
const LAYERED = ['psd', 'psb', 'kra', 'ora', 'procreate', 'clip', 'af', 'afphoto', 'afdesign', 'xcf', 'tif', 'tiff'];
const TYPES = [...LAYERED, 'png', 'jpg', 'jpeg', 'webp', 'heic'];

const MAX_CHUNK = 16 * 1024 * 1024;
const MAX_TAG = 4096;
// Between the last sign of life from a file and taking it as saved. Large files
// are written over many seconds, with pauses.
const SETTLE = 1200;
// A copy nobody has changed since it was last sent is only taking up room.
const KEEP = 7 * 24 * 60 * 60 * 1000;

class FileEdits {
    // `send(instanceId, event)` tells the instance's page, if it is open.
    constructor({ root, send, settle = SETTLE, ask = askForApp, launch = launchApp }) {
        Object.assign(this, { root, send, settle, ask, launch });
        this.edits = new Map();
        this.watchers = new Map();
        this.timers = new Map();
        this.checks = new Map();
        const saved = this.read('edits.json');
        for (const edit of Array.isArray(saved) ? saved : []) {
            if (typeof edit?.id === 'string' && /^[0-9a-f-]{36}$/.test(edit.id) && typeof edit.name === 'string'
                && edit.name !== '' && edit.name === path.basename(edit.name) && typeof edit.instanceId === 'string') {
                this.edits.set(edit.id, { ...edit, ignored: Array.isArray(edit.ignored) ? edit.ignored : [] });
            }
        }
        const apps = this.read('apps.json');
        this.apps = apps && typeof apps === 'object' && !Array.isArray(apps) ? apps : {};
        // Tidying that fails is done the next time. Nobody has to go without the rest for it.
        try {
            fs.rmSync(path.join(root, 'taken'), { recursive: true, force: true });
        } catch {}
        this.ready = this.sweep().catch(() => {});
    }

    read(name) {
        try {
            return JSON.parse(fs.readFileSync(path.join(this.root, name), 'utf8'));
        } catch {
            return null;
        }
    }

    write(name, value) {
        fs.mkdirSync(this.root, { recursive: true });
        const file = path.join(this.root, name);
        fs.writeFileSync(file + '.new', JSON.stringify(value, null, 2) + '\n');
        fs.renameSync(file + '.new', file);
    }

    // One that hasn't got all of its bytes yet isn't worth finding again.
    save() {
        this.write('edits.json', [...this.edits.values()].filter(edit => edit.sent).map(({ arriving, taken, looked, announced, busy, read, ...edit }) => edit));
    }

    folder(edit) {
        return path.join(this.root, edit.id);
    }

    file(edit) {
        return path.join(this.folder(edit), edit.name);
    }

    // A page only ever gets at the files of its own instance.
    of(instanceId, id) {
        const edit = this.edits.get(id);
        if (!edit || edit.instanceId !== instanceId) {
            throw new Error('This file is no longer open for editing.');
        }
        return edit;
    }

    // ---- From the page ----------------------------------------------------

    // What is open for editing, and whether it holds anything that wasn't sent.
    async list(instanceId) {
        await this.ready;
        const listed = [];
        for (const edit of [...this.edits.values()].filter(edit => edit.instanceId === instanceId && edit.sent)) {
            let taken = told(edit), beside = [];
            try {
                taken = await this.look(edit, { quiet: true });
                beside = await this.besides(edit);
            } catch {
                // Out of reach. The others are not, and what is in this one has to be asked about.
                edit.busy = true;
            }
            // Changed while nothing was watching, it is the page's to ask about, and this answer is how
            // it hears of it. A save noticed here first, of a file that is watched, is still to be told.
            if (!this.watchers.has(edit.id)) {
                edit.announced = taken?.hash;
            }
            listed.push({ id: edit.id, name: edit.name, tag: edit.tag, changed: taken, busy: !!edit.busy, beside });
            this.watch(edit);
            setImmediate(() => this.lookBeside(edit).catch(() => {}));
        }
        return listed;
    }

    begin(instanceId, { name, tag, size } = {}) {
        const safe = safeName(name);
        if (!TYPES.includes(typeOf(safe))) {
            throw new Error('Solo can’t open this type of file in another app.');
        }
        if (typeof tag !== 'string' || tag.length > MAX_TAG || !Number.isSafeInteger(size) || size <= 0) {
            throw new Error('This file can’t be edited.');
        }
        const edit = { id: crypto.randomUUID(), instanceId, name: safe, tag, ignored: [], arriving: { size, held: 0 } };
        fs.mkdirSync(this.folder(edit), { recursive: true });
        fs.writeFileSync(this.file(edit) + '.part', '');
        this.edits.set(edit.id, edit);
        return edit.id;
    }

    async append(instanceId, id, bytes) {
        const edit = this.of(instanceId, id);
        if (!edit.arriving || !(bytes instanceof Uint8Array) || bytes.length > MAX_CHUNK
            || edit.arriving.held + bytes.length > edit.arriving.size) {
            throw new Error('This file can’t be edited.');
        }
        await fs.promises.appendFile(this.file(edit) + '.part', bytes);
        edit.arriving.held += bytes.length;
    }

    // Opens it, asking which app to use the first time for its type and when `choose` is set.
    // False when that was called off.
    async open(instanceId, id, choose, window) {
        const edit = this.of(instanceId, id);
        if (edit.arriving) {
            if (edit.arriving.held !== edit.arriving.size) {
                throw new Error('The file didn’t arrive whole.');
            }
            fs.renameSync(this.file(edit) + '.part', this.file(edit));
            edit.sent = await hash(this.file(edit));
            delete edit.arriving;
            edit.opened = Date.now();
            edit.touched = Date.now();
            this.save();
        }
        const type = typeOf(edit.name);
        for (let asking = choose === true || !this.apps[type]; ; asking = true) {
            if (asking) {
                const app = await this.ask(type, window);
                if (!app) {
                    return false;
                }
                this.apps[type] = app;
                this.write('apps.json', this.apps);
            }
            try {
                await this.launch(this.apps[type], this.file(edit));
                break;
            } catch (error) {
                // Moved, removed, or nothing is set to open this type: another choice is the way on.
                if (asking) {
                    throw new Error(`That app couldn’t open the file. ${error.message}`);
                }
            }
        }
        this.watch(edit);
        return true;
    }

    // A page reads the copy taken when the change was noticed. It says which, so that an app
    // saving again halfway through can't make one file out of two versions.
    async bytes(instanceId, id, hashed, at, length) {
        const edit = this.of(instanceId, id);
        if (edit.taken?.hash !== hashed || !Number.isSafeInteger(at) || at < 0 || !Number.isSafeInteger(length) || length <= 0 || length > MAX_CHUNK) {
            throw new Error('The file was saved again.');
        }
        const handle = await fs.promises.open(edit.taken.path);
        try {
            const buffer = new Uint8Array(length);
            const { bytesRead } = await handle.read(buffer, 0, length, at);
            return buffer.subarray(0, bytesRead);
        } finally {
            await handle.close();
        }
    }

    // The page has sent what had this hash. `tag` is what it wants to know next time.
    async sent(instanceId, id, hashed, tag) {
        const edit = this.of(instanceId, id);
        if (typeof hashed !== 'string' || typeof tag !== 'string' || tag.length > MAX_TAG) {
            throw new Error('This file can’t be edited.');
        }
        edit.sent = hashed;
        edit.tag = tag;
        edit.touched = Date.now();
        if (edit.taken?.hash === hashed) {
            this.release(edit);
        } else {
            // Saved again while that was on its way. Put back to what had been sent before, it looked
            // like no change then, and is one now.
            edit.looked = null;
            if (this.watchers.has(edit.id)) {
                this.stir(edit);
            }
        }
        this.save();
    }

    retag(instanceId, id, tag) {
        const edit = this.of(instanceId, id);
        if (typeof tag !== 'string' || tag.length > MAX_TAG) {
            throw new Error('This file can’t be edited.');
        }
        edit.tag = tag;
        this.save();
    }

    // The answer about a file the app saved beside the one it was given.
    async beside(instanceId, id, name, use) {
        const edit = this.of(instanceId, id);
        if (typeof name !== 'string' || name !== path.basename(name) || !LAYERED.includes(typeOf(name))
            || !isRegularFile(path.join(this.folder(edit), name))) {
            throw new Error('That file is no longer there.');
        }
        edit.ignored.push(use ? edit.name : name);
        if (use) {
            // By what was sent of it: saved since, or never sent as it is, it is still somebody's work.
            edit.left = { ...edit.left, [edit.name]: edit.sent };
            edit.name = name;
            edit.looked = null;
        }
        this.save();
        if (use) {
            await this.look(edit);
        }
    }

    // Deletes it, with anything in it that wasn't sent: the page has asked.
    forget(instanceId, id) {
        const edit = this.of(instanceId, id);
        try {
            this.remove(edit);
        } catch {
            throw new Error(`“${edit.name}” is in use, so it can’t be deleted. Close it in the other app and try again.`);
        }
        this.save();
    }

    // What an app or a person put beside the file, whatever was answered about it: nobody has sent
    // it, and it goes when the folder does. Not a file that one of them took the place of, as long
    // as that is what the instance has.
    async besides(edit) {
        const names = [];
        for (const name of others(this.folder(edit), edit.name)) {
            const sent = edit.left && Object.hasOwn(edit.left, name) ? edit.left[name] : null;
            if (name !== edit.name + '.part' && (!sent || await this.hashOf(edit, name).catch(() => null) !== sent)) {
                names.push(name);
            }
        }
        return names;
    }

    // Read again only when it was saved again: this is asked at every upload, of every file that
    // is open, and one of them can be hundreds of megabytes.
    async hashOf(edit, name) {
        const file = path.join(this.folder(edit), name);
        const now = await fs.promises.lstat(file);
        if (!now.isFile()) {
            throw new Error('Not a regular file.');
        }
        const read = edit.read?.get(name);
        if (read && same(read.now, now)) {
            return read.hash;
        }
        const hashed = await hash(file);
        // Saved while it was read, it may be neither what it was nor what it is.
        const after = await fs.promises.lstat(file);
        if (after.isFile() && same(now, after)) {
            (edit.read ??= new Map()).set(name, { now, hash: hashed });
        }
        return hashed;
    }

    // The names of files with changes the instance hasn't got, which removing it would lose.
    async unsent(instanceId) {
        const names = [];
        for (const edit of [...this.edits.values()].filter(edit => edit.instanceId === instanceId)) {
            try {
                if (await this.look(edit, { quiet: true }) || edit.busy) {
                    names.push(edit.name);
                }
                names.push(...await this.besides(edit));
            } catch {
                names.push(edit.name);
            }
        }
        return names;
    }

    // The instance itself was removed from this computer. What another app still holds goes the next time Solo starts.
    forgetInstance(instanceId) {
        for (const edit of [...this.edits.values()].filter(edit => edit.instanceId === instanceId)) {
            try {
                this.remove(edit);
            } catch {
                edit.discarded = true;
            }
        }
        this.save();
    }

    // ---- Watching ---------------------------------------------------------

    // The folder and not the file: many apps save by writing a new file and
    // putting it in the old one's place, and a watch on the old one goes with it.
    watch(edit) {
        if (this.watchers.has(edit.id)) {
            return;
        }
        try {
            const watcher = fs.watch(this.folder(edit), () => this.stir(edit));
            watcher.on('error', () => this.unwatch(edit));
            this.watchers.set(edit.id, watcher);
        } catch {
            // Looked at when Solo is next used all the same (see checkAll).
        }
    }

    unwatch(edit) {
        clearTimeout(this.timers.get(edit.id));
        this.timers.delete(edit.id);
        this.watchers.get(edit.id)?.close();
        this.watchers.delete(edit.id);
    }

    stir(edit) {
        clearTimeout(this.timers.get(edit.id));
        this.timers.set(edit.id, setTimeout(() => this.look(edit).catch(() => {}), this.settle));
    }

    // Whenever a window comes to the front: what a watch missed is caught here.
    checkAll() {
        for (const edit of this.edits.values()) {
            if (this.watchers.has(edit.id)) {
                this.look(edit).catch(() => {});
            }
        }
    }

    // Takes a copy of the file if it isn't what was last sent, and tells the
    // page. Answers with that copy's name, size and hash, or null.
    look(edit, options) {
        const before = this.checks.get(edit.id) ?? Promise.resolve();
        const next = before.catch(() => {}).then(() => this.edits.has(edit.id) && edit.sent ? this.compare(edit, options) : null);
        this.checks.set(edit.id, next);
        return next;
    }

    async compare(edit, { quiet = false } = {}) {
        const answer = () => {
            if (!quiet && edit.taken && edit.taken.hash !== edit.announced) {
                edit.announced = edit.taken.hash;
                this.send(edit.instanceId, { kind: 'changed', id: edit.id, name: edit.name, tag: edit.tag, changed: told(edit) });
            }
            return told(edit);
        };
        if (!quiet) {
            await this.lookBeside(edit);
        }
        const file = this.file(edit);
        // `busy` is that there is no telling whether it holds a change: being written, in the middle of
        // being put in the old one's place, or out of reach. Only a file seen to be what was sent, or
        // one that is gone from a folder with nothing left in it, has nothing to lose.
        let now = null;
        edit.busy = false;
        try {
            now = await fs.promises.lstat(file);
            edit.busy = !now.isFile() || now.size === 0;
        } catch (error) {
            edit.busy = error.code !== 'ENOENT' || !gone(this.folder(edit));
        }
        if (!now || edit.busy) {
            // The folder says when it is back. A copy taken before is still there to be sent.
            return answer();
        }
        if (edit.looked && same(edit.looked, now)) {
            return answer();
        }
        const copy = path.join(this.root, 'taken', crypto.randomUUID());
        let hashed;
        try {
            await fs.promises.mkdir(path.dirname(copy), { recursive: true });
            await fs.promises.copyFile(file, copy, fs.constants.COPYFILE_FICLONE);
            hashed = await hash(copy);
        } catch {
            // Held by the app that is writing it.
            await fs.promises.rm(copy, { force: true });
            this.stir(edit);
            edit.busy = true;
            return told(edit);
        }
        const after = await stat(file);
        if (!after || !same(now, after)) {
            await fs.promises.rm(copy, { force: true });
            this.stir(edit);
            edit.busy = true;
            return told(edit);
        }
        edit.looked = now;
        if (hashed === edit.sent || hashed === edit.taken?.hash) {
            await fs.promises.rm(copy, { force: true });
            if (hashed === edit.sent) {
                this.release(edit);
            }
            return answer();
        }
        this.release(edit);
        edit.taken = { path: copy, hash: hashed, size: now.size };
        return answer();
    }

    // Some apps can open a format and only save their own beside it.
    async lookBeside(edit) {
        const names = await fs.promises.readdir(this.folder(edit)).catch(() => []);
        for (const name of names) {
            if (name === edit.name || name.startsWith('.') || name === edit.name + '.part' || !LAYERED.includes(typeOf(name)) || edit.ignored.includes(name)) {
                continue;
            }
            const now = await stat(path.join(this.folder(edit), name));
            if (now && now.size > 0) {
                this.send(edit.instanceId, { kind: 'beside', id: edit.id, name: edit.name, tag: edit.tag, other: name });
            }
        }
    }

    release(edit) {
        if (edit.taken) {
            try {
                fs.rmSync(edit.taken.path, { force: true });
            } catch {
                // All of these go when Solo starts.
            }
            delete edit.taken;
            delete edit.announced;
        }
    }

    // ---- Tidying ----------------------------------------------------------

    async sweep() {
        for (const edit of [...this.edits.values()]) {
            try {
                if (!entries(this.folder(edit))) {
                    this.edits.delete(edit.id);
                } else if (edit.discarded) {
                    this.remove(edit);
                } else if (Date.now() - (edit.touched ?? 0) > KEEP && !others(this.folder(edit), edit.name).length
                    && await hash(this.file(edit)) === edit.sent) {
                    this.remove(edit);
                }
            } catch {
                // Out of reach for now, which is no reason to forget it.
            }
        }
        if (!fs.existsSync(this.root)) {
            return;
        }
        // What a transfer that never finished left.
        for (const name of fs.readdirSync(this.root)) {
            const left = path.join(this.root, name);
            try {
                if (/^[0-9a-f-]{36}$/.test(name) && !this.edits.has(name) && fs.readdirSync(left).every(file => file.endsWith('.part'))) {
                    fs.rmSync(left, { recursive: true, force: true });
                }
            } catch {
                // It will be there the next time.
            }
        }
        this.save();
    }

    // Known until it is really gone: another app can hold a file open, and what couldn't be
    // deleted would otherwise be left lying there with nobody to find it again.
    remove(edit) {
        const watched = this.watchers.has(edit.id);
        this.unwatch(edit);
        try {
            fs.rmSync(this.folder(edit), { recursive: true, force: true, maxRetries: 3 });
        } catch (error) {
            if (watched) {
                this.watch(edit);
            }
            throw error;
        }
        this.release(edit);
        this.edits.delete(edit.id);
    }

    close() {
        for (const edit of this.edits.values()) {
            this.unwatch(edit);
        }
    }
}

const told = edit => edit.taken ? { hash: edit.taken.hash, size: edit.taken.size } : null;
const stat = file => fs.promises.lstat(file).then(found => found.isFile() ? found : null, () => null);
const isRegularFile = file => {
    try {
        return fs.lstatSync(file).isFile();
    } catch {
        return false;
    }
};
// The change time as well: a program can put a file's own time back after writing it, and not that one.
const same = (first, second) => first.size === second.size && first.mtimeMs === second.mtimeMs && first.ctimeMs === second.ctimeMs && first.ino === second.ino;
const typeOf = name => path.extname(name).slice(1).toLowerCase();

// What is in a folder, or null when there is no such folder. That it can't be read is neither.
function entries(folder) {
    try {
        return fs.readdirSync(folder);
    } catch (error) {
        if (error.code === 'ENOENT') {
            return null;
        }
        throw error;
    }
}

function gone(folder) {
    try {
        return !entries(folder)?.length;
    } catch {
        return false;
    }
}

// Files an artist may have put there themselves, as opposed to what apps and systems leave about.
function others(folder, name) {
    return (entries(folder) ?? []).filter(file => file !== name && !file.startsWith('.') && !file.endsWith('~')
        && !['thumbs.db', 'desktop.ini'].includes(file.toLowerCase())
        && isRegularFile(path.join(folder, file)));
}

async function hash(file) {
    const sum = crypto.createHash('sha256');
    await pipeline(fs.createReadStream(file), sum);
    return sum.digest('hex');
}

// A title somebody gave, as a name every system takes: no separators, none of
// what Windows refuses, no device names, nothing that hides or runs on.
function safeName(name) {
    if (typeof name !== 'string') {
        return '';
    }
    const type = path.extname(name).slice(0, 12);
    let stem = name.slice(0, name.length - path.extname(name).length)
        .replace(/[\u0000-\u001f\u007f<>:"/\\|?*]/g, '-').replace(/^[.\s]+|[.\s]+$/g, '').slice(0, 120).trim();
    if (stem === '' || /^(con|prn|aux|nul|com\d|lpt\d)(\.|$)/i.test(stem)) {
        stem = `Untitled ${stem}`.trim();
    }
    return stem + type.replace(/[^.A-Za-z0-9]/g, '');
}

// 'default' is whatever the system opens this type with; anything else is the app's own path.
async function askForApp(type, window) {
    const { response } = await dialog.showMessageBox(window, {
        type: 'question',
        buttons: ['Use the Default App', 'Choose an App…', 'Cancel'],
        defaultId: 0,
        cancelId: 2,
        message: `Which app should open ${type.toUpperCase()} files?`,
        detail: 'Solo remembers it. To choose again, use “Change app…” beside “Edit in app”.',
    });
    if (response !== 1) {
        return response === 0 ? 'default' : null;
    }
    const chosen = await dialog.showOpenDialog(window, {
        title: 'Choose an app',
        buttonLabel: 'Choose',
        defaultPath: { win32: process.env.ProgramFiles, darwin: '/Applications' }[process.platform] ?? '/usr/bin',
        filters: { win32: [{ name: 'Apps', extensions: ['exe'] }], darwin: [{ name: 'Apps', extensions: ['app'] }] }[process.platform],
        properties: ['openFile'],
    });
    return chosen.canceled ? null : chosen.filePaths[0] ?? null;
}

async function launchApp(app, file) {
    if (app === 'default') {
        const problem = await shell.openPath(file);
        if (problem) {
            throw new Error(problem);
        }
        return;
    }
    // Never through a shell: the file's name is somebody else's text.
    const [command, args] = process.platform === 'darwin' ? ['/usr/bin/open', ['-a', app, file]] : [app, [file]];
    await new Promise((resolve, reject) => {
        const child = spawn(command, args, { detached: true, stdio: 'ignore' });
        child.once('error', reject);
        if (process.platform === 'darwin') {
            child.once('exit', code => code === 0 ? resolve() : reject(new Error('It may have been moved or removed.')));
        } else {
            child.once('spawn', resolve);
        }
        child.unref();
    });
}

module.exports = { FileEdits, TYPES };
