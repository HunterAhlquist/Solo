import { initializeCanvas,readPsd } from 'ag-psd';
import { inflateSync } from 'fflate';

// Finds the picture an art app keeps inside its own file, without loading the rest of it: these
// files run to hundreds of megabytes, and on an iPad this runs beside everything else in the tab.
// Resolves to { image } with a PNG, to { pixels, width, height }, or to null when there is none.
export const PREVIEW_EDGE=2560;
// What a decoded picture may take. 100 million pixels at 8 bits fit; past that an iPad's tab may not survive it.
const MEMORY=640*1024*1024;
// It asks a canvas for its pixel buffers, and a worker on older Safari has none.
initializeCanvas(null,(width,height)=>({width,height,data:new Uint8ClampedArray(width*height*4)}));
const PNG=[137,80,78,71,13,10,26,10];
const bytes=async(file,from,to)=>new Uint8Array(await file.slice(from,to).arrayBuffer());
const view=data=>new DataView(data.buffer,data.byteOffset,data.byteLength);
const starts=(data,magic,at=0)=>magic.every((value,i)=>data[at+i]===value);

// Which of these a file is, by its first bytes: names lie, and "Save a copy" keeps an old one.
export async function artKind(file){
    const head=await bytes(file,0,8);
    if(starts(head,[0x38,0x42,0x50,0x53]))return 'psd';
    if(starts(head,[0x50,0x4b,3,4]))return 'archive';
    if(starts(head,[0,0xff,0x4b,0x41]))return 'affinity';
    return null;
}
export async function artPicture(file){
    switch(await artKind(file)){
        case 'psd':return psdPicture(file);
        case 'archive':return archivePicture(file);
        case 'affinity':return affinityPicture(file);
        default:return null;
    }
}

// The flattened image at the end of a PSD. The layers before it are most of the file and are left out:
// the reader gets the same document with an empty layer section, and never knows.
async function psdPicture(file){
    const header=await bytes(file,0,26),large=view(header).getUint16(4)===2,wide=large?8:4;
    const length=async(at,size)=>{const v=view(await bytes(file,at,at+size));return size===8?v.getUint32(0)*0x100000000+v.getUint32(4):v.getUint32(0);};
    const resources=26+4+await length(26,4),layers=resources+4+await length(resources,4);
    const section=await length(layers,wide),merged=layers+wide+section;
    if(merged>=file.size)return null;
    // A negative layer count says that the flattened image has transparency. An empty section can't,
    // so the marker other documents use for the same thing stands in for it.
    const transparent=section>wide+2&&view(await bytes(file,layers+wide*2,layers+wide*2+2)).getInt16(0)<0;
    const marker=transparent?[...'8BIMMtrn'].map(c=>c.charCodeAt(0)).concat(0,0,0,0):[];
    const empty=new Uint8Array(wide*2+4+marker.length);view(empty).setUint32(wide-4,empty.length-wide);empty.set(marker,wide*2+4);
    const psd=readPsd(await new Blob([file.slice(0,layers),empty,file.slice(merged)]).arrayBuffer(),
        {useImageData:true,skipLayerImageData:true,skipThumbnail:true,imageResourcesWhitelist:['versionInfo'],totalMemoryLimit:MEMORY});
    // Photoshop can save without a flattened image, and then writes a blank one that it says isn't real.
    if(psd.imageResources?.versionInfo?.hasRealMergedData===false||!psd.imageData)return null;
    return shrink(psd.imageData);
}

// Krita and OpenRaster keep the whole picture; Procreate a smaller one.
const PICTURES=['mergedimage.png','QuickLook/Thumbnail.png','preview.png','Thumbnails/thumbnail.png'];
async function archivePicture(file){
    const from=Math.max(0,file.size-65557),tail=await bytes(file,from,file.size),t=view(tail);
    let end=tail.length-22;while(end>=0&&t.getUint32(end,true)!==0x06054b50)end--;
    if(end<0)return null;
    const size=t.getUint32(end+12,true),start=t.getUint32(end+16,true);
    if(start+size>file.size)return null;
    const directory=await bytes(file,start,start+size),d=view(directory),found=new Map(),text=new TextDecoder();
    for(let at=0;at+46<=directory.length&&d.getUint32(at,true)===0x02014b50;){
        const name=d.getUint16(at+28,true);
        found.set(text.decode(directory.subarray(at+46,at+46+name)),{method:d.getUint16(at+10,true),packed:d.getUint32(at+20,true),size:d.getUint32(at+24,true),at:d.getUint32(at+42,true)});
        at+=46+name+d.getUint16(at+30,true)+d.getUint16(at+32,true);
    }
    const entry=PICTURES.map(name=>found.get(name)).find(Boolean);
    if(!entry||entry.size>MEMORY/4)return null;
    // The entry's own header repeats the name, and its extra field can differ in length from the directory's.
    const local=view(await bytes(file,entry.at,entry.at+30)),data=entry.at+30+local.getUint16(26,true)+local.getUint16(28,true);
    if(entry.method===0)return picture(file.slice(data,data+entry.packed));
    if(entry.method!==8)return null;
    return picture(new Blob([inflateSync(await bytes(file,data,data+entry.packed),{out:new Uint8Array(entry.size)})]));
}

// Affinity's format is not published, but the last thing in its files is a PNG of the document.
async function affinityPicture(file){
    const block=4*1024*1024;
    for(let to=file.size;to>0&&file.size-to<32*1024*1024;to-=block){
        const from=Math.max(0,to-block),data=await bytes(file,from,Math.min(file.size,to+PNG.length-1));
        for(let at=data.length-PNG.length;at>=0;at--)if(starts(data,PNG,at)){
            const png = await bytes(file, from + at, file.size);
            const p = view(png);
            let chunk = PNG.length;
            while (chunk + 12 <= png.length) {
                const next = chunk + 12 + p.getUint32(chunk);
                if (p.getUint32(chunk + 4) === 0x49454e44) return picture(new Blob([png.subarray(0, next)]));
                chunk = next;
            }
            return null;
        }
    }
    return null;
}
async function picture(blob){return starts(await bytes(blob,0,8),PNG)?{image:blob.slice(0,blob.size,'image/png')}:null;}

// Averages the pixels behind each one kept. A canvas could do it, but iOS draws nothing on one larger than
// 16.7 million pixels, which is an ordinary size for art. 32-bit documents hold linear light.
export function shrink({data,width,height},edge=PREVIEW_EDGE){
    const scale=Math.min(1,edge/Math.max(width,height)),w=Math.max(1,Math.round(width*scale)),h=Math.max(1,Math.round(height*scale));
    const linear=data instanceof Float32Array,full=linear?1:data instanceof Uint16Array?65535:255,pixels=new Uint8ClampedArray(w*h*4);
    for(let y=0,out=0;y<h;y++){
        const top=Math.floor(y*height/h),bottom=Math.max(top+1,Math.floor((y+1)*height/h));
        for(let x=0;x<w;x++,out+=4){
            const left=Math.floor(x*width/w),right=Math.max(left+1,Math.floor((x+1)*width/w));
            let r=0,g=0,b=0,a=0;
            for(let sy=top;sy<bottom;sy++)for(let sx=left,at=(sy*width+left)*4;sx<right;sx++,at+=4){const alpha=data[at+3];r+=data[at]*alpha;g+=data[at+1]*alpha;b+=data[at+2]*alpha;a+=alpha;}
            if(!a)continue;
            const level=value=>{const v=value/a/full;return (linear?v<=.0031308?v*12.92:1.055*v**(1/2.4)-.055:v)*255;};
            pixels[out]=level(r);pixels[out+1]=level(g);pixels[out+2]=level(b);pixels[out+3]=a/((bottom-top)*(right-left))/full*255;
        }
    }
    return {pixels,width:w,height:h};
}
