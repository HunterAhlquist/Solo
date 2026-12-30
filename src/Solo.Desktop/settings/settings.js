const list = document.getElementById('instances');
const urlInput = document.getElementById('url');
const status = document.getElementById('status');
const addButton = document.getElementById('add');
const closeButton = document.getElementById('close');
const signInActions = document.getElementById('sign-in-actions');
const nativeEffectsSetting = document.getElementById('native-effects-setting');
const nativeEffectsInput = document.getElementById('native-effects');
const backgroundAlphaSetting = document.getElementById('background-alpha-setting');
const backgroundAlphaInput = document.getElementById('background-alpha');
const backgroundAlphaValue = document.getElementById('background-alpha-value');

let instances = [];
let busy = false;
// { id, name } of an instance just added, while its first sign-in is open in
// the browser. Main closes this window when that sign-in lands.
let awaiting = null;

function setStatus(text, kind) {
  status.textContent = text;
  status.className = kind ?? '';
}

function element(tag, text, className) {
  const node = document.createElement(tag);
  node.textContent = text;
  if (className) node.className = className;
  return node;
}

function render() {
  list.replaceChildren(...instances.map(instance => {
    const name = element('strong', instance.name);
    if (instance.open) {
      name.append(element('span', 'Open', 'open-mark'));
    }

    const about = element('div', '', 'about');
    about.append(name, element('small', instance.url));
    if (instance.origin) {
      const details = document.createElement('details');
      details.append(element('summary', 'Details'), element('small', 'Local origin'),
        element('code', instance.origin));
      about.append(details);
    }

    const open = element('button', instance.open ? 'Show' : 'Open');
    open.type = 'button';
    open.disabled = busy;
    open.addEventListener('click', () => window.soloSettings.open(instance.id));

    const remove = element('button', 'Remove');
    remove.type = 'button';
    remove.disabled = busy;
    remove.addEventListener('click', () => window.soloSettings.remove(instance.id));

    const row = document.createElement('li');
    row.append(about, open, remove);
    return row;
  }));

  addButton.disabled = busy || awaiting !== null;
  urlInput.disabled = busy || awaiting !== null;
  signInActions.hidden = awaiting === null;
  // With no instance window open, this window is the last one: closing it
  // ends the app, and the button should say so.
  closeButton.textContent = instances.some(instance => instance.open) ? 'Close' : 'Quit';
}

async function add() {
  if (busy || awaiting) return;

  busy = true;
  render();
  setStatus('Testing the connection…');
  const result = await window.soloSettings.add(urlInput.value);
  busy = false;

  if (!result.ok) {
    setStatus(result.error, 'error');
    render();
    urlInput.focus();
    return;
  }

  urlInput.value = '';
  if (result.signIn) {
    awaiting = { id: result.id, name: result.name };
    setStatus(`Connected to ${result.name}.\nFinish signing in in your browser — it opens here once you have.`, 'ok');
  } else {
    // Nothing to sign in to yet from here; main is opening its window.
    setStatus(`Connected to ${result.name}. Opening…`, 'ok');
  }
  render();
}

addButton.addEventListener('click', add);
urlInput.addEventListener('keydown', e => {
  if (e.key === 'Enter') add();
});

document.getElementById('sign-in').addEventListener('click', () => {
  if (!awaiting) return;
  setStatus(`Finish signing in to ${awaiting.name} in your browser — it opens here once you have.`, 'ok');
  window.soloSettings.signIn(awaiting.id);
});
document.getElementById('open-new').addEventListener('click', () => {
  if (awaiting) window.soloSettings.openNew(awaiting.id);
});

// The opacity only means something over the native effect, so it follows
// that checkbox — which itself only takes effect after a restart.
function syncBackgroundAlpha() {
  backgroundAlphaInput.disabled = !nativeEffectsInput.checked;
  backgroundAlphaValue.textContent = `${backgroundAlphaInput.value}%`;
}

nativeEffectsInput.addEventListener('change', () => {
  syncBackgroundAlpha();
  window.soloSettings.setNativeEffects(nativeEffectsInput.checked);
});
// Previewed on the instance windows while it is dragged, saved once it is
// let go: this window has no Save button to wait for.
backgroundAlphaInput.addEventListener('input', () => {
  syncBackgroundAlpha();
  window.soloSettings.previewBackgroundAlpha(backgroundAlphaInput.value / 100);
});
backgroundAlphaInput.addEventListener('change', () =>
  window.soloSettings.setBackgroundAlpha(backgroundAlphaInput.value / 100));

closeButton.addEventListener('click', () => window.soloSettings.close());
document.addEventListener('keydown', e => {
  if (e.key === 'Escape') window.soloSettings.close();
});

window.soloSettings.onInstancesChanged(current => {
  instances = current;
  if (awaiting && !instances.some(instance => instance.id === awaiting.id)) {
    // Removed while its sign-in was still open.
    awaiting = null;
    setStatus('');
  }
  render();
});

window.soloSettings.onSignInFailed(({ id, message }) => {
  if (awaiting?.id === id) {
    setStatus(message, 'error');
  }
});

window.soloSettings.get().then(({ appName, instances: current, nativeEffects, backgroundAlpha, platform, firstRun }) => {
  document.title = `${appName || 'Solo'} — Settings`;
  instances = current;
  nativeEffectsInput.checked = nativeEffects;
  nativeEffectsSetting.hidden = platform !== 'darwin';
  backgroundAlphaInput.value = Math.round(backgroundAlpha * 100);
  backgroundAlphaSetting.hidden = platform !== 'darwin';
  syncBackgroundAlpha();
  if (firstRun) {
    setStatus('Welcome. Add your Solo instance to get started.');
  }
  render();
  urlInput.focus();
});
