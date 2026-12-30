// A sketch as numbers, for the server to draw. It runs in Jint and not in a browser: reading a
// sketch is what yjs and objects.js do, and there must be no second version of either. Drawing
// the strokes is render.js's part, which Jint is too slow for; Drawing/SketchPainter.cs does the
// same arithmetic, and server/sketch.test.js holds the two together.
import * as Y from 'yjs';
import { sketchStrokes } from '../sketch/objects.js';
import { inks, pageSize, strokePeak, widths } from '../sketch/render.js';
import { textLayout } from '../sketch/font.js';

// More letters than fit on the largest page in the smallest size, so nothing anyone wrote to be read is
// cut. A box can hold millions, and each has to be measured and drawn.
const mostLetters=20_000;
const finite=value=>Number.isFinite(value)?value:null;

// `measure(text,size,bold)` is the server's font. `sketch` is the row's own page, which the
// document's overrides, as it does in the previews.
export function readSketch(updates,sketch,measure){
    const doc=new Y.Doc();for(const update of updates)Y.applyUpdate(doc,update);
    const meta={...JSON.parse(sketch),...doc.getMap('meta').toJSON()},[width,height]=pageSize(meta);
    const strokes=sketchStrokes(doc).map(stroke=>({
        ink:stroke.tool==='eraser'?0:inks[stroke.ink]??1,
        width:widths[Math.max(0,Math.min(4,stroke.level))]??0,peak:strokePeak(stroke.peak),mouse:stroke.pointerType==='mouse',seed:stroke.seed|0,
        // Three to a point. One that render.js would pass over is three nulls.
        points:(Array.isArray(stroke.points)?stroke.points:[]).flatMap(p=>Array.isArray(p)&&p.length>1&&p.every(Number.isFinite)?[p[0],p[1],finite(p[2])]:[null,null,null]),
    }));
    const context={font:'',measureText(text){return {width:measure(text,Number.parseFloat(this.font.match(/[\d.]+(?=px)/)?.[0]??'16'),/\b700 /.test(this.font))};}};
    let room=mostLetters;
    const fit=value=>{const text=String(value??''),kept=text.length<=room?text:room?[...text.slice(0,room)].slice(0,-1).join('')+'…':'';room=Math.max(0,room-text.length);return kept;};
    const texts=[...doc.getMap('texts').values()].map(value=>{
        const runs=value.get('text')?.toDelta?.()??null,box={...value.toJSON(),runs:runs?.map(run=>({...run,insert:fit(run.insert)}))??null};
        if(!runs)box.text=fit(box.text);
        const layout=textLayout(context,box,'');
        return {text:layout.text,runs:!Number.isFinite(box.x)||!Number.isFinite(box.y)?[]:layout.lines.flatMap(line=>line.runs.map(run=>({
            text:run.text,x:box.x+run.x,y:box.y+line.top+run.top,width:run.width,size:run.size,bold:Boolean(run.bold),underline:Boolean(run.underline),ink:inks[run.ink]??inks[box.ink]??1})))};
    });
    return JSON.stringify({width,height,pattern:String(meta.pattern??''),strokes,texts});
}
