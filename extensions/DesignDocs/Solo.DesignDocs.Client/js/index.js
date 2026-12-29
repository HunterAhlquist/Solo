export function ensureStyles(url) {
    if (document.querySelector('link[data-design-docs]')) return;
    const link = document.createElement('link');
    link.rel = 'stylesheet';
    link.href = url;
    link.dataset.designDocs = '';
    document.head.append(link);
}
export { mountEditor } from './editor/index.js';
export { mountSketch } from './sketch/index.js';
export { createTransfer } from './io/vault.js';

export { mountTree } from './tree.js';
export const isNarrowWorkspace=()=>matchMedia('(max-width:1000px)').matches;

export { loadVaultPreferences,saveVaultPreferences } from './preferences.js';
import {touchSupported,pressureSeen} from './sketch/pressure.js';
export const supportsTouch=()=>touchSupported(navigator);
export const hasPressure=()=>pressureSeen(globalThis.localStorage);

export {saveArt} from "./offline/art.js";
export {startOffline,offlineRequest,offlineAction,offlineStatus,offlineRoom} from "./offline/session.js";

import {docsRequest} from "./offline/session.js";
import {startEditing as edit} from "./media/edit.js";
export const startEditing=(bridge,userId)=>edit(bridge,{userId,ask:docsRequest});
