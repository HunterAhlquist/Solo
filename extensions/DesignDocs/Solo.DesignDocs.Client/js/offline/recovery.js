import * as Y from 'yjs';
import {Zip,ZipDeflate,ZipPassThrough,strToU8} from 'fflate';
import {encode} from '../sync/protocol.js';
import {projectVault} from './store.js';
import {sketchStrokes} from '../sketch/objects.js';
import {paint} from '../sketch/render.js';
import {loadFont} from '../sketch/font.js';
import {exportSketch} from '../io/vault.js';

// Written out as it is made: original art files don't fit in memory, and are compressed already.
async function archive(files,art){
    const parts=[];let failure;const zip=new Zip((error,data)=>{if(error)failure=error;else parts.push(new Blob([data]));});
    for(const [path,data] of Object.entries(files)){const entry=new ZipDeflate(path);zip.add(entry);entry.push(data,true);}
    for(const [path,blob] of art){
        const entry=new ZipPassThrough(path);zip.add(entry);
        for(let at=0;at<blob.size;at+=8*1024*1024)entry.push(new Uint8Array(await blob.slice(at,at+8*1024*1024).arrayBuffer()));
        entry.push(new Uint8Array(),true);
    }
    zip.end();if(failure)throw failure;return new Blob(parts,{type:'application/zip'});
}
// The originals this device has, those it still has to send above all, under the names people know them by.
async function artFiles(vault,transfers,taken){
    const files=[],names=new Set(taken.map(name=>name.toLowerCase())),ops=await transfers.ops(vault.id);
    const list=[...ops.map(op=>({title:op.title,name:op.name,fileId:op.fileId})),...(vault.base.art?.art??[]).map(art=>({title:art.title,name:art.current.name,fileId:art.current.fileId}))];
    for(const item of list){
        const blob=await transfers.store.blob(item.fileId);if(!blob)continue;
        const type=/.(\.[a-z0-9]{1,10})$/i.exec(item.name)?.[1]??'';let path=`Concept art/${item.title}${type}`;
        for(let n=2;names.has(path.toLowerCase());n++)path=`Concept art/${item.title} ${n}${type}`;
        names.add(path.toLowerCase());files.push([path,blob]);
    }
    return files;
}

export async function recoveryArchive(store,vaultId,transfers=null){
    const vault=await store.get('vaults',vaultId),queue=(await store.all('queue')).filter(r=>r.vaultId===vaultId);
    const documents=(await store.all('documents')).filter(r=>r.vaultId===vaultId),images=(await store.all('images')).filter(r=>r.vaultId===vaultId);
    const base=structuredClone(vault.base);
    if(vault.recovery){for(const group of ['folders','notes'])for(const row of vault.recovery.tree[group])if(!base.tree[group].some(r=>r.id===row.id))base.tree[group].push(row);for(const row of vault.recovery.sketches)if(!base.sketches.some(r=>r.id===row.id))base.sketches.push(row);}
    const source=projectVault({...vault,base},queue),files={};
    const folderPath=id=>{const parts=[],seen=new Set();while(id&&!seen.has(id)){seen.add(id);const folder=source.tree.folders.find(f=>f.id===id);if(!folder)break;parts.unshift(folder.name);id=folder.parentId;}return parts;};
    for(const note of source.tree.notes){
        const doc=new Y.Doc(),state=documents.find(d=>d.id===note.id);if(state)Y.applyUpdate(doc,state.state);
        let path=folderPath(note.folderId).concat(note.name+'.md').join('/');if(files[path])path=path.slice(0,-3)+'-'+note.id+'.md';
        let markdown=state?doc.getText('markdown').toString():note.markdown??'';
        if(typeof document!=='undefined')for(const sketch of source.sketches.filter(s=>s.noteId===note.id))markdown=exportSketch(markdown,sketch,path).markdown;
        files[path]=strToU8(markdown);doc.destroy();
    }
    for(const image of images)files[image.path]=image.data;
    if(typeof document!=='undefined')for(const sketch of source.sketches){
        const state=documents.find(d=>d.id===sketch.id);if(!state)continue;const doc=new Y.Doc();Y.applyUpdate(doc,state.state);
        const canvas=document.createElement('canvas'),style=getComputedStyle(document.body);
        paint(canvas.getContext('2d'),sketchStrokes(doc),[...doc.getMap('texts')].map(([id,text])=>({id,...text.toJSON()})),{...sketch,...doc.getMap('meta').toJSON()},
            {font:await loadFont(),frame:0,exporting:true,themeInk:style.color,paperColor:style.getPropertyValue('--mud-palette-surface')||'white'});
        const blob=await new Promise(resolve=>canvas.toBlob(resolve,'image/png'));files[sketch.path+'.png']=new Uint8Array(await blob.arrayBuffer());doc.destroy();
    }
    files['solo-recovery.json']=strToU8(JSON.stringify({format:'solo-offline-recovery-v1',vault,documents:documents.map(d=>({...d,state:encode(d.state)})),queue:queue.map(r=>({...r,data:r.data?encode(r.data):null,command:r.command?{...r.command,data:r.command.data?encode(r.command.data):null}:null}))}));
    return {name:(source.tree.vault.name||'vault')+'-recovery.zip',blob:await archive(files,transfers?await artFiles(vault,transfers,Object.keys(files)):[])};
}
