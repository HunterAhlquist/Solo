import { artPreview } from './art.js';
// What a browser may be able to show, by what it says the file is, or by its name where it says nothing.
export const isPicture=file=>/^image\/(?!svg)/i.test(file.type??'')||/\.(png|jpe?g|webp|gif|bmp|avif|hei[cf]|tiff?)$/i.test(file.name??'');
// An embed on a line of its own, given the characters on either side of where it goes.
export const ownLine=(embed,before,after)=>(before&&before!=='\n'?'\n':'')+embed+(after==='\n'?'':'\n');

// Files dropped on a note, pasted into it or picked for it. The note's own code asks what each is to
// be (NoteFilesDialog.razor); only what the person agreed to is sent, and nothing before.
export class NoteFiles {
    constructor(bridge,{images,art,preview=artPreview}) {
        Object.assign(this,{bridge,images,art,preview});this.items=new Map();this.next=0;this.disposed=false;
    }
    choose(insert) {this.art.pick('',files=>this.take(files,insert),undefined,true);}
    // `insert` puts an embed where the files are to go, however long that takes.
    async take(files,insert,folders=new Set()) {
        if(this.disposed||!files.length)return;
        const items=files.map(file=>({key:++this.next,file,folder:folders.has(file)}));for(const item of items)this.items.set(item.key,item);
        try{
            const chosen=await this.bridge.invokeMethodAsync('AddFiles',items.map(({key,file,folder})=>({key,name:file.name||'image',size:file.size,image:isPicture(file),folder})));
            if(!chosen||this.disposed)return;
            const pictures=[];
            for(const {key,use,replacing} of chosen){
                const {file,picture}=this.items.get(key),read=await picture??null;
                if(use==='image'){if(read)pictures.push([read,file.name]);}
                else this.art.add(file,{replacing,insert,preview:read});
            }
            for(const [picture,name] of pictures)await this.images.add(picture,name,insert);
        }catch(error){if(!this.disposed)this.bridge.invokeMethodAsync('Status',error.message);}
        finally{for(const item of items)this.forget(item);}
    }
    // Where the dialog finds the picture read from a file; null when none could be.
    async picture(key) {
        const item=this.items.get(key);if(!item)return null;
        const picture=await (item.picture??=this.preview(item.file));
        if(!picture||!this.items.has(key))return null;
        return item.url??=URL.createObjectURL(picture);
    }
    forget(item) {this.items.delete(item.key);if(item.url)URL.revokeObjectURL(item.url);}
    dispose() {this.disposed=true;for(const item of [...this.items.values()])this.forget(item);}
}
