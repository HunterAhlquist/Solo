import test from 'node:test';import assert from 'node:assert/strict';import {unzipSync,zipSync} from 'fflate';import * as Y from 'yjs';
import { inspectZip,batches,markdownFromState,exportSketch,exportArt,zipNames,createTransfer } from './vault.js';import { resolvePath } from '../media/vault-paths.js';import {encode} from '../sync/protocol.js';
const utf8=new TextEncoder();
test('an oversized path or folder chain is skipped without losing valid notes', () => {
    const valid = 'f/'.repeat(64) + 'Note.md';
    const plan = inspectZip(zipSync({
        [valid]: utf8.encode('kept'),
        ['f/' + valid]: utf8.encode('too deep'),
        [('x'.repeat(200) + '/').repeat(6) + 'Note.md']: utf8.encode('too long'),
    }));
    assert.deepEqual(plan.notes, [{ path: valid, markdown: 'kept' }]);
    assert.equal(plan.skipped.length, 2);
});
test('import keeps BOM, CRLF, front matter and dataview text unchanged',()=>{
    const original='\uFEFF---\r\ntitle: Café\r\n---\r\n# Note\r\n```dataview\r\nLIST\r\n```\r\n';
    const plan=inspectZip(zipSync({'Note.md':utf8.encode(original),'.obsidian/config.json':utf8.encode('{}'),'Board.canvas':utf8.encode('{}'),'Drawing.excalidraw.md':utf8.encode('drawing')}));
    assert.equal(plan.notes.length,1);assert.equal(plan.notes[0].markdown,original);assert.deepEqual(utf8.encode(markdownFromState({seedMarkdown:plan.notes[0].markdown,updates:[]})),utf8.encode(original));assert.equal(plan.skipped.length,2);
});
test('only embedded images import and percent paths resolve',()=>{
    const zip=zipSync({'Folder/Note.md':utf8.encode('![[pictures/a b.png]] ![](../pictures/a%20b.png)'), 'pictures/a b.png':new Uint8Array([1]),'unused.png':new Uint8Array([2])});
    const plan=inspectZip(zip);assert.deepEqual(plan.images.map(i=>i.path),['pictures/a b.png']);assert.ok(plan.skipped.some(s=>s.includes('unused.png')));
});
test('path lookup prefers exact paths and refuses ambiguous basenames',()=>{
    assert.equal(resolvePath(['a/x.png','b/x.png'],'a/x.png'),'a/x.png');assert.equal(resolvePath(['a/x.png','b/x.png'],'x.png'),null);
    assert.equal(resolvePath(['a/x.png'],'x.png'),'a/x.png');assert.equal(resolvePath(['a/x.png'],'../x.png','a/notes/n.md'),'a/x.png');
});
test('notes batch under both the count and body limits',()=>{
    const groups=batches(Array.from({length:201},(_,i)=>({path:`${i}.md`,markdown:'a'})));assert.deepEqual(groups.map(g=>g.length),[100,100,1]);
    const large=batches(Array.from({length:10},(_,i)=>({path:`${i}.md`,markdown:'x'.repeat(1000000)})));assert.ok(large.length>1);
    for(const notes of large)assert.ok(utf8.encode(JSON.stringify({notes})).length<=5*1024*1024);
});
test('export reconstructs exact Yjs text instead of a lagging markdown copy',()=>{
    const doc=new Y.Doc();doc.getText('markdown').insert(0,'Exact\r\ntext\n');
    const state={seedMarkdown:null,updates:[{data:encode(Y.encodeStateAsUpdate(doc))}]};assert.equal(markdownFromState(state),'Exact\r\ntext\n');doc.destroy();
});
test('existing file conflicts are shown before import',()=>{assert.deepEqual(inspectZip(zipSync({'A.md':utf8.encode('A')}),['A.md']).conflicts,['A.md']);});
test('image-like text in code blocks is preserved without importing that image',()=>{
    const plan=inspectZip(zipSync({'A.md':utf8.encode('```dataview\n![[unused.png]]\n```\n'), 'unused.png':new Uint8Array([1])}));assert.equal(plan.images.length,0);assert.ok(plan.notes[0].markdown.includes('![[unused.png]]'));
});
test('external embeds do not accidentally resolve to a local basename',()=>{assert.equal(resolvePath(['x.png'],'https://outside.test/x.png'),null);});
test('video imports warn once and never classify the embed as a missing photo',()=>{
    const text='![[clip.mp4]]\n![](media/demo.MOV)\n',plan=inspectZip(zipSync({'Note.md':utf8.encode(text),'clip.mp4':new Uint8Array([1]),'media/demo.MOV':new Uint8Array([2])}));
    assert.equal(plan.notes[0].markdown,text);assert.equal(plan.images.length,0);assert.equal(plan.skipped.filter(s=>/video/i.test(s)).length,2);assert.ok(!plan.skipped.some(s=>s.includes('image missing')));
});
test('common vault and OS metadata is silently ignored, including AppleDouble notes',()=>{
    const entries={'Note.md':utf8.encode('Keep this')};for(const path of ['.DS_Store','__MACOSX/._Note.md','Nested/._Note.md','Nested/.DS_Store','.obsidian/workspace.json','.git/config','Thumbs.db','desktop.ini','.AppleDouble/Note.md'])entries[path]=new Uint8Array([0]);
    const plan=inspectZip(zipSync(entries));assert.deepEqual(plan.notes.map(n=>n.path),['Note.md']);assert.deepEqual(plan.skipped,[]);
});

test('same-named sketches export into separate note paths with legacy and full embeds intact',()=>{
    const first={name:'Plan',path:'attachments/first/Plan.sketch'},second={name:'Plan',path:'attachments/second/Plan.sketch'};
    const text='![[Plan.sketch]] ![[attachments/first/Plan.sketch|Plan]] ![Plan](<attachments/first/Plan.sketch>) ![Plan](Plan.sketch)\n`![[Plan.sketch]]`\n```\n![[Plan.sketch]]\n```';
    const a=exportSketch(text,first),b=exportSketch('![[Plan.sketch]]',second);
    assert.notEqual(a.path,b.path);
    assert.equal(exportSketch('![Plan](Plan.sketch)',first,'Folder/Note.md').markdown,`![Plan](../${a.path})`);
    assert.equal(a.path,'attachments/first/Plan.sketch.png');
    assert.ok(a.markdown.startsWith(`![[${a.path}]] ![[${a.path}|Plan]] ![Plan](<${a.path}>) ![Plan](${a.path})`));
    assert.ok(a.markdown.endsWith('`![[Plan.sketch]]`\n```\n![[Plan.sketch]]\n```'));
    assert.equal(b.markdown,`![[${b.path}]]`);
    assert.equal(exportSketch('![[attachments/first/Plan.sketch]]',second).markdown,'![[attachments/first/Plan.sketch]]');
});

test('exported art keeps its title, and every embed of it follows, from any note',()=>{
    const files=new Map([['attachments/a/boss.art','attachments/a/Boss $& (final).webp']]);
    const text='![[attachments/a/boss.art|300]] ![[boss.art]] ![boss.art](<attachments/a/boss.art>) ![boss.art](boss.art "boss.art")\n`![[boss.art]]`\n![[other.art]] ![[boss.png]]';
    assert.equal(exportArt(text,files,'Folder/Note.md'),'![[attachments/a/Boss $& (final).webp|300]] ![[attachments/a/Boss $& (final).webp]] ![boss.art](<../attachments/a/Boss $& (final).webp>) ![boss.art](../attachments/a/Boss%20$&%20%28final%29.webp "boss.art")\n`![[boss.art]]`\n![[other.art]] ![[boss.png]]');
    assert.equal(exportArt(text,new Map()),text);
});
test('names in the ZIP never land on another file',()=>{
    const claim=zipNames(['attachments/a/Boss.png']);
    assert.equal(claim('attachments/a/','boss','.png'),'attachments/a/boss 2.png');assert.equal(claim('attachments/a/','Boss','.png'),'attachments/a/Boss 3.png');
    assert.equal(claim('attachments/b/','Boss','.png'),'attachments/b/Boss.png');assert.equal(claim('attachments/a/','What? "Boss"','.psd'),'attachments/a/What- -Boss-.psd');
});
test('an export puts art in the ZIP as its picture, and as its own file when asked',async t=>{
    const png=Uint8Array.of(0x89,0x50,0x4e,0x47,1),psd=utf8.encode('8BPS'),doc=new Y.Doc(),said=[];let zip,clicks=0;
    doc.getText('markdown').insert(0,'![[attachments/a/boss.art]]');const update=encode(Y.encodeStateAsUpdate(doc));doc.destroy();
    const real={solo:globalThis.solo,document:globalThis.document,open:URL.createObjectURL,revoke:URL.revokeObjectURL};
    t.after(()=>{globalThis.solo=real.solo;globalThis.document=real.document;URL.createObjectURL=real.open;URL.revokeObjectURL=real.revoke;});
    globalThis.solo={files:{open:async id=>new Response({preview:png,original:psd}[id])}};
    globalThis.document={createElement:()=>({click(){clicks++;},remove(){}}),body:{append(){}},fonts:{add(){}}};
    URL.createObjectURL=blob=>{zip=blob;return 'blob:zip';};URL.revokeObjectURL=()=>{};
    const bridge={invokeMethodAsync:async(name,value)=>name==='State'?{updates:[{data:update}]}:void said.push(value)};
    const manifest={notes:[{id:'n',path:'Boss.md'}],sketches:[],images:[],art:[{path:'attachments/a/boss.art',title:'Boss',fileName:'Boss.psd',size:psd.length,previewFileId:'preview',fileId:'original'}]};
    const run=async originals=>{const transfer=createTransfer(bridge,{name:'Vault'});await transfer.export({...manifest,originals});transfer.dispose();return unzipSync(new Uint8Array(await zip.arrayBuffer()));};
    const plain=await run(false);assert.deepEqual(Object.keys(plain).sort(),['Boss.md','attachments/a/Boss.png']);assert.deepEqual(plain['attachments/a/Boss.png'],png);
    assert.equal(new TextDecoder().decode(plain['Boss.md']),'![[attachments/a/Boss.png]]');
    const whole=await run(true);assert.deepEqual(whole['attachments/a/Boss.psd'],psd);assert.equal(clicks,2);assert.ok(said.includes('Exporting Boss.psd'));
});
