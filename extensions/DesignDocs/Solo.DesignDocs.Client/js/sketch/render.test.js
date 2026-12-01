import test from 'node:test';import assert from 'node:assert/strict';
import {pressureWidth,jitter,rasterize,connectedRegion,splitMove,pageSize,shape,markCentre,footprint} from './render.js';
const stroke={id:'a',tool:'pen',ink:'theme',level:0,pointerType:'mouse',seed:27,points:[[5,20,1],[55,20,1]]};
test('pressure rises from the selected minimum and mouse ignores it',()=>{assert.equal(pressureWidth(0,0,'pen'),1);assert.equal(pressureWidth(0,1,'pen'),8);assert.equal(pressureWidth(3,0,'pen'),5);assert.equal(pressureWidth(3,1,'mouse'),5);});
test('seeded raster frames repeat deterministically and jitter stays within one pixel',()=>{assert.deepEqual(rasterize([stroke],64,40),rasterize([stroke],64,40));for(let i=0;i<100;i++)assert.ok(jitter(27,i,2).every(n=>Math.abs(n)<=1));});
test('erasers cut visible ink and moving one cut component preserves the other',()=>{
    const thick={...stroke,level:2};const eraser={...stroke,id:'eraser',tool:'eraser',level:4,points:[[30,0,1],[30,39,1]]};
    const original=rasterize([thick,eraser],64,40),region=connectedRegion(original,64,40,10,20);assert.ok(region);assert.equal(original.pixels[20*64+30],0);
    const moved=splitMove([thick,eraser],region,64,40,0,10);assert.ok(moved.length>2);const raster=rasterize(moved,64,40);assert.ok(raster.pixels[20*64+50]);assert.ok(raster.pixels[30*64+10]);
});
test('paper dimensions and constrained shapes use paint pixels',()=>{assert.deepEqual(pageSize({pageSize:'A4',orientation:'portrait'}),[595,842]);assert.deepEqual(pageSize({pageSize:'A5',orientation:'landscape'}),[595,420]);const rect=shape('rectangle',[0,0],[20,10],true);assert.deepEqual(rect[2],[20,20,1]);});
test('malformed and extreme stroke samples have a bounded rendering cost',()=>{
    assert.doesNotThrow(()=>rasterize([{...stroke,points:[[NaN,0,1],[Infinity,0,1]]}],32,32));
    const output=rasterize([{...stroke,points:[[-1e12,0,1],[1e12,0,1]]}],32,32);assert.equal(output.pixels.length,1024);
});
test('the thinnest wiggled diagonal remains one selectable component',()=>{
    const line={...stroke,points:[[2,2,1],[50,35,1]]},raster=rasterize([line],64,40),first=raster.pixels.findIndex(p=>p>0);
    const region=connectedRegion(raster,64,40,first%64,Math.floor(first/64));assert.equal(region.mask.reduce((a,b)=>a+b,0),raster.pixels.reduce((a,b)=>a+(b>0),0));
});
test('moving a thin cut piece leaves no original jitter fragments behind',()=>{
    const eraser={...stroke,id:'eraser',tool:'eraser',level:4,points:[[30,0,1],[30,39,1]]},original=rasterize([stroke,eraser],64,40,0);
    const region=connectedRegion(original,64,40,10,20),moved=rasterize(splitMove([stroke,eraser],region,64,40,0,10),64,40,0);
    for(let i=0;i<region.mask.length;i++)if(region.mask[i])assert.equal(moved.pixels[i],0,`original pixel ${i} remained`);
});
test('a long continuous stroke renders to its last sample',()=>{
    // 200 passes back and forth is ~76,000 px of line, past the cap that used to cut strokes off.
    const points=[];for(let pass=0;pass<200;pass++)points.push([pass%2?400:20,20,.5]);points.push([300,500,.5]);
    const raster=rasterize([{...stroke,pointerType:'pen',points}],420,595);
    assert.ok(raster.pixels[500*420+300]||raster.pixels[499*420+300]||raster.pixels[501*420+300],'the end of a long stroke must be drawn');
});

// The pen's cursor is drawn about this point, as wide as the stamp. One sample is stamped
// twice, each nudged by the line's wobble, so the ink is the mark and that.
test('the brush cursor sits on the mark a stamp leaves',()=>{
    const seed=7,a=jitter(seed,0,0),b=jitter(seed,1,0),w=640,h=420;
    for(let size=1;size<=8;size++)for(const at of [[100.2,80.7],[51.5,60.49],[300,200]]){
        const {pixels}=rasterize([{id:'a',tool:'pen',ink:'theme',level:0,seed,pointerType:'pen',points:[[...at,(size-1)/7]]}],w,h);
        let left=w,right=-1,top=h,bottom=-1;pixels.forEach((ink,i)=>{if(!ink)return;const x=i%w,y=Math.floor(i/w);left=Math.min(left,x);right=Math.max(right,x);top=Math.min(top,y);bottom=Math.max(bottom,y);});
        const [cx,cy]=markCentre(at,size),half=size/2;
        assert.deepEqual([left,right+1,top,bottom+1],[cx-half+Math.min(a[0],b[0]),cx+half+Math.max(a[0],b[0]),cy-half+Math.min(a[1],b[1]),cy+half+Math.max(a[1],b[1])],`size ${size} at ${at}`);
    }
});
// A stroke may say how wide a full press goes. Those that don't reach 8, as every stroke did
// before; what one says is held between its own width and 24, and a mouse ignores it.
test('a stroke\'s peak sets how wide a full press goes',()=>{
    assert.equal(pressureWidth(1,1,'pen'),8);assert.equal(pressureWidth(1,1,'pen',16),16);assert.equal(pressureWidth(1,.5,'pen',16),9);
    assert.equal(pressureWidth(3,1,'pen',2),5);assert.equal(pressureWidth(0,1,'pen',99),24);assert.equal(pressureWidth(0,1,'trackpad',12),12);
    assert.equal(pressureWidth(2,1,'mouse',24),3);assert.equal(pressureWidth(1,1,'pen','wide'),8);
    const wide={id:'w',tool:'pen',ink:'theme',level:0,peak:24,seed:3,pointerType:'pen',points:[[30,30,1]]};
    const {left,right}=footprint([wide]),pixels=rasterize([wide],64,64).pixels;let lo=64,hi=-1;pixels.forEach((ink,i)=>{if(ink){lo=Math.min(lo,i%64);hi=Math.max(hi,i%64);}});
    assert.ok(left<=lo&&right>hi,`footprint ${left}..${right} holds ink ${lo}..${hi}`);
});
