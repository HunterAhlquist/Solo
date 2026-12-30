import test from 'node:test';
import assert from 'node:assert/strict';
import { ArtEdits } from './edit.js';
import { artPanel } from './art.js';
import { ELSEWHERE } from '../offline/art.js';

class Element{
    constructor(){this.children=[];this.dataset={};this.hidden=false;this.attributes={};this.isConnected=true;}
    append(...items){for(const item of items){item.parent?.children.splice(item.parent.children.indexOf(item),1);item.parent=this;this.children.push(item);}}
    remove(){if(this.parent)this.parent.children.splice(this.parent.children.indexOf(this),1);this.parent=null;}
    setAttribute(name,value){this.attributes[name]=value;}removeAttribute(name){delete this.attributes[name];}
}
const listeners=new EventTarget();globalThis.document={createElement:()=>new Element(),body:new Element()};
for(const method of ['addEventListener','removeEventListener','dispatchEvent'])globalThis[method]=listeners[method].bind(listeners);
const until=async condition=>{for(let i=0;i<300&&!condition();i++)await new Promise(resolve=>setTimeout(resolve,2));assert.ok(condition(),condition.toString());};
const rows=()=>artPanel().children,text=row=>row.children[0].children[1].textContent;
const PLACE={projectId:'p',vaultId:'v'};

// The shell's side of it (src/Solo.Desktop/main/edit-files.js) as the page sees it, and an instance with one artwork.
function desk(t,{conflict=false,preview=async()=>new Blob(['png'],{type:'image/png'}),answers={},refuse=[]}={}){
    const files=new Map(),opened=[],told=[],posted=[],stored=[];let next=0;
    const art={id:'art',title:'Boss',fileName:'Boss.psd',path:'attachments/n/Boss.art',current:{id:'v1',fileId:'f1',previewFileId:'pic1',size:9,name:'x.psd'},conflicts:[]};
    const native={
        list:async()=>[...files].map(([id,f])=>({id,name:f.name,tag:f.tag,changed:f.changed??null,busy:!!f.busy,beside:f.beside??[]})),
        begin:async({name,size,tag})=>{const id='edit-'+ ++next;files.set(id,{name,size,tag,bytes:''});return id;},
        add:async(id,bytes)=>{files.get(id).bytes+=Buffer.from(bytes).toString();},
        open:async(id,choose)=>{opened.push([id,files.get(id).bytes,choose]);return answers.open??true;},
        read:async(id,hash,at,length)=>{const f=files.get(id);if(f.changed?.hash!==hash)throw new Error("Error invoking remote method 'edit-file:read': Error: The file was saved again.");return Buffer.from(f.bytes.slice(at,at+length));},
        sent:async(id,hash,tag)=>{const f=files.get(id);f.tag=tag;if(f.changed?.hash===hash)f.changed=null;},
        tag:async(id,tag)=>{files.get(id).tag=tag;},beside:async(...args)=>{told.push(['beside',...args]);},forget:async id=>{files.delete(id);}};
    const ask=async(method,path,body)=>{
        assert.ok(path.startsWith('api/ext/design-docs/projects/p/vaults/v/art'));if(method==='GET')return {art:[structuredClone(art)]};
        posted.push(body);const failure=refuse.shift();if(failure)throw failure;
        const version={id:'v'+(posted.length+1),fileId:body.fileId,previewFileId:body.previewFileId};
        if(conflict)art.conflicts=[version];else art.current=version;return structuredClone(art);
    };
    const upload=async(blob,{name,onStarted})=>{const id='file-'+(stored.length+1);onStarted(id);stored.push([name,await blob.text()]);return {id};};
    const make=userId=>new ArtEdits({invokeMethodAsync:async(name,...args)=>{told.push([name,...args]);return answers[name];}},{userId,ask,native,files:async()=>({upload,cancel:async()=>{}}),preview,open:async()=>new Response('the bytes'),again:20});
    const edits=make('me');t.after(()=>{edits.dispose();for(const row of [...rows()])row.remove();});
    // What the shell does when the app saves.
    const save=(id,bytes)=>{const f=files.get(id);f.bytes=bytes;f.changed={hash:'hash of '+bytes,size:bytes.length};dispatchEvent(new CustomEvent('solo:edit-file',{detail:{kind:'changed',id,name:f.name,tag:f.tag,changed:f.changed}}));};
    const idle=()=>until(()=>!edits.saves.size);
    return {art,edits,files,native,opened,told,posted,stored,save,idle,make,tag:id=>JSON.parse(files.get(id).tag)};
}

test('the file goes to its app once, and again only when the note has a newer one',async t=>{
    const d=desk(t);await d.edits.edit(PLACE,d.art);
    assert.deepEqual(d.opened,[['edit-1','the bytes',false]]);assert.equal(d.files.get('edit-1').name,'Boss.psd');assert.equal(rows().length,0);
    await d.edits.edit(PLACE,d.art,true);assert.deepEqual(d.opened.at(-1),['edit-1','the bytes',true]);
    d.art.current={...d.art.current,id:'v7'};await d.edits.edit(PLACE,d.art);assert.deepEqual([...d.files.keys()],['edit-2']);
});
test('calling off the choice of an app leaves nothing behind',async t=>{
    const d=desk(t,{answers:{open:false}});await d.edits.edit(PLACE,d.art);assert.equal(d.files.size,0);assert.deepEqual(d.told,[]);
});
for(const [choice,left] of [['mine',['edit-1']],['current',['edit-2']],[null,['edit-1']]])test(`a copy with changes nobody sent is only given up when asked to (${choice})`,async t=>{
    const d=desk(t,{answers:{ChooseEdit:choice}});await d.edits.edit(PLACE,d.art);d.files.get('edit-1').changed={hash:'h',size:9};
    await d.edits.edit(PLACE,d.art);assert.deepEqual([...d.files.keys()],left);assert.deepEqual(d.told,[['ChooseEdit','Boss',true,[]]]);assert.equal(d.opened.length,choice?2:1);
});
for(const [choice,left] of [['mine',['edit-1']],['current',['edit-2']],[null,['edit-1']]])test(`a file an app saved beside the copy is not thrown away with it unasked (${choice})`,async t=>{
    const d=desk(t,{answers:{ChooseEdit:choice}});await d.edits.edit(PLACE,d.art);d.files.get('edit-1').beside=['Boss.af'];
    await d.edits.edit(PLACE,d.art);assert.deepEqual(d.told,[]);assert.equal(d.opened.length,2);
    d.art.current={...d.art.current,id:'v7'};await d.edits.edit(PLACE,d.art);assert.deepEqual([...d.files.keys()],left);assert.deepEqual(d.told,[['ChooseEdit','Boss',false,['Boss.af']]]);
});
test('what has to be asked is asked where the viewer doesn’t cover it',async t=>{
    const d=desk(t,{answers:{ChooseEdit:'mine'}}),seen=[];const beneath=async question=>{seen.push(d.told.length);const answer=await question();seen.push(d.told.length);return answer;};
    await d.edits.edit(PLACE,d.art,false,beneath);assert.deepEqual(seen,[]);d.files.get('edit-1').changed={hash:'h',size:9};
    await d.edits.edit(PLACE,d.art,false,beneath);assert.deepEqual(seen,[0,1]);assert.equal(d.opened.length,2);
});
test('a copy its app is writing at that moment is not taken for one without changes',async t=>{
    const d=desk(t,{answers:{ChooseEdit:null}});await d.edits.edit(PLACE,d.art);d.files.get('edit-1').busy=true;d.art.current={...d.art.current,id:'v7'};
    await d.edits.edit(PLACE,d.art);assert.deepEqual([...d.files.keys()],['edit-1']);assert.deepEqual(d.told,[['ChooseEdit','Boss',true,[]]]);
});
test('every save becomes the version, and saves in one sitting the same one',async t=>{
    const d=desk(t);await d.edits.edit(PLACE,d.art);
    d.save('edit-1','one');await d.idle();d.save('edit-1','two');await d.idle();
    assert.deepEqual(d.posted.map(p=>[p.baseVersionId,p.again]),[['v1',false],['v2',true]]);assert.deepEqual(d.stored,[['Boss.psd','one'],['preview.png','png'],['Boss.psd','two'],['preview.png','png']]);
    assert.equal(d.tag('edit-1').basis,'v3');assert.equal(rows().length,0);assert.deepEqual(d.told,[]);
    const tag=d.tag('edit-1');tag.since-=11*60000;d.files.get('edit-1').tag=JSON.stringify(tag);
    d.save('edit-1','three');await d.idle();assert.equal(d.posted.at(-1).again,false);assert.ok(Date.now()-d.tag('edit-1').since<60000);
});
test("beside someone else's version it goes on as one, and says so once",async t=>{
    const d=desk(t,{conflict:true});await d.edits.edit(PLACE,d.art);
    d.save('edit-1','one');await d.idle();const tag=d.tag('edit-1');assert.deepEqual([tag.basis,tag.beside],['v2',true]);
    d.files.get('edit-1').tag=JSON.stringify({...tag,since:1});d.save('edit-1','two');await d.idle();
    assert.deepEqual([d.posted.at(-1).baseVersionId,d.posted.at(-1).again],['v2',true]);assert.equal(d.told.length,1);assert.match(d.told[0][1],/Both versions are kept/);
});
test('a version that someone put in its place before the answer came is not gone on from',async t=>{
    const d=desk(t);await d.edits.edit(PLACE,d.art);const ask=d.edits.ask;
    d.edits.ask=async(method,...rest)=>{const answer=await ask(method,...rest);if(method==='POST'){d.art.current={id:'theirs',fileId:'their-file',previewFileId:null};return structuredClone(d.art);}return answer;};
    d.save('edit-1','one');await d.idle();assert.equal(d.tag('edit-1').basis,ELSEWHERE);
    // Not even where what they put there is the version it was made from.
    d.save('edit-1','two');await d.idle();assert.equal(d.posted.at(-1).baseVersionId,ELSEWHERE);
});
test('without a picture in the file the one in the note stays, and nothing is asked',async t=>{
    const d=desk(t,{preview:async()=>null});await d.edits.edit(PLACE,d.art);
    d.save('edit-1','one');await d.idle();d.save('edit-1','two');await d.idle();
    assert.deepEqual(d.posted.map(p=>p.previewFileId),['pic1','pic1']);assert.deepEqual(d.told.map(c=>c[0]),['EditNotice']);
});
test('what fails for want of a connection is tried again by itself, without a second upload',async t=>{
    const d=desk(t,{refuse:[Object.assign(new Error('Offline'),{status:0})]});await d.edits.edit(PLACE,d.art);
    d.save('edit-1','one');await d.idle();assert.equal(d.posted.length,2);assert.equal(d.stored.length,2);assert.equal(d.files.get('edit-1').changed,null);
});
// An instance that keeps every version, knows a file it has again, and loses its answers when told to.
function forgetful(d){
    const all=[],lost=[];let next=1;d.lose=0;d.versions=all;
    d.edits.ask=async(method,path,body)=>{
        if(method==='GET')return {art:[structuredClone(d.art)]};d.posted.push(body);
        if(!all.some(v=>v.fileId===body.fileId)){
            const version={id:'v'+ ++next,fileId:body.fileId,previewFileId:body.previewFileId},current=d.art.current.id===body.baseVersionId;all.push(version);
            const before=body.again&&[d.art.current,...d.art.conflicts].find(v=>v.id===body.baseVersionId);
            if(before&&!current)d.art.conflicts=d.art.conflicts.filter(v=>v!==before);
            if(current)d.art.current=version;else d.art.conflicts.push(version);
        }
        if(d.lose){d.lose--;d.lost?.();throw Object.assign(new Error('Offline'),{status:0});}return structuredClone(d.art);
    };return d;
}
for(const restart of [false,true])test(`a save after one whose answer was lost doesn’t go over what someone went back to (${restart?'after a restart':'at once'})`,async t=>{
    const d=forgetful(desk(t));await d.edits.edit(PLACE,d.art);d.edits.again=60000;const first=d.art.current;d.lose=1;d.lost=()=>{d.art.current=first;};
    d.save('edit-1','one');await until(()=>rows()[0]?.dataset.failed==='');assert.equal(d.tag('edit-1').trying.basis,'v1');
    if(restart){const ask=d.edits.ask;d.edits.dispose();await d.idle();for(const row of [...rows()])row.remove();d.edits=d.make('me');d.edits.ask=ask;t.after(()=>d.edits.dispose());await d.edits.start();}
    d.save('edit-1','two');await until(()=>d.files.get('edit-1').changed===null);await until(()=>!rows().length);
    assert.equal(d.art.current.id,'v1');assert.deepEqual(d.art.conflicts.map(v=>v.id),['v3']);assert.equal(d.posted.at(-1).baseVersionId,ELSEWHERE);
    assert.equal(d.tag('edit-1').trying,undefined);assert.equal(d.told.filter(c=>c[0]==='EditProblem').length,1);
});
for(const arrived of [true,false])test(`a save after one whose answer was lost is no conflict when nobody else was there (${arrived?'it had arrived':'it had not'})`,async t=>{
    const d=forgetful(desk(t));await d.edits.edit(PLACE,d.art);d.edits.again=60000;d.lose=1;
    if(!arrived)d.lost=()=>{d.versions.length=0;d.art.current={id:'v1',fileId:'f1',previewFileId:'pic1'};};
    d.save('edit-1','one');await until(()=>rows()[0]?.dataset.failed==='');d.save('edit-1','two');await until(()=>d.files.get('edit-1').changed===null);
    assert.deepEqual(d.art.conflicts,[]);assert.equal(d.art.current.id,d.tag('edit-1').basis);assert.equal(d.posted.at(-1).again,true);assert.deepEqual(d.told,[]);
});
for(const room of [false,true])test(`a downloaded vault ${room?'keeps the save here, which is never in doubt':'without room for the file is as careful as any other'}`,async t=>{
    const d=forgetful(desk(t));await d.edits.edit(PLACE,d.art);d.edits.again=60000;const first=d.art.current,files=await d.edits.files();
    d.edits.files=async()=>({...files,local:true,upload:async(...args)=>({...await files.upload(...args),...(room?{local:true}:{})})});
    d.lose=1;d.lost=()=>{d.art.current=first;};
    d.save('edit-1','one');await until(()=>rows()[0]?.dataset.failed==='');assert.equal(!!d.tag('edit-1').trying,!room);if(room)return;
    d.save('edit-1','two');await until(()=>d.files.get('edit-1').changed===null);
    assert.equal(d.art.current.id,'v1');assert.equal(d.art.conflicts.length,1);assert.equal(d.posted.at(-1).baseVersionId,ELSEWHERE);
});
test('a downloaded vault out of reach goes on saving here, without naming a version',async t=>{
    const d=forgetful(desk(t));await d.edits.edit(PLACE,d.art);const files=await d.edits.files(),ask=d.edits.ask;
    d.files.get('edit-1').tag=JSON.stringify({...d.tag('edit-1'),trying:{file:'earlier',preview:null,basis:'v1',again:false}});
    d.edits.files=async()=>({...files,local:true,upload:async(...args)=>({...await files.upload(...args),local:true})});
    d.edits.ask=async(method,path,body)=>{if(body?.fileId==='earlier')throw new Error('Solo can’t be reached.');return ask(method,path,body);};
    d.save('edit-1','two');await d.idle();assert.equal(d.files.get('edit-1').changed,null);assert.equal(d.posted.at(-1).baseVersionId,ELSEWHERE);
});
test('a save made while a refusal is being noted is not held up by the one before',async t=>{
    const d=desk(t,{refuse:[Object.assign(new Error('No'),{status:400})]});await d.edits.edit(PLACE,d.art);const note=d.native.tag;let saved=false;
    d.native.tag=async(id,tag)=>{await note(id,tag);if(!JSON.parse(tag).trying&&!saved){saved=true;d.save(id,'two');await new Promise(resolve=>setTimeout(resolve,5));}};
    d.save('edit-1','one');await until(()=>saved);await d.idle();
    assert.equal(d.files.get('edit-1').changed,null);assert.deepEqual(d.stored.at(-2),['Boss.psd','two']);assert.equal(rows().length,0);
});
test('what was refused outright is not asked about again',async t=>{
    const d=desk(t,{refuse:[Object.assign(new Error('No'),{status:400})]});await d.edits.edit(PLACE,d.art);
    d.save('edit-1','one');await until(()=>rows()[0]?.dataset.failed==='');assert.equal(d.tag('edit-1').trying,undefined);
    d.save('edit-1','two');await until(()=>d.files.get('edit-1').changed===null);assert.deepEqual(d.posted.map(p=>p.baseVersionId),['v1','v1']);
});
test('a refusal waits for the person, and what they saved stays theirs',async t=>{
    const d=desk(t,{refuse:[Object.assign(new Error('Design doc is closed'),{status:409})]});await d.edits.edit(PLACE,d.art);
    d.save('edit-1','one');await until(()=>rows()[0]&&text(rows()[0])==='Design doc is closed');await new Promise(resolve=>setTimeout(resolve,60));assert.equal(d.posted.length,1);
    rows()[0].children[2].onclick();await d.idle();assert.equal(rows().length,0);assert.ok(d.files.get('edit-1').changed);
    d.save('edit-1','two');await d.idle();assert.equal(d.files.get('edit-1').changed,null);
});
test('a save during an upload takes its place',async t=>{
    let release;const waiting=new Promise(resolve=>{release=resolve;});let first=true;
    const d=desk(t,{preview:async()=>{if(first){first=false;await waiting;}return null;}});await d.edits.edit(PLACE,d.art);
    d.save('edit-1','one');await until(()=>!first);d.save('edit-1','two');release();await d.idle();
    assert.deepEqual(d.stored,[['Boss.psd','two']]);assert.equal(d.posted.length,1);assert.equal(rows().length,0);
});
test('after a restart only one’s own unsent changes are offered, and sent when told to',async t=>{
    const d=desk(t);await d.edits.edit(PLACE,d.art);const f=d.files.get('edit-1');f.bytes='later';f.changed={hash:'h',size:5};
    const other=d.make('someone else');await other.start();assert.equal(rows().length,0);other.dispose();
    await d.edits.start();assert.equal(rows().length,1);assert.match(text(rows()[0]),/not uploaded/);assert.equal(d.posted.length,0);
    rows()[0].children[1].onclick();await until(()=>d.posted.length===1);await d.idle();assert.deepEqual(d.stored[0],['Boss.psd','later']);assert.equal(rows().length,0);
});
test('a file the app saved beside is offered once',async t=>{
    const d=desk(t);await d.edits.edit(PLACE,d.art);const event=()=>dispatchEvent(new CustomEvent('solo:edit-file',{detail:{kind:'beside',id:'edit-1',name:'Boss.psd',tag:d.files.get('edit-1').tag,other:'Boss.af'}}));
    event();event();assert.equal(rows().length,1);rows()[0].children[1].onclick();await until(()=>d.told.length===1);assert.deepEqual(d.told,[['beside','edit-1','Boss.af',true]]);
});
test('an id this device gave is swapped for the one the instance did',async t=>{
    const d=desk(t);await d.edits.edit(PLACE,d.art);dispatchEvent(new CustomEvent('solo-docs-art-sent',{detail:{ids:[['v1','real'],['art','real art']]}}));
    await until(()=>d.tag('edit-1').basis==='real');assert.equal(d.tag('edit-1').artId,'real art');
});

test('the desktop editor never opens an incomplete or oversized download', async t => {
    const d = desk(t);
    for (const content of ['short', 'more than the file size']) {
        d.edits.open = async () => new Response(content);
        await d.edits.edit(PLACE, d.art);
        assert.equal(d.files.size, 0);
        assert.equal(d.told.at(-1)[0], 'EditProblem');
    }
    assert.deepEqual(d.opened, []);
});
