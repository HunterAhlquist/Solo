// One drawing that both rasterizers are held to: render.js here, and the server's in
// Solo.DesignDocs.Tests/PictureTests.cs. When a change to render.js is meant to change how a stroke
// looks, change Drawing/SketchPainter.cs with it, and write the fixture again with
// SOLO_WRITE_FIXTURE=1 node --test server/sketch.test.js
import test from 'node:test';import assert from 'node:assert/strict';
import { createHash } from 'node:crypto';
import { readFile, writeFile } from 'node:fs/promises';
import * as Y from 'yjs';
import { moveStroke, sketchStrokes } from '../sketch/objects.js';
import { pageSize, rasterize, connectedRegion, splitSelection } from '../sketch/render.js';
import { readSketch } from './sketch.js';

const file=new URL('../../../Solo.DesignDocs.Tests/Fixtures/sketch.json',import.meta.url);
const bytes=text=>new Uint8Array(Buffer.from(text,'base64'));
const text=data=>Buffer.from(data).toString('base64');

function drawn(){
    const doc=new Y.Doc({gc:false}),updates=[];doc.clientID=7;doc.on('update',update=>updates.push(text(update)));
    const wave=(y,n,step=7.3)=>Array.from({length:n},(_,i)=>[20.25+i*step,y+Math.sin(i/2)*18,(Math.sin(i/3)+1)/2]);
    const add=(id,more)=>doc.getArray('ops').push([{id,tool:'pen',ink:'theme',level:1,seed:id.length*7919+id.charCodeAt(0),pointerType:'pen',points:wave(60,40),...more}]);
    doc.getMap('meta').set('pageSize','A5');
    add('pressed',{peak:14});add('mouse',{pointerType:'mouse',level:3,ink:'red',points:wave(120,30)});add('thin',{level:0,ink:'blue',peak:1,points:wave(170,45,4.5)});
    add('widest',{level:4,ink:'green',peak:24,seed:-2147483648,points:wave(240,20)});add('dot',{ink:'purple',points:[[300,40,1]]});
    add('unknown ink',{ink:'gold',points:wave(300,25)});add('off the page',{points:[[-30,350,.4],[460.5,365.5,.9]]});
    add('broken',{points:[[40,400,.5],[null,3,1],[80,400,.5],[120,410,.5],[150,400]]});add('no pressure',{pointerType:'mouse',points:[[40,430],[200,440.5]]});
    add('eraser',{tool:'eraser',level:4,points:[[100,30,1],[140,330,1]]});
    // Cut in two and one half moved, as a selection does.
    const [width,height]=pageSize({pageSize:'A5'}),ops=sketchStrokes(doc),raster=rasterize(ops,width,height),at=ops.findIndex(s=>s.id==='mouse');
    const region=connectedRegion(raster,width,height,180,Math.round(120+Math.sin((180-20.25)/7.3/2)*18));
    if(!region)throw new Error('Nothing where the stroke should be.');
    const {stationary,moved}=splitSelection([ops[at]],region,width,height,15,260.5,new Set(['mouse']));
    doc.transact(()=>moveStroke(doc,ops[at],{stationary,moved}));
    return updates;
}
const open=updates=>{const doc=new Y.Doc();for(const update of updates)Y.applyUpdate(doc,bytes(update));return doc;};
function ink(updates){const doc=open(updates),[width,height]=pageSize(doc.getMap('meta').toJSON());return {width,height,ink:createHash('sha256').update(rasterize(sketchStrokes(doc),width,height).pixels).digest('hex')};}
function written(){
    const doc=new Y.Doc();doc.clientID=9;const box=new Y.Map(),words=new Y.Text();words.insert(0,'Boss arena');words.format(0,4,{bold:true,ink:'red'});words.insert(10,'\n竜の巣');
    box.set('x',60);box.set('y',500);box.set('fontSize',24);box.set('ink','blue');box.set('text',words);doc.getMap('texts').set('t1',box);return text(Y.encodeStateAsUpdate(doc));
}
// What nobody draws, but anyone who can write to a sketch can send: a moved stroke that is its own moved
// part, more boxes in boxes than a stack is deep, a stroke that is nothing, and a page called "constructor".
function hostile(){
    const make=(id,fill)=>{const doc=new Y.Doc();doc.clientID=id;doc.transact(()=>fill(doc));return text(Y.encodeStateAsUpdate(doc));};
    let deep=[];for(let i=0;i<5000;i++)deep=[deep];
    return {cycle:make(11,doc=>{const part={id:'p',relocates:'a'};doc.getMap('cuts').set('a',{placement:'p',moved:[part],stationary:[]});doc.getArray('ops').push([part]);}),
        deep:make(12,doc=>doc.getMap('meta').set('x',deep)),nothing:make(13,doc=>doc.getArray('ops').push([null])),
        page:make(14,doc=>{doc.getMap('meta').set('pageSize','constructor');doc.getMap('meta').set('orientation','landscape');})};
}

if(process.env.SOLO_WRITE_FIXTURE){const updates=drawn();await writeFile(file,JSON.stringify({updates,...ink(updates),words:written(),hostile:hostile()},null,1)+'\n');}
const fixture=JSON.parse(await readFile(file,'utf8'));

test('the drawing both rasterizers are tested with still looks as it did',()=>assert.deepEqual(ink(fixture.updates),{width:fixture.width,height:fixture.height,ink:fixture.ink}));
test('a sketch is read for the server with its page, its strokes and its text',()=>{
    const page=JSON.parse(readSketch([...fixture.updates,fixture.words].map(bytes),JSON.stringify({pageSize:'A4',orientation:'portrait',pattern:'grid'}),(words,size)=>words.length*size/2));
    assert.deepEqual([page.width,page.height,page.pattern],[420,595,'grid']);
    // The moved stroke is its two halves, and what marks its new place is not a stroke.
    assert.equal(page.strokes.length,sketchStrokes(open(fixture.updates)).length);
    assert.ok(page.strokes.every(s=>s.points.length%3===0));
    assert.equal(page.texts[0].text,'Boss arena\n竜の巣');
    assert.deepEqual(page.texts[0].runs.map(r=>[r.text,r.x,r.bold,r.ink]),[['Boss',60,true,2],[' arena',108,false,3],['竜の巣',60,false,3]]);
});
test('a sketch that says more than fits a page is cut there, and one of nonsense is still a page',()=>{
    const read=fill=>{const doc=new Y.Doc(),box=new Y.Map(),words=new Y.Text();doc.getMap('texts').set('t',box);box.set('x',0);box.set('y',0);box.set('text',words);fill(box,words);
        return JSON.parse(readSketch([Y.encodeStateAsUpdate(doc)],'{}',(text,size)=>text.length*size/2)).texts[0];};
    const long=read((box,words)=>{words.insert(0,'W'.repeat(100_000));words.format(0,50_000,{bold:true});});
    assert.equal(long.text.length,20_000);assert.ok(long.text.endsWith('…'));assert.equal(long.runs.length,1);
    const odd=read((box,words)=>{words.insert(0,'odd');box.set('fontSize','large');box.set('ink','__proto__');});
    assert.deepEqual(odd.runs.map(r=>[r.size,r.ink]),[[16,1]]);
    assert.deepEqual(pageSize({pageSize:'constructor',orientation:'landscape'}),[842,595]);
});
