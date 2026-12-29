import { create, drawButton } from '/content/assistant.js';
import { greetings } from './greetings.js';
const $ = id => document.getElementById(id), wait = ms => new Promise(r => setTimeout(r, ms));
const panel = $('panel'), words = $('words'), box = panel.querySelector('textarea');
drawButton(document.querySelector('[data-face-mark]'));
const guide = window.guide = create(panel, $('face')); const waiting = []; let busy = false, said = 0, thinking = false, run = 0;
const icon = d => `<svg viewBox="0 0 24 24" fill="currentColor"><path d="${d}"/></svg>`;
const board = icon('M3 3h7v18H3zm11 0h7v11h-7z'), comment = icon('M21.99 4c0-1.1-.89-2-1.99-2H4a2 2 0 0 0-2 2v12c0 1.1.9 2 2 2h14l4 4zM18 14H6v-2h12zm0-3H6V9h12zm0-3H6V6h12z');
const add = (kind, html) => { const e = document.createElement('div'); e.className = kind; e.innerHTML = html; words.append(e); return e; };
const looks = { Send: 'M4 12l1.41 1.41L11 7.83V20h2V7.83l5.58 5.59L20 12l-8-8z', Stop: 'M6 6h12v12H6z', 'Add to what you asked': 'M17.17 11l-1.59 1.59L17 14l4-4-4-4-1.41 1.41L17.17 9H9c-1.1 0-2 .9-2 2v9h2v-9z' };
function buttons() {
    const text = box.value.trim(), look = !busy ? 'Send' : text ? 'Add to what you asked' : 'Stop';
    $('send').title = look; $('send').disabled = !busy && !text; $('send').querySelector('path').setAttribute('d', looks[look]);
    for (const id of ['new', 'history', 'close']) $(id).disabled = busy; $('new').hidden = !said;
}
box.oninput = buttons;
async function say(text, into, mine) {
    guide.mood('talking'); let n = 0, open = false;
    for (const c of text) {
        if (mine !== run) return false;
        into.textContent += c; const pause = '.!?'.includes(c) ? 320 : ',;:'.includes(c) ? 150 : 22;
        if (++n % 3 === 0 && /\p{L}/u.test(c)) open = !open; if (pause > 100) open = false;
        guide.mouth(open); await wait(pause);
    }
    guide.mood('idle'); return true;
}
async function fresh() { said = 0; words.replaceChildren(); buttons(); const mine = ++run, g = add('assistant__greeting', ''); await wait(280); await say(greetings[Math.floor(Math.random() * greetings.length)], g, mine); }
let open = false;
$('face').onclick = async () => { if (open) return; open = true; await guide.open(); if (!said) fresh(); };
$('close').onclick = async () => { ++run; open = false; await guide.close(); };
$('history').onclick = () => { ++run; guide.mood('remembering'); guide.view('history'); };
$('back').onclick = () => { guide.mood('idle'); guide.view('chat'); };
$('new').onclick = () => fresh();
$('scheme').onclick = () => document.documentElement.classList.toggle('light');
$('pace').onchange = e => guide.pace(+e.target.value);
$('think').onclick = () => { thinking = !thinking; busy = thinking; guide.mood(thinking ? 'thinking' : 'idle'); buttons(); };
$('entry').onsubmit = async e => {
    e.preventDefault(); const text = box.value.trim();
    if (busy && !text) { ++run; thinking = busy = false; guide.mood('idle'); add('assistant__note', 'Stopped.'); return buttons(); }
    if (!text) return;
    if (busy) { box.value = ''; buttons(); waiting.push(add('assistant__turn assistant__turn--mine assistant__turn--waiting', '')); waiting.at(-1).textContent = text; return guide.bottom(); }
    const mine = ++run; box.value = ''; if (!said++) words.replaceChildren(); busy = true; buttons();
    add('assistant__turn assistant__turn--mine', '').textContent = text; guide.bottom(); guide.mood('thinking');
    const turn = add('assistant__turn', ''); await wait(3200); if (mine !== run) return;
    turn.insertAdjacentHTML('beforeend', `<div class="assistant__step">${board}Read everything unfinished in Red Keep</div>`); await wait(2600); if (mine !== run) return;
    turn.insertAdjacentHTML('beforeend', `<div class="assistant__step">${comment}Read the comments on RED-SP4-1</div>`); await wait(2200); if (mine !== run) return;
    let into = turn;
    if (waiting.length) {
        // Taken in between one step and the next.
        for (const e of waiting.splice(0)) { e.classList.remove('assistant__turn--waiting'); words.append(e); }
        into = add('assistant__turn', ''); guide.mood('thinking'); await wait(1800); if (mine !== run) return;
    }
    const p = document.createElement('div'); into.append(p);
    await say('Finish the dragon model first, RED-SP4-2. Sam wrote that the boss fight can\'t be finished until it is in, and that fight is due on January 10. Nobody has the model yet, so it needs someone before it needs work.', p, mine);
    if (mine !== run) return;
    for (const e of waiting.splice(0)) e.classList.remove('assistant__turn--waiting');
    busy = false; buttons(); guide.mood('idle');
};
$('past').innerHTML = ['What should I do next?', 'Any blockers for the boss fight?', 'What does the dragon model block?', 'Who has nothing to do this sprint?', 'Summarize the save system doc', 'Which tasks have no deadline?', 'What did we decide about difficulty?'].map((t, i) => `<div class="assistant__past"><button><span>${t}</span><small>Dec ${28 - i * 2}, 2026, ${4 + i}:1${i} PM</small></button></div>`).join('');
buttons();
