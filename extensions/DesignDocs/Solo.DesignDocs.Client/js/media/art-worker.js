import { artPicture } from './art-formats.js';
self.onmessage=async({data})=>{
    let found=null;
    // A file that can't be read is the same to the person as one with no picture in it: they are asked for a PNG.
    try{found=await artPicture(data);}catch(e){console.info('No preview could be read from this file.',e);}
    self.postMessage(found,found?.pixels?[found.pixels.buffer]:[]);
};
