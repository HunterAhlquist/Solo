import { encodeImage,prepareImage } from './images.js';
import { attachmentName } from './vault-paths.js';
export const isArt=path=>/\.art$/i.test(path);
export const artTitle=path=>attachmentName(path).replace(/\.art$/i,'');

// What stands in for art without a preview: the kind of file it is.
export function artPlaceholder(fileName){
    const kind=/\.([a-z0-9]{1,10})$/i.exec(fileName??'')?.[1].toUpperCase()??'';
    return new Blob([`<svg xmlns="http://www.w3.org/2000/svg" width="640" height="640" viewBox="0 0 640 640"><rect width="640" height="640" rx="24" fill="#8882"/><rect x="180" y="150" width="280" height="340" rx="18" fill="none" stroke="#888" stroke-width="12"/><text x="320" y="345" text-anchor="middle" font-family="sans-serif" font-size="64" font-weight="600" fill="#888">${kind}</text><text x="320" y="560" text-anchor="middle" font-family="sans-serif" font-size="32" fill="#888">No preview</text></svg>`],{type:'image/svg+xml'});
}

const LIMIT=30000;
// The file's own picture, read in a worker so that a large one can't freeze the note, and given up on after a while.
function extracted(file){
    return new Promise(resolve=>{
        let worker,timer;const done=found=>{clearTimeout(timer);worker?.terminate();resolve(found);};
        try{
            const url=new URL('art-worker.js',import.meta.url);url.search=new URL(import.meta.url).search;
            worker=new Worker(url,{type:'module'});worker.onmessage=({data})=>done(data);worker.onerror=()=>done(null);worker.postMessage(file);
            timer=setTimeout(()=>done(null),LIMIT);
        }catch{done(null);}
    });
}
// A preview of the art as a Blob, or null when nobody but its app can read it. What the browser
// can show itself (PNG, JPEG, WebP, and TIFF or HEIC in Safari) needs no other help.
export async function artPreview(file,extract=extracted){
    const found=await extract(file);
    try{
        if(found?.pixels){
            const canvas=document.createElement('canvas');canvas.width=found.width;canvas.height=found.height;
            canvas.getContext('2d').putImageData(new ImageData(found.pixels,found.width,found.height),0,0);return await encodeImage(canvas);
        }
        const image=await prepareImage(found?.image??file);return new Blob([image.bytes],{type:image.type});
    }catch{return null;}
}
export const fileSize=bytes=>bytes<1e6?`${Math.max(1,Math.round(bytes/1e3))} KB`:bytes<1e9?`${(bytes/1e6).toFixed(bytes<1e7?1:0)} MB`:`${(bytes/1e9).toFixed(1)} GB`;

// What is on its way, in the corner of the page. There is one for everyone who has something to show there.
let panel=null;
export function artPanel(){
    if(!panel){panel=document.createElement('div');panel.className='design-docs-art-uploads';}
    if(!panel.isConnected)document.body.append(panel);
    return panel;
}
export function artRow(name) {
    const row=document.createElement('div'),text=document.createElement('div'),title=document.createElement('strong'),state=document.createElement('span'),bar=document.createElement('progress');
    const retry=document.createElement('button'),cancel=document.createElement('button');
    row.className='design-docs-art-upload';title.textContent=name;state.setAttribute('role','status');text.append(title,state,bar);
    retry.type=cancel.type='button';retry.textContent='Try again';retry.hidden=true;cancel.textContent='Cancel';row.append(text,retry,cancel);artPanel().append(row);
    return {row,title,state,bar,retry,cancel};
}

// Carries art from the person's disk to the note. The bytes go from the browser to Solo's file
// storage and only their ids reach the note's own code; nothing shows until everything arrived.
export class ArtUploads {
    constructor(bridge,projectId,{changed,modal,preview=artPreview,files=()=>globalThis.solo?.files}) {
        Object.assign(this,{bridge,projectId,changed,modal,preview,files});
        this.active=new Set();this.inputs=new Set();this.disposed=false;
        this.unload=event=>{if(this.active.size){event.preventDefault();event.returnValue='';}};
        addEventListener('beforeunload',this.unload);
    }
    // The viewer is a modal dialog: what lies outside it is out of reach while it is open.
    host(element){if(panel||element)(element??document.body).append(artPanel());}
    pick(accept,chosen,cancelled=()=>{},multiple=false) {
        const input=document.createElement('input');input.type='file';if(accept)input.accept=accept;input.multiple=multiple;input.hidden=true;document.body.append(input);this.inputs.add(input);
        const drop=()=>{input.remove();this.inputs.delete(input);};
        input.addEventListener('change',()=>{const files=[...input.files];drop();if(files.length)chosen(multiple?files:files[0]);else cancelled();},{once:true});
        input.addEventListener('cancel',()=>{drop();cancelled();},{once:true});input.click();
    }
    // Without a list of types: an iPad greys out every file whose type it doesn't know, and that is most art.
    // `replacing` is the art as it was shown when the person pressed the button.
    choose(replacing) {this.pick('',file=>this.add(file,{replacing}));}
    // `insert` puts new art in the note. `preview` is the picture where the file was read already, null when it holds none.
    async add(file,{replacing=null,insert=null,preview:given}) {
        if(this.disposed)return;
        const ui=artRow(file.name),stop=new AbortController(),upload={stop,ids:new Set()};this.active.add(upload);
        const say=(text,share)=>{ui.state.textContent=text;if(share===undefined)ui.bar.removeAttribute('value');else ui.bar.value=share;};
        ui.cancel.onclick=()=>stop.abort(new Error('cancelled'));
        // Every step that succeeded is remembered, so trying again carries on instead of starting over.
        let preview,previewId=null,sourceId;const started=new Map();
        // A downloaded vault keeps the file on this device and sends it when it can.
        let files;
        const send=async(blob,name,progress)=>{
            files??=await this.files();
            say(files.local?'Saving on this device…':progress?`Uploading ${fileSize(blob.size)}…`:'Adding the preview…');
            const stored=await files.upload(blob,{projectId:this.projectId,extensionId:'design-docs',name,signal:stop.signal,resume:started.get(blob),
                onStarted:id=>{started.set(blob,id);upload.ids.add(id);},onProgress:progress});
            upload.ids.delete(started.get(blob));return stored.id;
        };
        try {
            while (true) {
                try {
                    if (preview === undefined) {
                        say('Reading the file…');
                        preview = given === undefined ? await this.preview(file) : given;
                        stop.signal.throwIfAborted();
                        if (!preview) {
                            preview = await this.ask(file, replacing);
                            if (preview === undefined) return;
                        }
                    }
                    // Progress comes a whole piece at a time, so until the first has arrived there is nothing to measure.
                    if (!sourceId) {
                        sourceId = await send(file, file.name, (sent, total) => sent ? say(`${fileSize(sent)} of ${fileSize(total)}`, sent / total) : undefined);
                    }
                    if (preview === 'keep') {
                        previewId = replacing.current.previewFileId;
                    } else if (preview && !previewId) {
                        previewId = await send(preview, 'preview.' + (preview.type.split('/')[1] ?? 'png'), undefined);
                    }
                    say('Finishing…');
                    stop.signal.throwIfAborted();
                    const result = replacing
                        ? await this.bridge.invokeMethodAsync('ReplaceArt', replacing.id, sourceId, previewId, replacing.current.id)
                        : await this.bridge.invokeMethodAsync('AddArt', sourceId, previewId);
                    if (result.error) throw new Error(result.error);
                    if (this.disposed) return;
                    if (replacing) {
                        await this.changed(result.path);
                    } else if (!insert(`![[${result.path}]]`)) {
                        await this.bridge.invokeMethodAsync('Status', 'The concept art was added. Insert it from Attachments.');
                    }
                    return;
                } catch (error) {
                    if (stop.signal.aborted || this.disposed) return;
                    say(error.message);
                    ui.row.dataset.failed = '';
                    ui.retry.hidden = false;
                    await new Promise(resolve => {
                        ui.retry.onclick = resolve;
                        stop.signal.addEventListener('abort', resolve, { once: true });
                    });
                    if (stop.signal.aborted) return;
                    delete ui.row.dataset.failed;
                    ui.retry.hidden = true;
                }
            }
        } finally {
            ui.row.remove();this.active.delete(upload);
            // What was sent for nothing goes now rather than with the weekly sweep.
            for(const id of upload.ids)Promise.resolve(files?.cancel(id)).catch(()=>{});
        }
    }
    // The file holds no picture that can be read. A PNG from the artist does as well, and art without
    // a preview still opens in its app. Resolves to a Blob, 'keep', null for none, or undefined to stop.
    async ask(file, replacing) {
        let problem = null;
        while (true) {
            const answer = await this.modal(() =>
                this.bridge.invokeMethodAsync('AskForPreview', file.name, !!replacing?.current.previewFileId, problem));
            if (answer === 'keep') return 'keep';
            if (answer === 'none') return null;
            if (answer !== 'choose') return undefined;
            const image = await new Promise(resolve => this.pick('image/*', resolve, () => resolve(null)));
            if (!image) continue;
            try {
                const prepared = await prepareImage(image);
                return new Blob([prepared.bytes], { type: prepared.type });
            } catch {
                problem = image.name;
            }
        }
    }
    dispose() {
        this.disposed=true;for(const upload of this.active)upload.stop.abort(new Error('closed'));
        for(const input of this.inputs)input.remove();this.inputs.clear();this.host();removeEventListener('beforeunload',this.unload);
    }
}
