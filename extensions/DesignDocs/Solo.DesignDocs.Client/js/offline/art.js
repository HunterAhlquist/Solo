import { downloadPieces } from '../media/download.js';
import {DeviceStore,attachmentPath,order} from './store.js';

// Concept art on this device. Its files can be hundreds of megabytes, so they are kept apart from
// everything else in a download: in a database of their own, cut in pieces so that only one is ever
// in memory and a transfer carries on where it stopped, and moved by a runner of their own so that
// no note ever waits for them.
const PIECE=8*1024*1024;
const HOUR=3600000;
const REFUSED=[400,403,404,409,413,415];
// Named as what a version was made from, where that can't be the current one: the instance then keeps the two beside each other.
export const ELSEWHERE='00000000-0000-0000-0000-000000000000';
const full=error=>error?.name==='QuotaExceededError'||error?.cause?.name==='QuotaExceededError';
const noRoom=()=>Object.assign(new Error('This device has no room for the file.'),{full:true});

function downloadSize(response, offset, previousSize) {
    let size = Number(response.headers.get('Content-Length'));
    if (response.status === 206) {
        const range = /^bytes (\d+)-(\d+)\/(\d+)$/i.exec(response.headers.get('Content-Range'));
        if (!range || Number(range[1]) !== offset || Number(range[2]) !== Number(range[3]) - 1) {
            throw new RangeError('The download did not resume at the requested position.');
        }
        size = Number(range[3]);
    }
    if (!Number.isSafeInteger(size) || size <= 0 || (previousSize !== null && previousSize !== size)
        || (response.status === 206 && offset >= size)) {
        throw new RangeError('The instance sent an invalid file size.');
    }
    return size;
}

// 'art' holds what is still to send, 'files' what is here or on its way here, 'pieces' the bytes.
export class ArtStore extends DeviceStore {
    constructor(scope,indexedDB=globalThis.indexedDB){super(scope,'solo-design-docs-art-v1',['art','files','pieces'],indexedDB);}
    // Changes a row that may have gone meanwhile, without bringing it back.
    async change(name,id,edit){let row=null;await this.transaction([name],'readwrite',t=>{t[name].get(this.key(id)).onsuccess=e=>{row=e.target.result??null;if(row){edit(row);t[name].put(row);}};});return row;}
    async keep(vaultId,blob,{name,signal}={}){
        const id=crypto.randomUUID(),count=Math.max(1,Math.ceil(blob.size/PIECE));
        try{
            for(let n=0;n<count;n++){signal?.throwIfAborted();await this.put('pieces',{id:id+'|'+n,data:blob.slice(n*PIECE,(n+1)*PIECE)});}
            await this.put('files',{id,vaultId,storage:id,name,type:blob.type,size:blob.size,held:count,done:true,local:true,created:Date.now()});return id;
        } catch (error) {
            await this.transaction(['pieces'], 'readwrite', t => this.deletePieces(t.pieces, id, count)).catch(() => {});
            throw full(error) ? noRoom() : error;
        }
    }
    deletePieces(pieces, storage, count) {
        for (let n = 0; n < count; n++) pieces.delete(this.key(storage + '|' + n));
    }
    // The file as one Blob, which the browser reads from disk as it is used, or null when it isn't all here.
    async blob(id){
        const row=await this.get('files',id);if(!row?.done)return null;const parts=[];
        for(let n=0;n<row.held;n++){const piece=await this.get('pieces',row.storage+'|'+n);if(!piece)return null;parts.push(piece.data);}
        return new Blob(parts,{type:row.type});
    }
    async fetch(vaultId, id, { files, signal, progress } = {}) {
        let row = await this.get('files', id) ?? {
            id, vaultId, storage: id, type: '', size: null, held: 0, done: false, created: Date.now(),
        };
        if (row.done) return;

        // A resume offset must never be committed without the piece it counts.
        const save = async (piece, done) => {
            const next = { ...row, held: row.held + (piece ? 1 : 0), done };
            await this.transaction(['files', 'pieces'], 'readwrite', t => {
                if (piece) {
                    const key = row.storage + '|' + row.held;
                    t.pieces.put({ id: key, key: this.key(key), data: piece });
                }
                t.files.put({ ...next, key: this.key(id) });
            });
            row = next;
        };

        let failures = 0;
        while (true) {
            signal?.throwIfAborted();
            let offset = row.held * PIECE;
            if (offset === row.size) return save(null, true);
            const response = await files.open(id, { offset, signal });
            try {
                const size = downloadSize(response, offset, row.size);
                if (offset && response.status === 200) {
                    // A server that ignored Range sent the file from the beginning.
                    const reset = { ...row, held: 0 };
                    await this.transaction(['files', 'pieces'], 'readwrite', t => {
                        this.deletePieces(t.pieces, row.storage, row.held);
                        t.files.put({ ...reset, key: this.key(id) });
                    });
                    row = reset;
                    offset = 0;
                }
                row = { ...row, type: response.headers.get('Content-Type') ?? '', size };
                const pieces = downloadPieces(response.body, {
                    size: size - offset, pieceSize: PIECE, signal,
                    progress: received => progress?.(offset + received, size),
                });
                for await (const piece of pieces) {
                    await save(piece, row.held * PIECE + piece.size === size);
                }
                return;
            } catch (error) {
                await response.body?.cancel().catch(() => {});
                signal?.throwIfAborted();
                if (full(error)) throw noRoom();
                failures++;
                if (error instanceof RangeError || failures >= 5) throw error;
                await new Promise(resolve => setTimeout(resolve, Math.min(1000 * 2 ** failures, 15000)));
            }
        }
    }
    // An uploaded file goes on under the id the instance gave it, without its bytes being copied.
    async sent(op,result){
        const versions=[result.current,...result.conflicts],mine=versions.find(v=>v.fileId===op.sent.file);
        // Saved on in an app beside someone else's, it is its own version that the next save takes the place of.
        // Beside someone else's, or no longer there to see, it leaves theirs still to be seen by whoever made the next one.
        // Nor is what it was made from named then: somebody may have gone back to that, before this answer or after.
        const base=row=>mine&&(mine.id===result.current.id||row.again)?mine.id:ELSEWHERE;
        await this.transaction(['art','files'],'readwrite',t=>{
            for(const [local,stored] of [[op.fileId,op.sent.file],[op.previewId,op.sent.preview]])if(local&&stored)t.files.get(this.key(local)).onsuccess=e=>{
                const row=e.target.result;if(!row)return;t.files.delete(row.key);t.files.put({...row,id:stored,key:this.key(stored),local:false});
            };
            t.art.getAll().onsuccess=e=>{for(const row of e.target.result){
                if(!row.key.startsWith(this.scope)||row.id===op.id)continue;let changed=false;
                if(row.artId===op.artId&&op.artId!==result.id){row.artId=result.id;changed=true;}
                if(row.baseVersionId===op.id){row.baseVersionId=base(row);changed=true;}
                if(op.sent.preview&&row.previewId===op.previewId){row.previewId=op.sent.preview;changed=true;}
                if(changed)t.art.put(row);
            }};
            t.art.delete(this.key(op.id));
        });
    }
    async drop(ids) {
        await this.transaction(['files', 'pieces'], 'readwrite', t => {
            for (const id of ids) {
                t.files.get(this.key(id)).onsuccess = event => {
                    const row = event.target.result;
                    if (!row) return;
                    t.files.delete(row.key);
                    this.deletePieces(t.pieces, row.storage, row.held + 1);
                };
            }
        });
    }
}

// The art of a vault as this device shows it: what the instance last said, with what is still to send laid over it.
export function projectArt(list,ops,userId){
    const art=structuredClone(list);
    for(const op of [...ops].sort(order)){
        const version={id:op.id,fileId:op.fileId,previewFileId:op.previewId??null,name:op.name,size:op.size,width:null,height:null,createdBy:userId,createdAt:new Date(op.created).toISOString()};
        if(op.kind==='add'){if(!art.some(a=>a.path===op.path))art.push({id:op.artId,noteId:op.noteId,title:op.title,path:op.path,current:version,conflicts:[],version:0});continue;}
        const row=art.find(a=>a.id===op.artId);
        if(!row||[row.current,...row.conflicts].some(v=>v.fileId===op.sent.file))continue;
        // Named after the type of the version, which the page works out when it isn't told.
        row.current=version;delete row.fileName;
    }
    return art;
}
// ArtNames.Title on the instance is the same rule.
export function artTitleOf(name){
    const title=[...name.replace(/(.)\.[a-z0-9]{1,10}$/i,'$1')].map(c=>/[\x00-\x1f\x7f-\x9f/\\:#[\]|]/.test(c)?'-':c).join('').trim().slice(0,200).trim();
    return ['','.','..'].includes(title)?'Concept art':title;
}
const wanted=vault=>{
    const files=[];if(!vault.ready&&!vault.preparing)return files;
    for(const art of vault.base.art?.art??[])for(const version of [art.current,...art.conflicts])if(version.previewFileId)files.push({id:version.previewFileId,name:art.title,preview:true,size:0});
    if(vault.originals)for(const art of vault.base.art?.art??[])files.push({id:art.current.fileId,name:art.title,preview:false,size:art.current.size});
    return files;
};

// Moves the files, one at a time: what this device has to send first, then previews, then originals.
export class ArtTransfers {
    constructor(session,store,files=()=>globalThis.solo?.files){Object.assign(this,{session,store,files});this.active=true;this.moving=null;this.message='';this.notBefore=0;this.aliases=new Map();this.missing=new Set();}
    // `urgent` when a person just did something: a download steps aside for it, and carries on after.
    wake(urgent=false){
        if(!this.active)return Promise.resolve();
        if(urgent){this.notBefore=0;if(this.moving&&!this.moving.sending)this.moving.stop.abort(new Error('Something else goes first.'));}
        if(this.running){this.again=true;return this.running;}
        if(Date.now()<this.notBefore)return Promise.resolve();
        const work=async lock=>{if(lock!==null)await this.run();},locks=this.session.locks;
        this.running=Promise.resolve(locks?locks.request('solo-docs-art:'+this.store.scope,{ifAvailable:true},work):work()).catch(error=>{
            if(!this.active)return;this.message=error.status===0?'':error.message;
            // Without room there is nothing to try again for a while. Anything else waits for the next look.
            this.notBefore=Date.now()+(error.full?5*60000:30000);
        }).finally(async()=>{this.moving=null;this.running=null;if(this.active)await this.session.notify().catch(()=>{});if(this.again){this.again=false;return this.wake();}});
        return this.running;
    }
    async run(){
        this.missing.clear();
        while(this.active&&this.session.network&&this.files()){
            const op=await this.nextToSend();if(op){await this.send(op);continue;}
            const file=await this.nextToFetch();if(!file)break;
            await this.moved(file.name,false,file.size,(signal,progress)=>this.store.fetch(file.vaultId,file.id,{files:this.files(),signal,progress}),
                // Replaced or deleted since: the next look at the vault says what to fetch instead.
                error=>{if(error.status!==404)throw error;this.missing.add(file.id);});
        }
        this.message='';
    }
    async moved(name,sending,size,action,failed){
        const stop=new AbortController();this.moving={name,sending,share:0,stop};let told=0;
        const progress=(done,total)=>{if(!this.moving)return;this.moving.share=total?done/total:0;if(Date.now()-told<500)return;told=Date.now();Promise.resolve(this.session.options.moved?.({name,sending,share:this.moving.share})).catch(()=>{});};
        try{await this.session.notify();return await action(stop.signal,progress);}
        catch(error){if(stop.signal.aborted)return undefined;return await failed(error);}
        finally{this.moving=null;}
    }
    async nextToSend(){
        const ops=(await this.store.all('art')).sort(order);if(!ops.some(op=>!op.error))return null;
        const queue=await this.session.store.all('queue');
        for(const op of ops.filter(op=>!op.error)){
            const vault=await this.session.store.get('vaults',op.vaultId);if(!vault?.ready||vault.unavailable||!vault.base.canWrite)continue;
            // The note has to be there first, and so does an artwork this replaces, or the version it was made from.
            if(queue.some(row=>row.command?.action==='create'&&[op.noteId,op.vaultId].includes(row.command.targetId)))continue;
            if(ops.some(before=>before!==op&&before.artId===op.artId&&order(before,op)<0))continue;
            return op;
        }
        return null;
    }
    async send(op){
        const root=this.session.root({id:op.vaultId,projectId:op.projectId});
        await this.moved(op.title,true,op.size,async(signal,progress)=>{
            const upload=async(which,id,name,progress)=>{
                if(op.sent[which])return;
                const file=await this.store.get('files',id);if(!file?.local)return;
                const blob=await this.store.blob(id);if(!blob)throw Object.assign(new Error('This device lost the file. Add it again.'),{status:404});
                const stored=await this.files().upload(blob,{projectId:op.projectId,extensionId:'design-docs',name,signal,resume:op.uploads[which],onProgress:progress,
                    onStarted:started=>{op.uploads[which]=started;this.store.change('art',op.id,row=>{row.uploads[which]=started;}).catch(()=>{});}});
                op.sent[which]=stored.id;await this.store.change('art',op.id,row=>{row.sent[which]=stored.id;});
            };
            await upload('file',op.fileId,op.name,progress);
            if(op.previewId)await upload('preview',op.previewId,'preview.'+(op.previewType?.split('/')[1]??'png'));
            if(!await this.store.get('art',op.id))return;
            const file=op.sent.file,preview=op.sent.preview??op.previewId??null;
            const result=await this.session.request('POST',op.kind==='add'?`${root}/art/notes/${op.noteId}`:`${root}/art/${op.artId}/versions`,
                op.kind==='add'?{fileId:file,previewFileId:preview,path:op.path}:{fileId:file,previewFileId:preview,baseVersionId:op.baseVersionId,again:Boolean(op.again)});
            await this.session.store.changeVault(op.vaultId,vault=>{
                const list=vault.base.art??={available:true,maxFileBytes:0,art:[]};list.art=list.art.filter(a=>a.id!==result.id).concat(result);
            });
            const ids=[[op.artId,result.id],[op.id,[result.current,...result.conflicts].find(v=>v.fileId===file)?.id??ELSEWHERE],[op.fileId,op.sent.file],[op.previewId,op.sent.preview]].filter(([local,stored])=>local&&stored);
            for(const [local,stored] of ids)this.aliases.set(local,stored);globalThis.dispatchEvent?.(new CustomEvent('solo-docs-art-sent',{detail:{ids}}));
            await this.store.sent(op,result);await this.session.artChanged(op.vaultId,op.path);
        },async error=>{
            if(!REFUSED.includes(error.status))throw error;
            await this.store.change('art',op.id,row=>{row.error=error.message;});
        });
    }
    async nextToFetch(){
        const vaults=(await this.session.store.all('vaults')).filter(v=>!v.unavailable&&!this.session.forgetting.has(v.id));
        const all=vaults.flatMap(vault=>wanted(vault).map(file=>({...file,vaultId:vault.id})));if(!all.length)return null;
        const done=new Set((await this.store.all('files')).filter(f=>f.done).map(f=>f.id));
        return all.filter(f=>!done.has(f.id)&&!this.missing.has(f.id)).sort((a,b)=>b.preview-a.preview)[0]??null;
    }
    // Before a download counts as usable: a note without its pictures isn't.
    async previews(vault){
        for(const file of wanted({...vault,preparing:true,originals:false})){
            try{await this.store.fetch(vault.id,file.id,{files:this.files()});}catch(error){if(error.status!==404)throw error;}
        }
    }
    // Lets go of files nothing here shows any more: replaced versions, and what a cancelled upload left.
    async tidy(vault){
        const ops=await this.ops(vault.id),keep=new Set(wanted({...vault,ready:true}).map(f=>f.id).concat(ops.flatMap(op=>[op.fileId,op.previewId])));
        const gone=(await this.store.all('files')).filter(f=>f.vaultId===vault.id&&!keep.has(f.id)&&!(f.local&&Date.now()-f.created<HOUR)).map(f=>f.id);
        if(gone.length)await this.store.drop(gone);
    }
    async ops(vaultId){return (await this.store.all('art')).filter(op=>op.vaultId===vaultId).sort(order);}
    async list(vault,notes){
        let listed=vault.base.art??{available:false,maxFileBytes:0,art:[]};
        if(this.session.network&&!await globalThis.solo?.offline?.isOffline?.())try{
            listed=await this.session.request('GET',this.session.root(vault)+'/art');await this.session.store.changeVault(vault.id,row=>{row.base.art=listed;});
        }catch{}
        const here=new Set(notes.map(n=>n.id));
        return {...listed,art:projectArt(listed.art,await this.ops(vault.id),this.session.options.userId).filter(a=>here.has(a.noteId))};
    }
    // What is asked of the art of a downloaded vault. Adding and replacing happen here and are sent
    // later. The rest is about what the instance has, so it goes there.
    async request(vault,view,method,parts,body){
        const [,,,,,,,,id,sub]=parts;
        if(method==='GET'&&!id)return {handled:true,value:await this.list(vault,view.tree.notes)};
        const adding=method==='POST'&&id==='notes',replacing=method==='POST'&&sub==='versions';
        // A page that was open while a file was sent still knows it by the id it had here.
        if(body?.previewFileId)body.previewFileId=this.aliases.get(body.previewFileId)??body.previewFileId;
        const file=adding||replacing?await this.store.get('files',body.fileId):null;
        if(!file?.local){
            const own=(await this.ops(vault.id)).some(op=>op.kind==='add'&&op.artId===id);
            if(own)throw new Error('This concept art is still being uploaded. Try again when it is done.');
            if(!this.session.network)throw new Error('Solo can’t be reached. Try again when this device is online.');
            return {handled:false};
        }
        const op={id:crypto.randomUUID(),vaultId:vault.id,projectId:vault.projectId,created:performance.timeOrigin+performance.now(),name:file.name,size:file.size,
            fileId:body.fileId,previewId:body.previewFileId??null,previewType:body.previewFileId?(await this.store.get('files',body.previewFileId))?.type:null,uploads:{},sent:{}};
        if(adding){
            const title=artTitleOf(file.name);
            // The note embeds this path before the instance has seen it, so it can't be one that another device takes meanwhile.
            Object.assign(op,{kind:'add',artId:crypto.randomUUID(),noteId:sub,title,path:attachmentPath(sub,`${title.slice(0,180)}-${op.id.slice(0,6)}.art`)});
        }else{
            const artId=this.aliases.get(id)??id,art=(await this.list(vault,view.tree.notes)).art.find(a=>a.id===artId);if(!art)throw new Error('This concept art no longer exists.');
            Object.assign(op,{kind:'replace',artId,noteId:art.noteId,title:art.title,path:art.path,baseVersionId:this.aliases.get(body.baseVersionId)??body.baseVersionId,again:Boolean(body.again)});
            // Saved again before the last save was sent: that one never has to be.
            if(op.again){
                const last=(await this.ops(vault.id)).filter(o=>o.artId===artId).at(-1);
                const taken=last?.id===op.baseVersionId&&last.kind==='replace'&&!this.moving?.sending&&await this.store.change('art',last.id,row=>{
                    if(row.uploads.file||row.sent.file)return;
                    Object.assign(row,{name:op.name,size:op.size,fileId:op.fileId,previewId:op.previewId,previewType:op.previewType});delete row.error;
                });
                if(taken?.fileId===op.fileId){
                    await this.store.drop([last.fileId,last.previewId].filter(old=>old&&old!==op.fileId&&old!==op.previewId));
                    return {handled:true,value:await this.shown(vault,op.path)};
                }
            }
        }
        await this.store.put('art',op);
        return {handled:true,value:await this.shown(vault,op.path)};
    }
    async shown(vault,path){
        const art=projectArt((await this.session.store.get('vaults',vault.id)).base.art?.art??[],await this.ops(vault.id),this.session.options.userId).find(a=>a.path===path);
        await this.session.notify();this.wake(true);return art;
    }
    async status(vault,files,ops){
        const done=new Map(files.map(f=>[f.id,f])),left=wanted(vault).filter(f=>!done.get(f.id)?.done);
        return {originals:Boolean(vault.originals),left:left.length,leftBytes:left.reduce((sum,f)=>sum+Math.max(0,f.size-(done.get(f.id)?.held??0)*PIECE),0),pending:ops.filter(op=>op.vaultId===vault.id).length,
            total:(vault.base.art?.art??[]).length,totalBytes:(vault.base.art?.art??[]).reduce((sum,a)=>sum+a.current.size,0)};
    }
    async discard(id){
        const op=await this.store.get('art',id);if(!op)return;
        const others=(await this.ops(op.vaultId)).filter(o=>o.id!==id);
        await this.store.remove('art',id);
        // One that was to replace this has nothing to replace now.
        if(op.kind==='add')for(const later of others.filter(o=>o.artId===op.artId))await this.discard(later.id);
        // Once its file is stored the instance may have it as a version already, without this device having heard.
        else for(const later of others.filter(o=>o.baseVersionId===id))await this.store.change('art',later.id,row=>{row.baseVersionId=op.sent.file?ELSEWHERE:op.baseVersionId;});
        const used=new Set(others.flatMap(o=>[o.fileId,o.previewId]));
        for(const which of ['file','preview'])if(op.uploads[which]&&!op.sent[which])this.files()?.cancel(op.uploads[which]).catch(()=>{});
        await this.store.drop([op.fileId,op.previewId].filter(file=>file&&!used.has(file)));await this.session.artChanged(op.vaultId,op.path);
    }
    async forget(vaultId){this.moving?.stop.abort(new Error('The download was removed.'));await this.store.drop((await this.store.all('files')).filter(f=>f.vaultId===vaultId).map(f=>f.id));}
    async stop(){this.active=false;this.moving?.stop.abort(new Error('Offline session ended.'));await this.running;await this.store.close();}
}

// The rest of the page asks here for a stored file, and gets this device's copy when there is one.
let device=null;
export const setArtDevice=value=>{device=value;};
const known=id=>device?.aliases.get(id)??id;
export {known as artId};
export const localArt=async id=>{try{return await device?.store.blob(known(id))??null;}catch{return null;}};
export const openArt=async(id,options)=>{const blob=await localArt(id);return blob?new Response(blob):globalThis.solo.files.open(known(id),options);};
export async function saveArt(id,name){
    const blob=await localArt(id);if(!blob)return globalThis.solo.files.save(known(id),{name});
    const link=document.createElement('a');link.href=URL.createObjectURL(blob);link.download=name;document.body.append(link);link.click();link.remove();setTimeout(()=>URL.revokeObjectURL(link.href),60000);
}
// Where a file chosen for a note goes: onto this device when its vault is downloaded, else to the instance.
export async function artFiles(vaultId){
    const vault=await device?.session.store.get('vaults',vaultId);if(!vault?.ready)return globalThis.solo?.files;
    const limit=vault.base.art?.maxFileBytes,online=device.files();let direct=false;
    // Each upload says whether it is `local`: without room, one isn't.
    return {local:true,
        upload:async(blob,options)=>{
            if(limit&&blob.size>limit)throw new Error(`Files can be up to ${Math.floor(limit/1048576)} MB on this instance.`);
            if(!direct)try{return {id:await device.store.keep(vaultId,blob,options),local:true};}
            // What this device has no room for can still go straight to the instance.
            catch(error){if(!error.full||!device.session.network||!online)throw error;direct=true;}
            return online.upload(blob,options);
        },cancel:id=>direct?online.cancel(id):device.store.drop([id])};
}
