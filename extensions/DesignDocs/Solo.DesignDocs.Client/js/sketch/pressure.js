export const touchSupported=navigator=>Number(navigator?.maxTouchPoints)>0;
// Whether this browser has seen a pen: no API says a Pencil is paired, so the first pen
// stroke or hover is noted, and the brush shows a pressure range from then on. Storage that
// throws (a private window, blocked site data) just means the plain brushes.
export const pencilKey='solo.sketch.pencilSeen';
export function pencilSeen(storage){try{return storage?.getItem(pencilKey)==='1';}catch{return false;}}
export function notePencil(storage){try{if(storage?.getItem(pencilKey)==='1')return false;storage?.setItem(pencilKey,'1');return true;}catch{return false;}}
export function trackpadPressure(event,constants){
    const force=event.webkitForce,minimum=constants.WEBKIT_FORCE_AT_MOUSE_DOWN,maximum=constants.WEBKIT_FORCE_AT_FORCE_MOUSE_DOWN;
    if(!Number.isFinite(force)||!Number.isFinite(minimum)||!Number.isFinite(maximum)||maximum<=minimum)return null;
    return Math.max(0,Math.min(1,(force-minimum)/(maximum-minimum)));
}
export function applyTrackpadPressure(stroke,event,constants){
    const pressure=trackpadPressure(event,constants);
    if(!stroke||!['mouse','trackpad'].includes(stroke.pointerType)||pressure===null)return null;
    // Ordinary Safari mice also report the click threshold; that is not pressure hardware.
    if(stroke.pointerType==='mouse'&&pressure===0)return null;
    stroke.pointerType='trackpad';return pressure;
}
