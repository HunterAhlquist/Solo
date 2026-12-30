import { artPanel,artPreview,artRow,fileSize } from './art.js';
import { ELSEWHERE,artFiles,artId,openArt } from '../offline/art.js';

// Art open in an app of the person's own (docs: the desktop shell's editFile, which keeps the file,
// opens it and says when it was saved). Every save there becomes the art's version here, whatever
// page Solo is on by then. The shell remembers what the file is by `tag`, so an edit that couldn't
// be sent, or was made while Solo was closed, is found again on the next start.
const SITTING=10*60000,CHUNK=8*1024*1024;
const readable=error=>String(error?.message??error).split('\n')[0].replace(/^Error invoking remote method '[^']*': (Error: )?/,'');
const tagOf=edit=>{try{return JSON.parse(edit.tag);}catch{return {};}};

export class ArtEdits {
    // ask(method,path,body) reaches the instance, or this device where the vault is downloaded.
    constructor(bridge,{userId,ask,native=globalThis.soloDesktop?.editFile,files=artFiles,preview=artPreview,open=openArt,again=60000}) {
        Object.assign(this,{bridge,userId,ask,native,files,preview,open,again});
        this.disposed=false;this.saves=new Map();this.offers=new Map();this.told=new Set();this.starting=new Set();
        this.event=({detail})=>this.heard(detail);
        // What this device sent has an id of the instance's now. A tag that outlives the page has to know it by that.
        this.became=({detail})=>this.renamed(detail).catch(()=>{});
        addEventListener('solo:edit-file',this.event);addEventListener('solo-docs-art-sent',this.became);
    }
    async start() {
        for(const edit of await this.mine())if(edit.changed)this.offer(edit);
    }
    async mine(){return (await this.native.list()).filter(edit=>tagOf(edit).userId===this.userId);}
    root(tag){return `api/ext/design-docs/projects/${tag.projectId}/vaults/${tag.vaultId}/art`;}

    // Opens the art's file in the app chosen for its type. A copy that is open already is gone on with,
    // unless the note has moved on and nothing in the copy would be lost by starting over from that.
    // `beneath` runs what asks something, for a viewer that would cover the question.
    async edit(place,art,choose=false,beneath=question=>question()) {
        if(this.starting.has(art.id))return;this.starting.add(art.id);
        const stop=new AbortController();let ui,made;
        try{
            let edit=(await this.mine()).find(e=>artId(tagOf(e).artId)===art.id);
            const moved=edit&&artId(tagOf(edit).basis)!==art.current.id;
            // What an app saved beside the file goes with it as well, and may be the only copy of somebody's work.
            // One that is being written at this moment is about to be a change.
            if(edit?.changed||moved&&(edit.busy||edit.beside?.length)){
                const choice=await beneath(()=>this.bridge.invokeMethodAsync('ChooseEdit',art.title,!!edit.changed||!!edit.busy,edit.beside??[]));if(!choice)return;
                if(choice==='current'){await this.drop(edit.id);edit=null;}
            }else if(moved){await this.drop(edit.id);edit=null;}
            if(!edit){
                ui=artRow(art.fileName);ui.bar.value=0;ui.cancel.onclick=()=>stop.abort();ui.state.textContent='Getting the file…';
                const size=art.current.size;
                made=await this.native.begin({name:art.fileName,size,tag:JSON.stringify({userId:this.userId,...place,artId:art.id,title:art.title,basis:art.current.id})});
                const response=await this.open(art.current.fileId,{signal:stop.signal}),reader=response.body.getReader();
                let chunks=[],held=0,sent=0;
                const pass=async()=>{if(!held)return;const bytes=new Uint8Array(await new Blob(chunks).arrayBuffer());chunks=[];sent+=held;held=0;await this.native.add(made,bytes);ui.bar.value=sent/size;ui.state.textContent=`${fileSize(sent)} of ${fileSize(size)}`;};
                while (true) {
                    const { done, value } = await reader.read();
                    stop.signal.throwIfAborted();
                    if (done) break;
                    chunks.push(value);
                    held += value.length;
                    if (held >= CHUNK / 2) await pass();
                }
                await pass();ui.row.remove();
            }
            if(await this.native.open(edit?.id??made,choose))made=null;
        }catch(error){if(!stop.signal.aborted)await this.bridge.invokeMethodAsync('EditProblem',readable(error));}
        finally{ui?.row.remove();this.starting.delete(art.id);if(made)await this.native.forget(made).catch(()=>{});}
    }
    async drop(id){this.offers.get(id)?.remove();this.offers.delete(id);this.saves.get(id)?.stop.abort();await this.native.forget(id);}

    heard(detail) {
        const tag=tagOf(detail);if(this.disposed||tag.userId!==this.userId)return;
        if(detail.kind==='changed')this.save({id:detail.id,name:detail.name,tag:detail.tag,changed:detail.changed});
        if(detail.kind==='beside')this.beside(detail);
    }
    question(name,text,yes,no) {
        const ui=artRow(name);ui.state.textContent=text;ui.bar.hidden=true;ui.retry.hidden=false;ui.retry.textContent=yes[0];ui.cancel.textContent=no[0];
        const answer=action=>()=>{ui.row.remove();Promise.resolve(action()).catch(error=>this.bridge.invokeMethodAsync('EditProblem',readable(error)));};
        ui.retry.onclick=answer(yes[1]);ui.cancel.onclick=answer(no[1]);return ui.row;
    }
    // Nothing is sent by itself that was changed while nobody was looking: it may be days old.
    offer(edit) {
        this.offers.get(edit.id)?.remove();
        this.offers.set(edit.id,this.question(tagOf(edit).title??edit.name,'Changed in another app, and not uploaded yet.',
            ['Upload',()=>{this.offers.delete(edit.id);return this.save(edit);}],['Not now',()=>{this.offers.delete(edit.id);}]));
    }
    // Some apps open a format but only save their own, next to it.
    beside(detail) {
        const key=detail.id+'|'+detail.other;if(this.told.has(key))return;this.told.add(key);
        this.question(detail.other,`Saved beside ${detail.name}. Use it as the concept art?`,['Use it',()=>this.native.beside(detail.id,detail.other,true)],['Ignore',()=>this.native.beside(detail.id,detail.other,false)]);
    }
    // One upload at a time for each file. A save during one makes that one pointless, and takes its place.
    save(edit) {
        this.offers.get(edit.id)?.remove();this.offers.delete(edit.id);
        const before=this.saves.get(edit.id);before?.stop.abort();
        const save={stop:new AbortController()};this.saves.set(edit.id,save);
        save.done=(async()=>{await before?.done;if(!save.stop.signal.aborted)await this.send(edit,save.stop.signal);})()
            .finally(()=>{if(this.saves.get(edit.id)===save)this.saves.delete(edit.id);});
        return save.done;
    }
    async send(edit,signal) {
        let tag=tagOf(edit),files,file,preview,source=null,kept=false,picture=null,posting=false,unheard=false;const {hash,size}=edit.changed,started=new Map(),pending=new Set();
        const ui=artRow(tag.title??edit.name),say=(text,share)=>{ui.state.textContent=text;if(share===undefined)ui.bar.removeAttribute('value');else ui.bar.value=share;};
        ui.cancel.hidden=true;signal.addEventListener('abort',()=>ui.row.remove(),{once:true});
        const store=async(blob,name,progress)=>{
            const stored=await files.upload(blob,{projectId:tag.projectId,extensionId:'design-docs',name,signal,resume:started.get(blob),onStarted:id=>{started.set(blob,id);pending.add(id);},onProgress:progress});
            pending.delete(started.get(blob));if(blob===file)kept=!!stored.local;return stored.id;
        };
        try {
            while (true) {
                try {
                    say('Reading the file…');
                    if(!file){
                        const parts=[];for(let at=0;at<size;at+=CHUNK){parts.push(new Blob([await this.native.read(edit.id,hash,at,CHUNK)]));signal.throwIfAborted();}
                        file=new File(parts,edit.name);if(file.size!==size)throw new Error('The file was saved again.');
                        preview=await this.preview(file);signal.throwIfAborted();
                    }
                    // The save before this one may have settled what it is based on.
                    const latest=(await this.native.list()).find(e=>e.id===edit.id);if(!latest)return;tag=tagOf(latest);
                    let art=(await this.ask('GET',this.root(tag))).art.find(a=>a.id===artId(tag.artId));
                    if(!art)throw Object.assign(new Error('This concept art was deleted. Your file is still open in its app; save it somewhere else to keep it.'),{status:404});
                    files??=await this.files(tag.vaultId);
                    if(!files)throw Object.assign(new Error('This instance has no file storage.'),{status:409});
                    const post=({file,preview,basis,again})=>this.ask('POST',`${this.root(tag)}/${art.id}/versions`,{fileId:file,previewFileId:preview,baseVersionId:basis,again});
                    // An earlier save was sent and its answer never came. The instance knows the file again if it has it, so asking once
                    // more says what became of it; what this one is made from isn't known before that.
                    if(tag.trying&&tag.trying.file!==source){
                        let answer=null;
                        // A save that can be kept on this device doesn't wait for a connection to find out.
                        try{answer=await post(tag.trying);}catch(error){if(error.status!==400&&!files.local)throw error;}
                        tag=await this.landed(edit,tag,answer,tag.trying);art=answer??art;signal.throwIfAborted();
                    }
                    source??=await store(file,edit.name,files.local?undefined:(done,total)=>done?say(`${fileSize(done)} of ${fileSize(total)}`,done/total):say(`Uploading ${fileSize(size)}…`));
                    const basis=artId(tag.basis),from=[art.current,...art.conflicts].find(v=>v.id===basis)??art.current;
                    // Asking for a picture at every save would be unbearable, so the one there is stays.
                    if(preview)picture??=await store(preview,'preview.'+(preview.type.split('/')[1]??'png'));else picture=from.previewFileId??null;
                    say('Finishing…');signal.throwIfAborted();
                    const attempt=tag.trying??{file:source,preview:picture,basis,again:!!tag.since&&(tag.beside||Date.now()-tag.since<SITTING)};
                    // What is kept on this device first is never in doubt. For want of room it may have gone straight to the instance after all.
                    if(!tag.trying&&!kept){tag={...tag,trying:attempt};await this.native.tag(edit.id,JSON.stringify(tag));}
                    posting=true;const result=await post(attempt);posting=false;
                    await this.landed(edit,tag,result,attempt,hash);
                    if(!preview&&picture&&!this.told.has(edit.id)){this.told.add(edit.id);await this.bridge.invokeMethodAsync('EditNotice',`“${result.title}” is saved. Its picture in the note stays as it was, because Solo can’t read one from this type of file.`);}
                    return;
                }catch(error){
                    // The app is in front, not Solo: what may pass by itself is tried again without being told to.
                    const refused=error.status>=400&&error.status<500&&![408,429].includes(error.status);
                    // Refused the first time it was sent, nothing came of it. Refused only after an answer was lost, something may have.
                    if(posting&&refused&&!unheard){tag={...tag,trying:undefined};await this.native.tag(edit.id,JSON.stringify(tag)).catch(()=>{});}
                    // Only now, and with nothing to wait for after it: a save that took this one's place meanwhile is waiting for it to end.
                    if(signal.aborted||this.disposed)return;
                    unheard=!refused&&(posting||unheard);posting=false;if(refused){source=null;picture=null;}
                    say(readable(error));ui.row.dataset.failed='';ui.retry.hidden=false;ui.cancel.hidden=false;ui.cancel.textContent='Not now';
                    const go=await new Promise(resolve=>{
                        const timer=refused?0:setTimeout(()=>resolve(true),this.again),settle=value=>{clearTimeout(timer);removeEventListener('online',retry);resolve(value);},retry=()=>settle(true);
                        if(!refused)addEventListener('online',retry);
                        ui.retry.onclick=retry;ui.cancel.onclick=()=>settle(false);signal.addEventListener('abort',()=>settle(false),{once:true});
                    });
                    if(!go||this.disposed)return;
                    delete ui.row.dataset.failed;ui.retry.hidden=ui.cancel.hidden=true;
                }
            }
        }finally{ui.row.remove();for(const id of pending)Promise.resolve(files?.cancel(id)).catch(()=>{});}
    }
    // Notes what an upload became: `answer` is the art after it, or null where that can't be told. `hash` is the save's, when it is this one.
    async landed(edit,tag,answer,{file,again},hash=null) {
        // Someone may have put another in its place before the answer came. That one is still to be seen, and isn't gone on from;
        // nor is what this was made from, which they may have gone back to.
        const own=answer?.conflicts.find(v=>v.fileId===file),made=own??(answer?.current.fileId===file?answer.current:null);
        const next={...tag,trying:undefined,artId:answer?.id??tag.artId,title:answer?.title??tag.title,basis:made?.id??ELSEWHERE,since:again&&!tag.beside?tag.since:Date.now(),beside:!!own};
        if(hash)await this.native.sent(edit.id,hash,JSON.stringify(next));else await this.native.tag(edit.id,JSON.stringify(next));
        if(answer)dispatchEvent(new CustomEvent('solo-docs-art',{detail:{vaultId:tag.vaultId,path:answer.path}}));
        if(own&&!tag.beside)await this.bridge.invokeMethodAsync('EditProblem',`Someone else replaced “${next.title}” while you were working on it. Both versions are kept. Open it to choose one.`);
        return next;
    }
    async renamed({ids}) {
        const now=new Map(ids);
        for(const edit of await this.mine()){
            const tag=tagOf(edit);if(!now.has(tag.basis)&&!now.has(tag.artId))continue;
            await this.native.tag(edit.id,JSON.stringify({...tag,basis:now.get(tag.basis)??tag.basis,artId:now.get(tag.artId)??tag.artId}));
        }
    }
    dispose() {
        this.disposed=true;removeEventListener('solo:edit-file',this.event);removeEventListener('solo-docs-art-sent',this.became);
        for(const save of this.saves.values())save.stop.abort();for(const row of this.offers.values())row.remove();
    }
}

let edits=null;
export const canEditArt=()=>!!edits;
export const editArt=(place,art,choose,beneath)=>edits?.edit(place,art,choose,beneath);
export async function startEditing(bridge,options) {
    edits?.dispose();edits=null;if(!globalThis.soloDesktop?.editFile)return null;
    const mine=edits=new ArtEdits(bridge,options);artPanel();mine.start().catch(()=>{});
    return {dispose(){mine.dispose();if(edits===mine)edits=null;}};
}
