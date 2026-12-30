import { refreshSketchPreview } from './sketch-preview.js';
import { decode } from '../sync/protocol.js';
import { attachmentName } from './vault-paths.js';
import { artPlaceholder, artTitle, isArt } from './art.js';
import { openArt, saveArt } from '../offline/art.js';

export async function encodeImage(canvas) {
    const blob = await new Promise(resolve => canvas.toBlob(resolve, 'image/webp', 0.88));
    const output = blob?.type === 'image/webp'
        ? blob
        : await new Promise(resolve => canvas.toBlob(resolve, 'image/jpeg', 0.9));
    if (!output || output.size > 10 * 1024 * 1024) {
        throw new Error('The image is too large to upload.');
    }
    return output;
}

export async function prepareImage(file) {
    if (file.type === 'image/svg+xml' || /\.svg$/i.test(file.name ?? '')) {
        throw new Error('SVG images are not supported.');
    }
    const source = URL.createObjectURL(file);
    try {
        const image = new Image();
        image.src = source;
        await image.decode();
        const scale = Math.min(1, 2560 / Math.max(image.naturalWidth, image.naturalHeight));
        const canvas = document.createElement('canvas');
        canvas.width = Math.max(1, Math.round(image.naturalWidth * scale));
        canvas.height = Math.max(1, Math.round(image.naturalHeight * scale));
        canvas.getContext('2d').drawImage(image, 0, 0, canvas.width, canvas.height);
        const output = await encodeImage(canvas);
        return {
            bytes: new Uint8Array(await output.arrayBuffer()),
            type: output.type,
            extension: output.type === 'image/webp' ? 'webp' : 'jpg',
        };
    } finally {
        URL.revokeObjectURL(source);
    }
}

// Inline SVG spinner keeps slot size and transform; an <img> SVG cannot read page CSS variables.
export function loadingPreview(color = '#594ae2', still = false) {
    const safeColor = typeof color === 'string' && /^[#\w(),.%\s-]+$/.test(color.trim())
        ? color.trim()
        : '#594ae2';
    const motion = still
        ? ''
        : '<style>svg>g{animation:r 1.4s linear infinite;transform-origin:64px 64px}circle{animation:d 1.4s ease-in-out infinite}@keyframes r{to{transform:rotate(360deg)}}@keyframes d{0%{stroke-dasharray:1px 200px;stroke-dashoffset:0}50%{stroke-dasharray:100px 200px;stroke-dashoffset:-15px}100%{stroke-dasharray:100px 200px;stroke-dashoffset:-125px}}</style>';
    const dash = still ? ' stroke-dasharray="80 200"' : '';
    return 'data:image/svg+xml,' + encodeURIComponent(
        `<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 128 128">${motion}<g><circle cx="64" cy="64" r="20" fill="none" stroke="${safeColor}" stroke-width="3.6" stroke-linecap="round"${dash}/></g></svg>`
    );
}

export function imageAngle(path) {
    let seed = 0;
    for (const c of path) {
        seed = (seed * 31 + c.charCodeAt(0)) | 0;
    }
    return (Math.abs(seed) % 701) / 100 - 3.5;
}

export class Images {
    constructor(bridge, canWrite, status, actions = {}) {
        Object.assign(this, { bridge, canWrite, status, actions });
        this.revisions = new Map();
        this.cache = new Map();
        this.identities = new Map();
        this.art = new Map();
        this.cards = new Set();
        this.inputs = new Set();
        this.disposed = false;
        this.dragged = null;
    }

    get canWrite() {
        return this._canWrite;
    }

    set canWrite(value) {
        this._canWrite = value;
        for (const entry of this.cards ?? []) {
            entry.button.draggable = value;
            for (const image of entry.button.querySelectorAll('img')) {
                image.draggable = value;
            }
        }
        const remove = this.dialog?.querySelector('[aria-label="Remove attachment"]');
        if (remove) {
            remove.hidden = !value || this.viewerFixed;
        }
        const replace = this.dialog?.querySelector('.design-docs-viewer-replace');
        if (replace) {
            replace.hidden = !value || Boolean(this.viewerSketch);
        }
        const conflict = this.dialog?.querySelector('.design-docs-viewer-conflict');
        if (conflict && !value) {
            conflict.hidden = true;
        }
    }

    name(path) {
        return isArt(path) ? this.art.get(path)?.title ?? artTitle(path) : attachmentName(path);
    }

    async remove(reference) {
        if (!this.canWrite || this.disposed) {
            return false;
        }
        // Snapshot the shown identity before opening the confirmation dialog.
        const shown = this.identities.get(reference.path);
        const version = isArt(reference.path) ? this.art.get(reference.path)?.version : null;
        const choice = await this.bridge.invokeMethodAsync('ConfirmRemoveAttachment', reference.path, Boolean(reference.sketch));
        if ((choice !== 'remove' && choice !== 'delete') || !this.canWrite || this.disposed) {
            return false;
        }
        if (choice === 'delete') {
            if (this.actions.removable && !this.actions.removable(reference)) {
                this.status('Attachment changed elsewhere. Reopen the viewer to remove it.');
                return false;
            }
            const deleted = await this.bridge.invokeMethodAsync(
                'DeleteAttachment',
                reference.path,
                Boolean(reference.sketch),
                shown ?? null,
                version ?? null
            );
            if (!deleted || this.disposed) {
                return false;
            }
            this.refresh(path => path === reference.path, false);
            this.actions.remove?.(reference);
            return true;
        }
        return Boolean(this.actions.remove?.(reference));
    }

    async resolve(path) {
        if (!this.cache.has(path)) {
            const loading = (async () => {
                let blob;
                let id;
                if (/\.sketch$/i.test(path)) {
                    const canvas = document.createElement('canvas');
                    canvas.dataset.sketch = path.slice(0, -7);
                    id = (await refreshSketchPreview(canvas, this.bridge))?.id;
                    blob = await new Promise(resolve => canvas.toBlob(resolve, 'image/png'));
                    if (!blob) {
                        throw new Error('Sketch preview could not be rendered.');
                    }
                } else if (isArt(path)) {
                    const art = await this.bridge.invokeMethodAsync('Art', path);
                    if (!art) {
                        throw new Error('This concept art is not available.');
                    }
                    id = art.id;
                    blob = await this.artImage(art.current, art.fileName);
                    if (this.cache.get(path) === loading) {
                        this.art.set(path, art);
                    }
                } else {
                    const data = await this.bridge.invokeMethodAsync('Image', path);
                    id = data.id;
                    blob = new Blob([decode(data.base64)], { type: data.contentType });
                }
                const url = URL.createObjectURL(blob);
                if (this.disposed) {
                    URL.revokeObjectURL(url);
                    throw new Error('Page closed');
                }
                if (this.cache.get(path) === loading && id) {
                    this.identities.set(path, id);
                }
                return url;
            })().catch(e => {
                if (this.cache.get(path) === loading) {
                    this.cache.delete(path);
                }
                throw e;
            });
            this.cache.set(path, loading);
        }
        return this.cache.get(path);
    }

    async artImage(version, fileName) {
        return version.previewFileId
            ? (await openArt(version.previewFileId)).blob()
            : artPlaceholder(fileName);
    }

    // Demote modal dialog while another dialog runs so MudBlazor overlays stay visible.
    async beneath(action) {
        const dialog = this.dialog;
        if (!dialog?.open) {
            return action();
        }
        dialog.close();
        dialog.show();
        try {
            return await action();
        } finally {
            if (this.dialog === dialog && dialog.dataset.phase !== 'closing') {
                dialog.close();
                dialog.showModal();
            }
        }
    }

    card(entries) {
        const button = document.createElement('button');
        button.type = 'button';
        button.className = entries.length > 1 ? 'design-docs-image-stack' : 'design-docs-image-card';
        button.setAttribute(
            'aria-label',
            entries.length > 1 ? `Open ${entries.length} attachments` : `Open ${this.name(entries[0].path)}`
        );
        button.draggable = this.canWrite;
        button.style.width = `calc(${148 + Math.min(entries.length - 1, 7) * 24}px * var(--design-docs-scale, 1))`;
        const references = entries.map(e => this.actions.reference?.(e) ?? e);
        const entry = { button, entries };
        this.cards.add(entry);

        for (const [index, item] of entries.entries()) {
            const img = document.createElement('img');
            img.alt = this.name(item.path);
            img.draggable = this.canWrite;
            img.dataset.mediaIndex = String(index);
            img.style.transform = `translate(calc(${Math.min(index, 7) * 24}px * var(--design-docs-scale, 1)),calc(${(index % 2) * 6}px * var(--design-docs-scale, 1))) rotate(${imageAngle(item.path) * (entries.length > 1 ? 2 : 1)}deg)`;
            img.style.zIndex = index;
            this.thumbnail(img, item.path);
            button.append(img);
            if (entries.length === 1 && isArt(item.path)) {
                this.resolve(item.path).then(
                    () => button.setAttribute('aria-label', `Open ${this.name(item.path)}`),
                    () => {}
                );
            }
        }

        if (entries.length > 1) {
            const count = document.createElement('span');
            count.className = 'design-docs-stack-count';
            count.textContent = String(entries.length);
            button.append(count);
        }

        let front = entries.length - 1;
        button.addEventListener('click', event => {
            const clicked = event.target.closest('img[data-media-index]');
            this.open(
                references,
                selected => {
                    front = selected;
                    [...button.querySelectorAll('img')].forEach((img, i) => {
                        img.style.zIndex = i === selected ? entries.length + 1 : i;
                    });
                },
                clicked ? Number(clicked.dataset.mediaIndex) : front,
                selected => button.querySelector(`img[data-media-index="${selected}"]`)
            );
        });

        button.addEventListener('dragstart', event => {
            if (!this.canWrite) {
                event.preventDefault();
                return;
            }
            const item = event.target.closest('img[data-media-index]');
            if (item) {
                this.dragged = references[Number(item.dataset.mediaIndex)];
            } else {
                const raw = this.actions.text?.(entries[0].from, entries.at(-1).to) ??
                    entries.map(e => e.raw).join(' ');
                this.dragged = this.actions.reference?.({ from: entries[0].from, to: entries.at(-1).to, raw }) ?? null;
            }
            event.dataTransfer.setData('application/x-solo-design-doc-media', 'move');
            event.dataTransfer.effectAllowed = 'move';
        });

        button.addEventListener('dragend', () => {
            this.dragged = null;
        });

        button.addEventListener('contextmenu', async event => {
            if (!this.canWrite || entries[0].sketch) {
                return;
            }
            event.preventDefault();
            if (await this.bridge.invokeMethodAsync('ImageMenu', entries[0].path, event.clientX, event.clientY)) {
                this.replace(entries[0].path);
            }
        });

        return button;
    }

    release(button) {
        for (const entry of this.cards) {
            if (entry.button === button) {
                this.cards.delete(entry);
            }
        }
    }

    async open(references, onSelection = () => {}, initialIndex = 0, sourceFor = () => null, options = {}) {
        this.closeViewer?.();
        const dialog = document.createElement('dialog');
        dialog.className = 'design-docs-image-viewer';
        dialog.setAttribute('aria-label', 'Attachments');
        this.dialog = dialog;
        this.viewerFixed = options.remove === false;

        let index = initialIndex;
        let request = 0;
        let closing = false;
        let closed = false;
        let presented = false;
        let flight;
        let hiddenSource;
        let closingTask;
        const items = [...references];
        const duration = matchMedia('(prefers-reduced-motion: reduce)').matches ? 0 : 260;

        const restoreSource = () => {
            if (hiddenSource) {
                hiddenSource.style.visibility = '';
                hiddenSource = null;
            }
        };

        const sourceTransform = () => {
            const source = sourceFor(references.indexOf(items[index]));
            if (!source?.isConnected || !image.naturalWidth) {
                return null;
            }
            const from = source.getBoundingClientRect();
            const to = image.getBoundingClientRect();
            const style = getComputedStyle(source);
            if (!to.width || !to.height || !from.width || !from.height) {
                return null;
            }
            const width = source.clientWidth - parseFloat(style.paddingLeft) - parseFloat(style.paddingRight);
            const height = source.clientHeight - parseFloat(style.paddingTop) - parseFloat(style.paddingBottom);
            const scale = Math.min(width / image.naturalWidth, height / image.naturalHeight) * image.naturalWidth / to.width;
            const matrix = new DOMMatrixReadOnly(style.transform === 'none' ? undefined : style.transform);
            const angle = (Math.atan2(matrix.b, matrix.a) * 180) / Math.PI;
            hiddenSource = source;
            return `translate(${from.x + from.width / 2 - to.x - to.width / 2}px,${from.y + from.height / 2 - to.y - to.height / 2}px) rotate(${angle}deg) scale(${scale})`;
        };

        const cleanup = () => {
            if (closed) {
                return;
            }
            closed = true;
            ++request;
            flight?.cancel();
            restoreSource();
            this.actions.viewer?.(null);
            dialog.remove();
            if (this.dialog === dialog) {
                this.dialog = null;
                this.refreshViewer = null;
                this.closeViewer = null;
            }
        };

        const finish = () => {
            if (dialog.open) {
                dialog.close();
            }
            cleanup();
        };

        const dismiss = () => {
            closingTask ??= (async () => {
                if (closed) {
                    return;
                }
                closing = true;
                ++request;
                dialog.dataset.phase = 'closing';
                const current = getComputedStyle(image).transform;
                flight?.cancel();
                const transform = presented ? sourceTransform() : null;
                if (hiddenSource) {
                    hiddenSource.style.visibility = 'hidden';
                }
                dialog.classList.remove('is-presented');
                const keyframes = transform
                    ? [{ transform: current, opacity: 1 }, { transform, opacity: 1 }]
                    : [{ opacity: 1 }, { opacity: 0 }];
                flight = image.animate(keyframes, { duration, easing: 'cubic-bezier(.4,0,.2,1)', fill: 'both' });
                await Promise.allSettled([flight.finished, new Promise(resolve => setTimeout(resolve, duration))]);
                finish();
            })();
            return closingTask;
        };

        this.closeViewer = finish;

        const header = document.createElement('header');
        const label = document.createElement('span');
        const counter = document.createElement('span');
        const stage = document.createElement('div');
        stage.className = 'design-docs-viewer-stage';
        const image = document.createElement('img');
        image.draggable = false;
        const caption = document.createElement('p');
        caption.className = 'design-docs-viewer-error';
        caption.hidden = true;
        const footer = document.createElement('footer');

        const control = (icon, name, action) => {
            const b = document.createElement('button');
            b.type = 'button';
            b.className = 'mud-button-root mud-icon-button mud-icon-button-size-medium mud-ripple';
            b.setAttribute('aria-label', name);
            b.title = name;
            b.onclick = action;
            const svg = document.createElementNS('http://www.w3.org/2000/svg', 'svg');
            svg.setAttribute('viewBox', '0 0 24 24');
            svg.setAttribute('aria-hidden', 'true');
            svg.classList.add('mud-icon-root', 'mud-svg-icon');
            svg.innerHTML = this.actions.icons?.[icon] ?? '';
            b.append(svg);
            return b;
        };

        const close = control('close', 'Close viewer', () => dismiss());
        close.classList.add('design-docs-viewer-close');
        const previous = control('previous', 'Previous attachment', () => show(index - 1));
        previous.classList.add('design-docs-viewer-previous');
        const next = control('next', 'Next attachment', () => show(index + 1));
        next.classList.add('design-docs-viewer-next');
        const edit = control('edit', 'Edit sketch', async () => {
            const path = items[index].path;
            await dismiss();
            if (this.disposed) {
                return;
            }
            await this.bridge.invokeMethodAsync('OpenSketch', path.slice(0, -7));
        });

        let confirming = false;
        const remove = control('remove', 'Remove attachment', async () => {
            if (!this.canWrite || confirming || closing || closed) {
                return;
            }
            const item = items[index];
            confirming = true;
            remove.disabled = true;
            let removed = false;
            try {
                removed = await this.beneath(() => this.remove(item));
            } catch (e) {
                if (!this.disposed) {
                    this.status(e.message);
                }
            } finally {
                confirming = false;
                remove.disabled = false;
                if (!closed && !closing) {
                    remove.focus();
                }
            }
            if (!removed || closing || closed) {
                return;
            }
            items.splice(items.indexOf(item), 1);
            if (!items.length) {
                dismiss();
                return;
            }
            show(Math.min(index, items.length - 1));
        });
        remove.classList.add('design-docs-viewer-remove');

        const download = control('download', 'Download attachment', async () => {
            try {
                const item = items[index];
                if (isArt(item.path)) {
                    const art = this.art.get(item.path);
                    if (art) {
                        await saveArt(art.current.fileId, art.fileName);
                    }
                    return;
                }
                const a = document.createElement('a');
                a.href = await this.resolve(item.path);
                a.download = item.sketch ? attachmentName(item.path).replace(/\.sketch$/i, '.png') : attachmentName(item.path);
                document.body.append(a);
                a.click();
                a.remove();
            } catch (e) {
                this.status(e.message);
            }
        });

        const replace = control('replace', 'Replace image', () => this.replace(items[index].path));
        replace.classList.add('design-docs-viewer-replace');

        const history = control('history', 'Version history', async () => {
            const art = this.art.get(items[index].path);
            if (!art || closing || closed) {
                return;
            }
            await this.beneath(() => this.bridge.invokeMethodAsync('ArtHistory', art.id));
            if (!closed && !closing) {
                history.focus();
            }
        });

        const editIn = (name, choose) => control(choose ? 'choose' : 'brush', name, () => {
            const art = this.art.get(items[index].path);
            if (art && this.canWrite) {
                this.actions.editArt?.(art, choose, question => this.beneath(question));
            }
        });
        const brush = editIn('Edit in app', false);
        const choose = editIn('Change app…', true);
        choose.classList.add('design-docs-viewer-choose');

        const conflict = document.createElement('div');
        conflict.className = 'design-docs-viewer-conflict';
        conflict.setAttribute('role', 'group');
        conflict.setAttribute('aria-label', 'Two versions');

        let ownerNote = null;
        const owner = control('owner', 'Open owning note', async () => {
            const target = ownerNote;
            if (!target || closing || closed) {
                return;
            }
            await dismiss();
            if (!this.disposed) {
                await this.bridge.invokeMethodAsync('OpenNote', target.url);
            }
        });
        owner.hidden = true;

        const showOwner = async (item, serial) => {
            let found = null;
            try {
                found = await this.bridge.invokeMethodAsync(
                    'AttachmentOwner',
                    item.path,
                    Boolean(item.sketch),
                    this.identities.get(item.path) ?? null
                );
            } catch {
            }
            if (serial !== request || closed) {
                return;
            }
            ownerNote = found;
            owner.hidden = !found;
            const text = found ? `Open “${found.name}”` : 'Open owning note';
            owner.setAttribute('aria-label', text);
            owner.title = text;
        };

        this.refreshViewer = matches => {
            if (matches(items[index].path)) {
                return show(index);
            }
        };

        const show = async position => {
            if (closing || closed) {
                return;
            }
            if (presented) {
                flight?.cancel();
                restoreSource();
                dialog.dataset.phase = 'open';
            }
            index = (position + items.length) % items.length;
            const item = items[index];
            const serial = ++request;
            this.viewerSketch = item.sketch;
            onSelection(references.indexOf(item));

            const art = isArt(item.path);
            label.textContent = this.name(item.path);
            counter.textContent = `${index + 1} / ${items.length}`;
            image.alt = this.name(item.path);
            image.style.visibility = 'hidden';
            caption.hidden = true;
            conflict.hidden = true;
            history.hidden = !art;
            previous.hidden = next.hidden = items.length < 2;
            edit.hidden = !item.sketch;
            remove.hidden = !this.canWrite || this.viewerFixed;
            owner.hidden = true;
            ownerNote = null;
            replace.hidden = !this.canWrite || item.sketch;
            brush.hidden = choose.hidden = !art || !this.canWrite || !this.actions.canEditArt?.();
            replace.title = art ? 'Replace concept art' : 'Replace image';
            replace.setAttribute('aria-label', replace.title);
            let downloadLabel = 'Download image';
            if (item.sketch) {
                downloadLabel = 'Export sketch PNG';
            } else if (art) {
                downloadLabel = 'Download original';
            }
            download.title = downloadLabel;
            download.setAttribute('aria-label', download.title);

            try {
                const url = await this.resolve(item.path);
                if (serial !== request || !dialog.open || closing) {
                    return;
                }
                showOwner(item, serial);
                if (art) {
                    label.textContent = image.alt = this.name(item.path);
                    this.offerChoice(conflict, item.path, image, url);
                }
                image.src = url;
                await image.decode();
                if (serial !== request || !dialog.open || closing) {
                    return;
                }
                if (!presented) {
                    const transform = sourceTransform();
                    await new Promise(requestAnimationFrame);
                    if (closed || closing) {
                        return;
                    }
                    presented = true;
                    dialog.dataset.phase = 'opening';
                    dialog.classList.add('is-presented');
                    if (hiddenSource) {
                        hiddenSource.style.visibility = 'hidden';
                    }
                    const keyframes = transform
                        ? [{ transform, opacity: 1 }, { transform: 'none', opacity: 1 }]
                        : [{ opacity: 0 }, { opacity: 1 }];
                    const opening = image.animate(keyframes, { duration, easing: 'cubic-bezier(.2,0,0,1)', fill: 'both' });
                    flight = opening;
                    image.style.visibility = '';
                    await opening.finished.catch(() => {});
                    if (!closing && !closed && flight === opening) {
                        restoreSource();
                        opening.cancel();
                        dialog.dataset.phase = 'open';
                    }
                } else {
                    image.style.visibility = '';
                }
            } catch (e) {
                if (serial === request && !closed) {
                    caption.textContent = e.message;
                    caption.hidden = false;
                    dialog.classList.add('is-presented');
                }
            }
        };

        header.append(label, counter, close);
        stage.append(previous, image, caption, next);
        footer.append(owner, download, history, replace, edit, brush, choose, remove);
        dialog.append(header, conflict, stage, footer);
        dialog.addEventListener('click', event => {
            if (event.target === dialog || event.target === stage) {
                dismiss();
            }
        });
        dialog.addEventListener('cancel', event => {
            event.preventDefault();
            dismiss();
        });
        dialog.addEventListener('keydown', event => {
            if (event.key === 'ArrowLeft' || event.key === 'ArrowRight') {
                event.preventDefault();
                event.stopPropagation();
                show(index + (event.key === 'ArrowLeft' ? -1 : 1));
            }
        });

        let start;
        image.addEventListener('pointerdown', event => {
            start = event.clientX;
            image.setPointerCapture(event.pointerId);
        });
        image.addEventListener('pointerup', event => {
            if (start !== undefined && Math.abs(event.clientX - start) > 40) {
                show(index + (event.clientX < start ? 1 : -1));
            }
            start = undefined;
        });
        image.addEventListener('pointercancel', () => {
            start = undefined;
        });
        dialog.addEventListener('close', () => {
            if (!dialog.open) {
                cleanup();
            }
        });

        document.body.append(dialog);
        dialog.showModal();
        this.actions.viewer?.(dialog);
        close.focus();
        await show(initialIndex);
    }

    offerChoice(bar, path, image, url) {
        const art = this.art.get(path);
        const other = art?.conflicts[0];
        bar.hidden = !other || !this.canWrite;
        if (bar.hidden) {
            return;
        }
        const text = document.createElement('p');
        const button = (label, action) => {
            const b = document.createElement('button');
            b.type = 'button';
            b.textContent = label;
            b.onclick = action;
            return b;
        };
        text.textContent = other.mine
            ? `${art.current.author} replaced this before your version arrived. Yours is kept beside it.`
            : `${other.author} replaced an older version of this. It is kept beside this one.`;
        const names = other.mine
            ? ['Show mine', 'Show theirs', 'Use mine', 'Keep theirs']
            : ['Show the other', 'Show current', 'Use the other', 'Keep current'];
        let shown = false;
        const compare = button(names[0], async () => {
            try {
                const next = shown ? url : URL.createObjectURL(await this.artImage(other, other.name));
                if (!bar.isConnected) {
                    return;
                }
                if (image.src !== url) {
                    URL.revokeObjectURL(image.src);
                }
                image.src = next;
                shown = !shown;
                compare.textContent = names[shown ? 1 : 0];
            } catch (e) {
                this.status(e.message);
            }
        });
        const settle = method => async () => {
            for (const b of bar.querySelectorAll('button')) {
                b.disabled = true;
            }
            const { error } = await this.bridge.invokeMethodAsync(method, art.id, other.id, art.current.id);
            if (error) {
                this.status(error);
            }
            if (!this.disposed) {
                await this.refresh(item => item === path);
            }
        };
        bar.replaceChildren(text, compare, button(names[2], settle('UseArtVersion')), button(names[3], settle('KeepArt')));
    }

    replace(path) {
        if (!isArt(path)) {
            return this.choose(path);
        }
        const art = this.art.get(path);
        if (this.canWrite && art) {
            this.actions.replaceArt?.(art);
        }
    }

    choose(replace) {
        const input = document.createElement('input');
        input.type = 'file';
        input.accept = 'image/*';
        input.hidden = true;
        document.body.append(input);
        this.inputs.add(input);
        input.addEventListener('change', () => {
            if (input.files[0]) {
                this.upload(input.files[0], replace);
            }
            input.remove();
            this.inputs.delete(input);
        }, { once: true });
        input.addEventListener('cancel', () => {
            input.remove();
            this.inputs.delete(input);
        }, { once: true });
        input.click();
    }

    async upload(file, path) {
        if (!this.canWrite || this.disposed) {
            return;
        }
        try {
            const image = await prepareImage(file);
            if (this.disposed) {
                return;
            }
            await this.bridge.invokeMethodAsync('UploadImage', image.bytes, image.type, path, true);
            if (!this.disposed) {
                await this.refresh(item => item === path);
            }
        } catch (e) {
            if (!this.disposed) {
                this.status(e.message);
            }
        }
    }

    async add(picture, fileName, insert) {
        if (!this.canWrite || this.disposed) {
            return;
        }
        try {
            const name = (fileName ?? 'image').replace(/\.[^.]+$/, '').replace(/[^\p{L}\p{N}_-]/gu, '-').slice(0, 80) || 'image';
            const stored = await this.bridge.invokeMethodAsync(
                'UploadImage',
                new Uint8Array(await picture.arrayBuffer()),
                picture.type,
                `${name}.${picture.type === 'image/webp' ? 'webp' : 'jpg'}`,
                false
            );
            if (!this.disposed && !insert(`![[${stored}]]`)) {
                this.status('The image was added. Insert it from Attachments.');
            }
        } catch (e) {
            if (!this.disposed) {
                this.status(e.message);
            }
        }
    }

    spinner() {
        const color = globalThis.document
            ? getComputedStyle(document.body).getPropertyValue('--mud-palette-primary').trim()
            : '';
        const still = Boolean(globalThis.matchMedia?.('(prefers-reduced-motion: reduce)').matches);
        return loadingPreview(/^[#\w(),.%\s-]+$/.test(color) ? color : undefined, still);
    }

    thumbnail(image, path) {
        const revision = this.revisions.get(path);
        const name = this.name(path);
        image.dataset.loading = '';
        image.src = this.spinner();
        image.alt = `Loading ${name}`;
        this.resolve(path)
            .then(url => {
                if (!this.disposed && this.revisions.get(path) === revision) {
                    image.src = url;
                    image.alt = this.name(path);
                    delete image.dataset.loading;
                }
            })
            .catch(() => {
                if (!this.disposed && this.revisions.get(path) === revision) {
                    delete image.dataset.loading;
                    image.removeAttribute('src');
                    image.alt = `Unavailable: ${name}`;
                }
            });
    }

    async refresh(matches = () => true, viewer = true) {
        const paths = new Set([
            ...this.cache.keys(),
            ...[...this.cards].flatMap(card => card.entries.map(item => item.path)),
        ]);
        for (const path of paths) {
            if (matches(path)) {
                this.revisions.set(path, (this.revisions.get(path) ?? 0) + 1);
            }
        }
        for (const path of [...this.identities.keys()]) {
            if (matches(path)) {
                this.identities.delete(path);
            }
        }
        for (const [path, promise] of this.cache) {
            if (matches(path)) {
                this.cache.delete(path);
                promise.then(url => URL.revokeObjectURL(url)).catch(() => {});
            }
        }
        if (viewer && this.dialog?.open) {
            this.refreshViewer?.(matches);
        }
        for (const entry of [...this.cards]) {
            if (!entry.button.isConnected) {
                this.cards.delete(entry);
                continue;
            }
            const images = entry.button.querySelectorAll('img');
            entry.entries.forEach((item, i) => {
                if (matches(item.path)) {
                    this.thumbnail(images[i], item.path);
                }
            });
        }
    }

    dispose() {
        this.disposed = true;
        for (const input of this.inputs) {
            input.remove();
        }
        this.inputs.clear();
        this.closeViewer?.();
        for (const promise of this.cache.values()) {
            promise.then(url => URL.revokeObjectURL(url)).catch(() => {});
        }
        this.cache.clear();
        this.identities.clear();
        this.art.clear();
        this.cards.clear();
        this.revisions.clear();
    }
}
