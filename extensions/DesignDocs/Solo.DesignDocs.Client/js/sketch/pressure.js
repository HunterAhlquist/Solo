export const touchSupported=navigator=>Number(navigator?.maxTouchPoints)>0;
// Whether this browser has seen something that presses: no API says a Pencil is paired or a
// trackpad senses force, so the first pen stroke or hover is noted, and so is the first press
// of a Force Touch trackpad past the click itself (Safari's force events; an ordinary mouse
// there reports the click and no more). The brush shows a pressure range from then on.
// Storage that throws (a private window, blocked site data) just means the plain brushes.
export const pressureKey='solo.sketch.pressureSeen';
export function pressureSeen(storage){try{return storage?.getItem(pressureKey)==='1';}catch{return false;}}
export function notePressure(storage){try{if(storage?.getItem(pressureKey)==='1')return false;storage?.setItem(pressureKey,'1');return true;}catch{return false;}}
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
