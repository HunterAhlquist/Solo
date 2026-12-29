import test from 'node:test';
import assert from 'node:assert/strict';
import { initializeCanvas,writePsd } from 'ag-psd';
import { zipSync } from 'fflate';
import { artKind,artPicture,shrink } from './art-formats.js';
import { ArtUploads,artPanel,fileSize,isArt,isArtFile } from './art.js';
import { Images } from './images.js';
initializeCanvas(null,(width,height)=>({width,height,data:new Uint8ClampedArray(width*height*4)}));

const PNG=Buffer.from('iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+jH4sAAAAASUVORK5CYII=','base64');
const solid=(width,height,color)=>{const data=new Uint8ClampedArray(width*height*4);for(let i=0;i<data.length;i+=4)data.set(color,i);return {width,height,data};};
const psd=(options={},composite=solid(8,4,[200,100,50,255]),extra={})=>new Blob([writePsd({width:8,height:4,imageData:composite,...extra,
    children:[{name:'Ink',imageData:solid(8,4,[1,2,3,128])},{name:'Paper',imageData:solid(8,4,[9,9,9,255])}]},options)]);
// Counts what is read, so a test can say that the layers weren't.
const counted=blob=>{const file={size:blob.size,read:0,slice(from=0,to=blob.size,type){file.read+=0;const part=blob.slice(from,to,type);const load=part.arrayBuffer.bind(part);part.arrayBuffer=()=>{file.read+=part.size;return load();};return part;}};return file;};
const image=async found=>Buffer.from(await found.image.arrayBuffer());

for(const [name,options] of [['PSD',{}],['PSB, for large documents',{psb:true}]])test(`the flattened image of a ${name} is its preview, not a layer`,async()=>{
    const found=await artPicture(psd(options));
    assert.deepEqual([found.width,found.height],[8,4]);assert.deepEqual([...found.pixels.slice(0,4)],[200,100,50,255]);
});
test('a PSD with a transparent background keeps it',async()=>{
    const found=await artPicture(psd({},solid(8,4,[200,100,50,128])));
    assert.equal(found.pixels[3],128);assert.ok(Math.abs(found.pixels[0]-200)<=2,'and its colours, which the file mixes with white');
});
test('the layers of a PSD are never loaded',async()=>{
    const noise=(w,h)=>{const d=solid(w,h,[0,0,0,255]);for(let i=0;i<d.data.length;i++)d.data[i]=i%4===3?255:Math.random()*256;return d;};
    const blob=new Blob([writePsd({width:256,height:256,imageData:solid(256,256,[5,6,7,255]),children:Array.from({length:12},(_,i)=>({name:'L'+i,imageData:noise(256,256)}))})]);
    const file=counted(blob),parts=[];const RealBlob=globalThis.Blob;
    globalThis.Blob=class extends RealBlob{constructor(p,o){super(p,o);parts.push(this.size);}};
    try{assert.deepEqual([...(await artPicture(file)).pixels.slice(0,3)],[5,6,7]);}finally{globalThis.Blob=RealBlob;}
    assert.ok(blob.size>2_000_000);assert.ok(file.read+Math.max(...parts)<50_000,`${file.read} + ${parts}`);
});
test('a PSD that says its flattened image is not real has no preview',async()=>{
    const info={hasRealMergedData:false,writerName:'Adobe Photoshop',readerName:'Adobe Photoshop',fileVersion:1};
    assert.equal(await artPicture(psd({},undefined,{imageResources:{versionInfo:info}})),null);
    assert.ok(await artPicture(psd({},undefined,{imageResources:{versionInfo:{...info,hasRealMergedData:true}}})));
});
for(const [app,files] of [
    ['Krita',{mimetype:[new Uint8Array(4),{level:0}],'preview.png':new Uint8Array(9),'mergedimage.png':[PNG,{level:0}]}],
    ['OpenRaster',{mimetype:[new Uint8Array(4),{level:0}],'Thumbnails/thumbnail.png':new Uint8Array(9),'mergedimage.png':[PNG,{level:9}]}],
    ['Procreate',{'Document.archive':new Uint8Array(50),'QuickLook/Thumbnail.png':[PNG,{level:6}]}],
])test(`the picture ${app} keeps in its file is its preview`,async()=>{
    assert.deepEqual(await image(await artPicture(new Blob([zipSync(files)]))),PNG);
});
test('other archives, damaged ones, and pictures that are not PNGs have no preview',async()=>{
    assert.equal(await artPicture(new Blob([zipSync({'a.txt':new Uint8Array(5)})])),null);
    assert.equal(await artPicture(new Blob([zipSync({'mergedimage.png':new Uint8Array(50)})])),null);
    const whole=zipSync({'mergedimage.png':PNG});assert.equal(await artPicture(new Blob([whole.subarray(0,whole.length-30)])),null);
});
test("an Affinity file's preview is the last PNG in it, wherever that starts",async()=>{
    const head=Uint8Array.of(0,0xff,0x4b,0x41),block=4*1024*1024;
    // One of them has its signature across the edge of what is read at a time.
    for(const tail of [202,block-PNG.length-4,block+1000])assert.deepEqual(await image(await artPicture(new Blob([head,new Uint8Array(300),Uint8Array.of(137,80,78,71,13,10,26,10),new Uint8Array(5000),PNG,new Uint8Array(tail)]))),PNG);
    assert.equal(await artPicture(new Blob([head,new Uint8Array(300)])),null);
});
test('a file is known by its bytes, not its name',async()=>{
    assert.equal(await artKind(psd()),'psd');assert.equal(await artKind(new Blob([PNG])),null);assert.equal(await artKind(new Blob([])),null);
    assert.ok(isArt('attachments/x/Boss.art'));assert.ok(!isArt('Boss.artwork'));assert.ok(isArtFile('Boss.PSD'));assert.ok(!isArtFile('boss.png'));
});
test('a large picture is averaged down, and transparent pixels lend it no colour',()=>{
    const data=new Uint8ClampedArray(4*2*4);for(let i=0;i<8;i++)data.set(i%2?[255,0,0,255]:[0,255,0,0],i*4);
    const small=shrink({data,width:4,height:2},2);
    assert.deepEqual([small.width,small.height],[2,1]);assert.deepEqual([...small.pixels],[255,0,0,128,255,0,0,128]);
    assert.deepEqual([...shrink({data:Uint16Array.of(65535,0,32768,65535),width:1,height:1}).pixels],[255,0,128,255]);
    assert.deepEqual([...shrink({data:Float32Array.of(1,0,.2140,1),width:1,height:1}).pixels],[255,0,127,255],'32-bit documents hold linear light');
});
test('sizes read as a file manager shows them',()=>assert.deepEqual([400,86_608,1_200_000,48_300_000,2_500_000_000].map(fileSize),['1 KB','87 KB','1.2 MB','48 MB','2.5 GB']));

// ------------------------------------------------------------------ uploading
class Element{
    constructor(){this.children=[];this.dataset={};this.hidden=false;this.attributes={};}
    append(...items){for(const item of items){item.parent?.children.splice(item.parent.children.indexOf(item),1);item.parent=this;this.children.push(item);}}
    remove(){if(this.parent)this.parent.children.splice(this.parent.children.indexOf(this),1);this.parent=null;}
    setAttribute(name,value){this.attributes[name]=value;}removeAttribute(name){delete this.attributes[name];}
}
const uploads=(t,{answers={},upload,preview=async()=>new Blob([PNG],{type:'image/webp'})}={})=>{
    const listeners=new Map();globalThis.document={createElement:()=>new Element(),body:new Element()};
    t.mock.method(globalThis,'addEventListener',(name,action)=>listeners.set(name,action));t.mock.method(globalThis,'removeEventListener',name=>listeners.delete(name));
    const calls=[],sent=[],cancelled=[],inserted=[],changed=[];let next=0;
    const files={cancel:async id=>{cancelled.push(id);},upload:upload??(async(blob,options)=>{const id='file-'+ ++next;options.onStarted(id);options.onProgress?.(blob.size,blob.size);sent.push({blob,name:options.name,id,extension:options.extensionId,project:options.projectId});return {id};})};
    const art=new ArtUploads({invokeMethodAsync:async(method,...args)=>{calls.push([method,...args]);const answer=answers[method];return typeof answer==='function'?answer(...args):answer??{path:'attachments/n/Boss.art',error:null};}},'project',
        {place:()=>text=>{inserted.push(text);return true;},changed:async path=>{changed.push(path);},modal:action=>action(),preview,files:()=>files});
    t.after(()=>art.dispose());
    return {art,calls,sent,cancelled,inserted,changed,listeners,files};
};
globalThis.addEventListener??=()=>{};globalThis.removeEventListener??=()=>{};
const boss=new File([new Uint8Array(500)],'Boss.psd');
const until=async condition=>{for(let i=0;i<200&&!condition();i++)await new Promise(resolve=>setTimeout(resolve,2));assert.ok(condition());};

test('adding art sends the file and its preview, and only then puts it in the note',async t=>{
    const {art,calls,sent,inserted}=uploads(t);
    await art.add(boss,{insert:art.place()});
    assert.deepEqual(sent.map(s=>[s.name,s.extension,s.project]),[['Boss.psd','design-docs','project'],['preview.webp','design-docs','project']]);
    assert.deepEqual(calls,[['AddArt','file-1','file-2']]);assert.deepEqual(inserted,['![[attachments/n/Boss.art]]']);assert.equal(art.active.size,0);assert.equal(artPanel().children.length,0);
});
test('a replacement names the version that was shown, and refreshes rather than inserts',async t=>{
    const {art,calls,inserted,changed}=uploads(t),shown={id:'art',current:{id:'version-1',previewFileId:'old'}};
    await art.add(boss,{replacing:shown});
    assert.deepEqual(calls,[['ReplaceArt','art','file-1','file-2','version-1']]);assert.deepEqual(changed,['attachments/n/Boss.art']);assert.deepEqual(inserted,[]);
});
for(const [answer,expected] of [['keep','old'],['none',null]])test(`a file without a picture asks, and "${answer}" goes on without one`,async t=>{
    const {art,calls,sent}=uploads(t,{preview:async()=>null,answers:{AskForPreview:answer}}),shown={id:'art',current:{id:'v1',previewFileId:'old'}};
    await art.add(boss,{replacing:shown});
    assert.deepEqual(calls,[['AskForPreview','Boss.psd',true,null],['ReplaceArt','art','file-1',expected,'v1']]);assert.equal(sent.length,1);
});
test('closing that question adds nothing and sends nothing',async t=>{
    const {art,calls,sent,inserted}=uploads(t,{preview:async()=>null,answers:{AskForPreview:()=>null}});
    await art.add(boss,{insert:art.place()});assert.deepEqual(calls.map(c=>c[0]),['AskForPreview']);assert.deepEqual([sent,inserted],[[],[]]);
});
test('trying again carries on with the upload that failed and repeats nothing that worked',async t=>{
    const attempts=[];let previews=0,refuse=true;
    const upload=async(blob,options)=>{attempts.push([options.name,options.resume]);options.onStarted('u-'+options.name);if(attempts.length===1)throw new Error("Couldn't reach the instance.");return {id:'u-'+options.name};};
    const {art,calls,inserted}=uploads(t,{upload,preview:async()=>{previews++;return new Blob([PNG],{type:'image/webp'});},answers:{AddArt:()=>refuse?(refuse=false,{error:'Design doc is closed'}):{path:'p.art',error:null}}});
    const done=art.add(boss,{insert:art.place()}),row=()=>artPanel().children[0],[text,retry]=[()=>row().children[0].children[1].textContent,()=>row().children[1]];
    await until(()=>row()&&!retry().hidden);assert.equal(text(),"Couldn't reach the instance.");retry().onclick();
    await until(()=>row()&&text()==='Design doc is closed'&&!retry().hidden);assert.deepEqual(inserted,[]);retry().onclick();await done;
    assert.deepEqual(attempts,[['Boss.psd',undefined],['Boss.psd','u-Boss.psd'],['preview.webp',undefined]]);assert.equal(previews,1);assert.equal(calls.filter(c=>c[0]==='AddArt').length,2);assert.deepEqual(inserted,['![[p.art]]']);
});
test('cancelling, or closing the note, stops the upload and drops what was sent',async t=>{
    for(const stop of [art=>artPanel().children[0].children[2].onclick(),art=>art.dispose()]){
        const upload=(blob,options)=>new Promise((_,reject)=>{options.onStarted('started');options.signal.addEventListener('abort',()=>reject(options.signal.reason));});
        const {art,calls,cancelled,inserted,listeners}=uploads(t,{upload});const done=art.add(boss,{insert:art.place()});
        await until(()=>[...art.active][0]?.ids.size===1);
        const event={preventDefault(){this.prevented=true;}};listeners.get('beforeunload')(event);assert.ok(event.prevented,'the browser asks before the tab closes');
        stop(art);await done;assert.deepEqual(cancelled,['started']);assert.deepEqual([calls,inserted],[[],[]]);
    }
});
test('art whose place in the note is gone is not lost',async t=>{
    const {art,calls}=uploads(t);await art.add(boss,{insert:()=>false});
    assert.deepEqual(calls.at(-1),['Status','The concept art was added. Insert it from Attachments.']);
});

// ------------------------------------------------------------------ in the note
test('art is drawn from its stored preview, named by its title, and replaced from the version on screen',async t=>{
    t.mock.method(URL,'createObjectURL',()=>'blob:x');t.mock.method(URL,'revokeObjectURL',()=>{});
    const info={id:'art',title:'Ogre',fileName:'Ogre.kra',current:{id:'v2',previewFileId:'p2'},conflicts:[]},opened=[],replacing=[];
    globalThis.solo={files:{open:async id=>{opened.push(id);return new Response(PNG);}}};t.after(()=>{delete globalThis.solo;});
    const images=new Images({invokeMethodAsync:async()=>info},true,()=>{},()=>{},{replaceArt:shown=>replacing.push(shown)}),path='attachments/n/Boss%20sketch.art';
    assert.equal(images.name('attachments/n/Boss sketch.art'),'Boss sketch');
    await images.resolve(path);assert.deepEqual(opened,['p2']);assert.equal(images.name(path),'Ogre');assert.equal(images.identities.get(path),'art');
    images.replace(path);assert.deepEqual(replacing,[info]);
    images.canWrite=false;images.replace(path);assert.equal(replacing.length,1);
});
