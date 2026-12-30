import test from 'node:test';
import assert from 'node:assert/strict';
import 'fake-indexeddb/auto';
import {unzipSync} from 'fflate';
import {VaultStore} from './store.js';
import {OfflineSession} from './session.js';
import {ArtStore,artFiles,artTitleOf,openArt,projectArt,setArtDevice} from './art.js';
import {recoveryArchive} from './recovery.js';
const id=()=>crypto.randomUUID(),MB=1024*1024;
const bytes=(size,seed=1)=>{const data=new Uint8Array(size);for(let n=0;n<size;n+=4093)data[n]=seed+n%251;return data;};
const read=async blob=>new Uint8Array(await blob.arrayBuffer());

// An instance small enough to see through: it keeps files whole and art as the real one answers it.
function instance({online=true}={}){
    const server={online,stored:new Map(),art:[],calls:[],opened:[],cut:null,refuse:null,uploads:0,sent:new Set(),lose:null};
    const unreachable=()=>Object.assign(new Error("Couldn't reach the instance."),{status:0});
    server.store=(data,type='image/webp')=>{const file=id();server.stored.set(file,new Blob([data],{type}));return file;};
    server.files={
        upload:async(blob,{name,signal,onStarted})=>{if(!server.online)throw unreachable();onStarted?.('u'+ ++server.uploads);signal?.throwIfAborted();return {id:server.store(await blob.arrayBuffer(),blob.type),name};},
        cancel:async()=>{},
        open:async(file,{offset=0,signal}={})=>{
            if(!server.online)throw unreachable();server.opened.push([file,offset]);const blob=server.stored.get(file);if(!blob)throw Object.assign(new Error('gone'),{status:404});
            let rest=blob.slice(offset);const cut=server.cut;server.cut=null;const size=rest.size;
            const headers={'Content-Type':blob.type,'Content-Length':String(size)};if(offset)headers['Content-Range']=`bytes ${offset}-${blob.size-1}/${blob.size}`;
            if(cut)rest=rest.slice(0,cut);await server.hold?.(signal);
            return new Response(rest,{status:offset?206:200,headers});
        }};
    server.version=(fileId,previewFileId,name,size)=>({id:id(),fileId,previewFileId,name,size,width:null,height:null,createdBy:'me',createdAt:new Date().toISOString()});
    server.transport=async(method,path,body)=>{
        if(!server.online)return {status:0};server.calls.push([method,path,body]);
        if(path.endsWith('/offline'))return {status:200,value:{...structuredClone(server.base),art:{available:true,maxFileBytes:500*MB,art:structuredClone(server.art)}}};
        if(path.endsWith('/art'))return {status:200,value:{available:true,maxFileBytes:500*MB,art:structuredClone(server.art)}};
        if(method==='POST'&&path.includes('/art/')){
            if(server.refuse)return server.refuse;
            for(const file of [body.fileId,body.previewFileId].filter(Boolean))if(!server.stored.has(file))return {status:400,error:'Unknown file '+file};
            let art;
            if(path.includes('/art/notes/')){art={id:id(),noteId:path.split('/').at(-1),title:'Ogre',fileName:'Ogre.psd',path:body.path,current:server.version(body.fileId,body.previewFileId,'Ogre.psd',1),conflicts:[],version:1};server.art.push(art);}
            else{
                art=server.art.find(a=>a.id===path.split('/').at(-2));if(!art)return {status:404,error:'gone'};if(server.sent.has(body.fileId))return {status:200,value:structuredClone(art)};server.sent.add(body.fileId);const version=server.version(body.fileId,body.previewFileId,'Ogre.psd',1);
                if(art.current.id===body.baseVersionId)art.current=version;else art.conflicts.push(version);
            }
            server.taken?.(art);if(server.lose){server.lose(art);server.lose=null;return {status:0};}return {status:200,value:structuredClone(art)};
        }
        return {status:200,value:null};
    };
    return server;
}
async function device(t,{server=instance(),originals=false,userId='me'}={}){
    const vaultId=id(),noteId=id(),projectId=id(),scope=id();
    server.base={tree:{vault:{id:vaultId,name:'Park',isClosed:false,version:1},folders:[],notes:[{id:noteId,vaultId,folderId:null,name:'Outline',markdown:'',headings:[],version:1}]},sketches:[],images:[],documents:{},canWrite:true,canManage:true};
    let session;const store=new VaultStore(scope);
    const start=()=>{const s=new OfflineSession(server.transport,{instance:'test',userId,store:session?new VaultStore(scope):store,artStore:new ArtStore(scope),files:()=>server.files});clearInterval(s.timer);setArtDevice(s.art);return s;};
    session=start();await store.put('vaults',{id:vaultId,projectId,ready:true,originals,base:{...structuredClone(server.base),art:{available:true,maxFileBytes:500*MB,art:structuredClone(server.art)}}});
    const d={server,vaultId,noteId,projectId,get session(){return session;},get art(){return session.art;},root:`api/ext/design-docs/projects/${projectId}/vaults/${vaultId}`,
        restart:async()=>{await session.stop();session=start();return session;},
        request:async(method,path,body)=>{const vault=await session.store.get('vaults',vaultId);const parts=(d.root+path).split('/');return (await session.art.request(vault,await session.view(vaultId),method,parts,body)).value;},
        keep:async(data,name='Ogre.psd')=>(await (await artFiles(vaultId)).upload(new Blob([data],{type:'image/webp'}),{name})).id,
        settle:async()=>{session.network=server.online;session.art.notBefore=0;await session.sync();await session.art.wake();await session.art.running;}};
    t.after(async()=>{setArtDevice(null);await session.stop();});return d;
}

test('art added and replaced twice without a connection reaches the instance as one artwork, in order',async t=>{
    const server=instance({online:false}),d=await device(t,{server}),source=bytes(9*MB);d.session.network=false;
    const added=await d.request('POST','/art/notes/'+d.noteId,{fileId:await d.keep(source),previewFileId:await d.keep(bytes(10),'preview.webp')});
    assert.match(added.path,new RegExp(`^attachments/.*/Ogre-[0-9a-f]{6}\\.art$`));assert.equal(added.title,'Ogre');
    const second=await d.request('POST',`/art/${added.id}/versions`,{fileId:await d.keep(bytes(20,2)),previewFileId:added.current.previewFileId,baseVersionId:added.current.id});
    const third=await d.request('POST',`/art/${added.id}/versions`,{fileId:await d.keep(bytes(30,3)),previewFileId:added.current.previewFileId,baseVersionId:second.current.id});
    assert.equal((await d.request('GET','/art')).art[0].current.id,third.current.id);assert.equal((await d.art.ops(d.vaultId)).length,3);
    await d.restart();d.session.network=false;assert.deepEqual(await read(await (await openArt(added.current.fileId)).blob()),source);
    server.online=true;await d.settle();
    assert.deepEqual(await d.art.ops(d.vaultId),[]);assert.equal(server.art.length,1);assert.equal(server.art[0].path,added.path);assert.equal(server.art[0].conflicts.length,0);
    assert.deepEqual(await read(server.stored.get(server.art[0].current.fileId)),bytes(30,3));
    // The page still holds what it was shown offline, and that goes on working.
    const again=await d.request('POST',`/art/${added.id}/versions`,{fileId:await d.keep(bytes(40,4)),previewFileId:added.current.previewFileId,baseVersionId:third.current.id});
    await d.settle();assert.equal(again.path,added.path);assert.equal(server.art[0].conflicts.length,0);assert.deepEqual(await read(server.stored.get(server.art[0].current.fileId)),bytes(40,4));
});

test('a replacement made offline from an older version is kept beside the current one',async t=>{
    const server=instance(),first=server.version(server.store(bytes(5)),server.store(bytes(6)),'Ogre.psd',5);
    server.art.push({id:id(),noteId:null,title:'Ogre',fileName:'Ogre.psd',path:'attachments/x/Ogre.art',current:first,conflicts:[],version:1});
    const d=await device(t,{server});server.art[0].noteId=d.noteId;await d.settle();
    server.online=false;d.session.network=false;await d.request('POST',`/art/${server.art[0].id}/versions`,{fileId:await d.keep(bytes(7)),previewFileId:null,baseVersionId:first.id});
    server.art[0].current=server.version(server.store(bytes(8)),null,'Ogre.psd',8);server.online=true;await d.settle();
    const shown=(await d.request('GET','/art')).art[0];assert.equal(shown.conflicts.length,1);assert.deepEqual(await read(server.stored.get(shown.current.fileId)),bytes(8));
    const vault=await d.session.store.get('vaults',d.vaultId);assert.equal(vault.base.art.art[0].conflicts.length,1);
});

for(const fresh of [true,false])test(`what someone else put in the place of ${fresh?'new art':'a replacement'} before the answer came is not written over unseen`,async t=>{
    const server=instance(),d=await device(t,{server});let artId,base;
    if(!fresh){
        server.art.push({id:id(),noteId:d.noteId,title:'Ogre',fileName:'Ogre.psd',path:'attachments/x/Ogre.art',current:server.version(server.store(bytes(5)),null,'Ogre.psd',5),conflicts:[],version:1});
        await d.settle();artId=server.art[0].id;base=server.art[0].current.id;
    }
    server.online=false;d.session.network=false;
    const file=await d.keep(bytes(20,2)),first=await d.request('POST',fresh?'/art/notes/'+d.noteId:`/art/${artId}/versions`,{fileId:file,previewFileId:null,baseVersionId:base});
    const next=await d.request('POST',`/art/${first.id}/versions`,{fileId:await d.keep(bytes(30,3)),previewFileId:null,baseVersionId:first.current.id});assert.ok(next.current.id);
    const theirs=server.version(server.store(bytes(8)),null,'Ogre.psd',8);server.taken=art=>{server.taken=null;art.current=theirs;};
    server.online=true;await d.settle();
    assert.equal(server.art[0].current.id,theirs.id);assert.equal(server.art[0].conflicts.length,1);assert.deepEqual(await read(server.stored.get(server.art[0].conflicts[0].fileId)),bytes(30,3));
    // Nor by the page, which still knows the first by the id it had here.
    await d.request('POST',`/art/${first.id}/versions`,{fileId:await d.keep(bytes(40,4)),previewFileId:null,baseVersionId:first.current.id});await d.settle();
    assert.equal(server.art[0].current.id,theirs.id);assert.equal(server.art[0].conflicts.length,2);
});

test('originals come down in pieces, carry on after a cut and a restart, and leave with the choice',async t=>{
    const server=instance(),data=bytes(20*MB),file=server.store(data,'application/octet-stream'),preview=server.store(bytes(9));
    server.art.push({id:id(),title:'Ogre',fileName:'Ogre.psd',path:'attachments/x/Ogre.art',current:server.version(file,preview,'Ogre.psd',data.length),conflicts:[],version:1});
    const d=await device(t,{server,originals:true});server.art[0].noteId=d.noteId;
    server.hold=async()=>{if(server.opened.at(-1)[0]===file&&server.opened.at(-1)[1]===0)server.cut=null;};
    // The first answer for the original stops after one piece and a bit.
    const open=server.files.open;let first=true;server.files.open=(id,options)=>{if(id===file&&first){first=false;server.cut=9*MB;}return open(id,options);};
    await d.settle();
    assert.deepEqual(server.opened.map(([f,at])=>[f===file,at]),[[false,0],[true,0],[true,8*MB]]);
    server.online=false;d.session.network=false;assert.deepEqual(await read(await (await openArt(file)).blob()),data);
    const status=async()=>d.art.status(await d.session.store.get('vaults',d.vaultId),await d.art.store.all('files'),[]);
    assert.deepEqual({...await status()},{originals:true,left:0,leftBytes:0,pending:0,total:1,totalBytes:data.length});
    await d.session.keepOriginals(d.vaultId,false);await d.art.running;assert.equal(await d.art.store.blob(file),null);assert.ok(await d.art.store.blob(preview));assert.equal((await d.art.store.all('pieces')).length,1);
});

test('what a person adds goes before a download, which carries on afterwards',async t=>{
    const server=instance(),data=bytes(17*MB),file=server.store(data,'application/octet-stream');
    server.art.push({id:id(),title:'Large',fileName:'Large.psd',path:'attachments/x/Large.art',current:server.version(file,null,'Large.psd',data.length),conflicts:[],version:1});
    const d=await device(t,{server,originals:true});server.art[0].noteId=d.noteId;let waiting,reached;const stuck=new Promise(resolve=>reached=resolve);
    server.hold=signal=>waiting?undefined:new Promise((_,reject)=>{waiting=true;reached();signal.addEventListener('abort',()=>reject(signal.reason));});
    const running=d.settle();await stuck;
    await d.request('POST','/art/notes/'+d.noteId,{fileId:await d.keep(bytes(11)),previewFileId:null});await running;await d.art.running;
    assert.equal(server.art.length,2);assert.ok(await d.art.store.blob(file));assert.ok(server.calls.findIndex(c=>c[1].includes('/art/notes/'))>0);
});

for(const page of [false,true])test(`a version gone back to while an answer was lost is not written over by ${page?'the open page':'what was queued'}`,async t=>{
    const server=instance(),d=await device(t,{server}),first=server.version(server.store(bytes(5)),null,'Ogre.psd',5);
    server.art.push({id:id(),noteId:d.noteId,title:'Ogre',fileName:'Ogre.psd',path:'attachments/x/Ogre.art',current:first,conflicts:[],version:1});await d.settle();
    const artId=server.art[0].id,replace=async(seed,baseVersionId)=>d.request('POST',`/art/${artId}/versions`,{fileId:await d.keep(bytes(20,seed)),previewFileId:null,baseVersionId});
    server.online=false;d.session.network=false;const second=await replace(2,first.id);if(!page)await replace(3,second.current.id);
    // The instance takes the first and its answer is lost. Then someone goes back to what was there before.
    let lost=false;server.lose=art=>{assert.notEqual(art.current.id,first.id);art.current=first;lost=true;};
    server.online=true;await d.settle();await d.settle();assert.ok(lost);
    if(page){await replace(3,second.current.id);await d.settle();}
    assert.deepEqual(await d.art.ops(d.vaultId),[]);assert.equal(server.art[0].current.id,first.id);
    assert.equal(server.art[0].conflicts.length,1);assert.deepEqual(await read(server.stored.get(server.art[0].conflicts[0].fileId)),bytes(20,3));
});

test('a refused upload is kept for the person to decide, holds back what builds on it, and can be exported',async t=>{
    const server=instance(),d=await device(t,{server});server.refuse={status:409,error:'This vault is closed.'};
    const added=await d.request('POST','/art/notes/'+d.noteId,{fileId:await d.keep(bytes(12)),previewFileId:null});
    await d.request('POST',`/art/${added.id}/versions`,{fileId:await d.keep(bytes(13)),previewFileId:null,baseVersionId:added.current.id});await d.settle();
    const [problem,...others]=await d.session.problems(d.vaultId);assert.equal(problem.message,'This vault is closed.');assert.deepEqual(others,[]);
    server.refuse=null;await d.settle();assert.equal(server.art.length,0);
    assert.deepEqual(await d.session.forget(d.vaultId),{ok:false,error:'Sync pending changes before removing this download.'});
    const zip=unzipSync(await read((await recoveryArchive(d.session.store,d.vaultId,d.art)).blob));assert.deepEqual(zip['Concept art/Ogre.psd'],bytes(12));assert.deepEqual(zip['Concept art/Ogre 2.psd'],bytes(13));
    await d.session.resolve(problem.id,true);await d.settle();assert.equal(server.art.length,1);assert.deepEqual(await read(server.stored.get(server.art[0].current.fileId)),bytes(13));
});

test('discarding refused art takes its replacements and its files with it',async t=>{
    const server=instance(),d=await device(t,{server});server.refuse={status:400,error:'No.'};
    const added=await d.request('POST','/art/notes/'+d.noteId,{fileId:await d.keep(bytes(12)),previewFileId:null});
    await d.request('POST',`/art/${added.id}/versions`,{fileId:await d.keep(bytes(13)),previewFileId:null,baseVersionId:added.current.id});await d.settle();
    await d.session.resolve((await d.session.problems(d.vaultId))[0].id,false);await d.art.running;
    assert.deepEqual(await d.art.ops(d.vaultId),[]);assert.deepEqual(await d.art.store.all('files'),[]);assert.deepEqual(await d.art.store.all('pieces'),[]);
    assert.deepEqual(await d.session.forget(d.vaultId),{ok:true});
});

test('a file this device has no room for goes straight to the instance',async t=>{
    const server=instance(),d=await device(t,{server});assert.equal((await (await artFiles(d.vaultId)).upload(new Blob(['x']),{name:'x'})).local,true);d.art.store.keep=async()=>{throw Object.assign(new Error('This device has no room for the file.'),{full:true});};
    const file=await d.keep(bytes(14));assert.ok(server.stored.has(file));
    assert.equal((await (await artFiles(d.vaultId)).upload(new Blob(['x']),{name:'x'})).local,undefined);
    assert.deepEqual(await d.session.art.request(await d.session.store.get('vaults',d.vaultId),await d.session.view(d.vaultId),'POST',(d.root+'/art/notes/'+d.noteId).split('/'),{fileId:file}),{handled:false});
    d.session.network=false;await assert.rejects(d.keep(bytes(14)),/no room/);
    await assert.rejects((await artFiles(d.vaultId)).upload({size:501*MB},{name:'x'}),/up to 500 MB/);
});

test('what only the instance can do says so without a connection',async t=>{
    const server=instance({online:false}),d=await device(t,{server});d.session.network=false;
    await assert.rejects(d.request('PUT','/art/'+id(),{title:'New',version:1}),/can’t be reached/);
});

test('titles follow the same rule as on the instance, and projection leaves the download alone',()=>{
    assert.deepEqual(['Boss.psd','a/b:c.kra','.psd','...','Two  words'].map(artTitleOf),['Boss','a-b-c','.psd','..','Two  words'].map((v,n)=>n===3?artTitleOf('...'):v));
    const list=[{id:'a',path:'p',current:{fileId:'1'},conflicts:[]}],out=projectArt(list,[{id:'o',kind:'replace',artId:'a',fileId:'2',name:'n',created:1,sent:{}}],'me');
    assert.equal(out[0].current.fileId,'2');assert.equal(list[0].current.fileId,'1');
});
test('saves from an app replace each other here until one is on its way, and stay one version',async t=>{
    const d=await device(t),{server}=d;server.base.art=null;
    const art={id:id(),noteId:d.noteId,title:'Ogre',fileName:'Ogre.psd',path:'attachments/x/Ogre.art',current:server.version(server.store(bytes(10)),null,'Ogre.psd',10),conflicts:[],version:1};
    const opened=art.current.id;server.art.push(art);await d.settle();server.online=false;d.session.network=false;
    const save=async(seed,basis,again)=>(await d.request('POST',`/art/${art.id}/versions`,{fileId:await d.keep(bytes(20,seed)),previewFileId:null,baseVersionId:basis,again})).current;
    const first=await save(2,opened,false),second=await save(3,first.id,true);
    assert.equal(second.id,first.id);assert.notEqual(second.fileId,first.fileId);
    assert.equal((await d.art.ops(d.vaultId)).length,1);assert.equal(await openArt(first.fileId).catch(()=>null)?.status??null,null,'the save in between is let go of');
    // Someone else replaced it meanwhile. What follows goes on from one's own version beside theirs.
    const theirs=server.version(server.store(bytes(30)),null,'Theirs.psd',30);server.art[0].current=theirs;
    let ids;globalThis.dispatchEvent=event=>{ids??=event.detail.ids;};t.after(()=>{delete globalThis.dispatchEvent;});
    server.online=true;await d.settle();
    const [conflict]=server.art[0].conflicts;assert.deepEqual(ids?.find(([local])=>local===first.id)??['none'],[first.id,conflict.id]);
    await save(4,first.id,true);await d.settle();
    const sent=server.calls.filter(([method,path])=>method==='POST'&&path.endsWith('/versions')).map(call=>call[2]);
    assert.deepEqual(sent.map(body=>[body.baseVersionId,body.again]),[[opened,false],[conflict.id,true]]);
});

test('resumed art must start at the saved offset and keep its original size', async () => {
    const store = new ArtStore(id());
    const file = id(), vaultId = id(), offset = 8 * MB;
    await store.put('files', { id: file, storage: file, vaultId, size: offset + 3, held: 1, done: false });
    for (const range of [`bytes 0-2/${offset + 3}`, `bytes ${offset}-${offset + 2}/${offset + 4}`,
                         `bytes ${offset}-${offset + 3}/${offset + 4}`]) {
        const files = { open: async () => new Response('bad', { status: 206, headers: { 'Content-Range': range } }) };
        await assert.rejects(store.fetch(vaultId, file, { files }), RangeError);
        assert.equal(await store.blob(file), null);
        assert.equal((await store.get('files', file)).held, 1);
    }
});

test('an interrupted full response resets the saved offset together with its pieces', async t => {
    const store = new ArtStore(id());
    t.after(() => store.close());
    const file = id(), vaultId = id(), size = 8 * MB + 3;
    const offsets = [];
    const files = {
        async open(_, { offset }) {
            offsets.push(offset);
            // First the connection breaks. The retry ignores Range and sends too much.
            const length = offsets.length === 1 ? 8 * MB : size + 1;
            return new Response(bytes(length), { headers: { 'Content-Length': String(size) } });
        },
    };
    await assert.rejects(store.fetch(vaultId, file, { files }), RangeError);
    assert.deepEqual(offsets, [0, 8 * MB]);
    assert.equal(await store.get('pieces', file + '|0'), undefined);
    assert.equal((await store.get('files', file)).held, 0);
});
