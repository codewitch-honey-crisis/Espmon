// The web UI. Swipe left and right between columns, up and down within one:
//   the first column is every screen;
//   then one column per connected device, holding that device's own screens.
// In a device column the panel of the screen the device shows is live (it is
// drawn from what the service sends the device); the others are previews, and
// tapping one shows it on the device.
//
// Only the panel in view asks the service for values, at its screen's refresh
// interval; its neighbours are drawn once so swiping never lands on a blank.
//
// Addresses (relative to the base, e.g. /espmon/):
//   (nothing)               the first screen
//   Traffic                 the screen Traffic or, if there is no such screen, the device Traffic
//   screens/Traffic         always the screen
//   devices/Desk            always the device (on the screen it shows)
//   devices/Desk/Traffic    the device's Traffic preview
// A name in RESERVED needs its screens/ or devices/ prefix. The address follows
// the panel in view, so any of them can be bookmarked or shared.
import { ServiceClient, ServiceError, P } from './client.js';
import { ScreenRenderer } from './renderer.js';

const RESERVED = new Set(['screens', 'devices', 'lib', 'api', 'pair', 'pair.html', 'ws', 'index.html']);
const SCREEN_ASPECT = 4 / 3; // the screens column: a typical device display, held upright
const MAX_PIXELS_LONG_SIDE = 1024; // libespmon's largest layouts
const READY = new Set([P.SessionStatus.Busy, P.SessionStatus.ReadyForData, P.SessionStatus.NeedScreen]);
const EVENTS = P.ServiceEvents.EventsScreens | P.ServiceEvents.EventsDevices
  | P.ServiceEvents.EventsSessions | P.ServiceEvents.EventsSessionData;

const base = new URL(document.baseURI);
const main = document.getElementById('columns');
const dots = document.getElementById('dots');
const toast = document.getElementById('toast');
const connection = document.getElementById('connection');

let client = new ServiceClient();
let columns = [];         // see addColumn
let screenNames = [];
let active = null;        // the panel in view
let lastPlace = null;     // { column, screen } of the panel last in view, kept across rebuilds
let generation = 0;       // bumps on every rebuild and reconnect; stale work checks it and stops

// ---- small helpers -----------------------------------------------------------------

let toastTimer = 0;
function showToast(text) {
  toast.textContent = text;
  toast.hidden = false;
  clearTimeout(toastTimer);
  toastTimer = setTimeout(() => { toast.hidden = true; }, 4000);
}

const sameName = (a, b) => a.toLowerCase() === b.toLowerCase();
/** Exact match first, then ignoring case. */
const findName = (list, name, key = x => x) => list.find(x => key(x) === name) ?? list.find(x => sameName(key(x), name));
const isReady = s => s.deviceName.length > 0 && READY.has(s.status);
const isNotFound = e => e instanceof ServiceError && e.result === P.ServiceResult.ResultNotFound;

// ---- addresses -----------------------------------------------------------------------

function screenRoute(name) {
  const encoded = encodeURIComponent(name);
  return RESERVED.has(name.toLowerCase()) ? `screens/${encoded}` : encoded;
}

function deviceRoute(name) {
  // Screens win a bare name, so a device named like a screen needs its prefix
  const plain = !RESERVED.has(name.toLowerCase()) && !screenNames.some(n => sameName(n, name));
  return plain ? encodeURIComponent(name) : `devices/${encodeURIComponent(name)}`;
}

function routeFor(panel) {
  const column = panel.column;
  if (column.kind === 'screens') return screenRoute(panel.name);
  if (panel.isLive) return deviceRoute(column.deviceName);
  return `devices/${encodeURIComponent(column.deviceName)}/${encodeURIComponent(panel.name)}`;
}

/** What the address asks for: { screen } / { name } (screen or device) / { device, screen? }, or null. */
function requestedPlace() {
  let rest = location.pathname.startsWith(base.pathname) ? location.pathname.slice(base.pathname.length) : '';
  rest = rest.replace(/\/+$/, '');
  if (!rest) return null;
  const parts = rest.split('/').map(p => { try { return decodeURIComponent(p); } catch { return p; } });
  if (parts[0] === 'screens') return { screen: parts.slice(1).join('/') };
  if (parts[0] === 'devices') return { device: parts[1] ?? '', screen: parts.slice(2).join('/') || null };
  return { name: parts.join('/') };
}

/** The panel an address names, telling the user when there's no such thing. */
function resolvePlace(place) {
  if (!place) return null;
  const screensColumn = columns[0];
  const deviceColumns = columns.slice(1);
  const findDevice = name => findName(deviceColumns, name, c => c.deviceName);
  if (place.name != null) {
    const screen = findName(screensColumn.panels, place.name, p => p.name);
    if (screen) return screen;
    const device = findDevice(place.name);
    if (device) return liveOf(device) ?? device.panels[0];
    showToast(`There is no screen or connected device named "${place.name}".`);
    return null;
  }
  if (place.device != null) {
    const device = findDevice(place.device);
    if (!device) { showToast(`The device "${place.device}" isn't connected.`); return null; }
    if (place.screen) {
      const preview = findName(device.panels, place.screen, p => p.name);
      if (preview) return preview;
      showToast(`"${place.screen}" isn't one of ${device.deviceName}'s screens.`);
    }
    return liveOf(device) ?? device.panels[0];
  }
  const screen = findName(screensColumn.panels, place.screen, p => p.name);
  if (!screen) showToast(`There is no screen named "${place.screen}".`);
  return screen;
}

// ---- sizes -----------------------------------------------------------------------------

/** CSS size of a panel's screen, and the size to draw it at. */
function sizeFor(panel) {
  const box = panel.element;
  const w = box.clientWidth, h = box.clientHeight;
  const sideways = w > h;
  if (panel.column.kind === 'screens') {
    const css = sideways ? { width: w, height: h } : { width: w, height: Math.min(Math.round(w / SCREEN_ASPECT), h - 48) };
    const scale = Math.min(window.devicePixelRatio || 1, MAX_PIXELS_LONG_SIDE / Math.max(css.width, css.height));
    return { css, pixels: { width: css.width * scale, height: css.height * scale } };
  }
  // A device column draws at the device's own resolution, scaled up crisply
  const s = panel.column.session;
  const aspect = s.horizontalResolution / s.verticalResolution;
  const room = sideways ? { width: w, height: h } : { width: w, height: h - 120 }; // title and button
  let width = room.width, height = width / aspect;
  if (height > room.height) { height = room.height; width = height * aspect; }
  return { css: { width: Math.round(width), height: Math.round(height) },
           pixels: { width: s.horizontalResolution, height: s.verticalResolution } };
}

function sizePanel(panel) {
  const { css, pixels } = sizeFor(panel);
  panel.canvas.style.width = `${css.width}px`;
  panel.canvas.style.height = `${css.height}px`;
  panel.renderer?.resize(pixels.width, pixels.height);
}

// ---- building ----------------------------------------------------------------------------

function liveOf(column) {
  return column.kind === 'device' ? column.panels.find(p => p.isLive) ?? null : null;
}

function addColumn(column, names) {
  const element = document.createElement('section');
  element.className = `column ${column.kind}`;
  main.append(element);
  Object.assign(column, { element, panels: [], liveFormat: null, liveData: null });
  if (names.length === 0) {
    const note = document.createElement('p');
    note.className = 'empty';
    note.textContent = column.kind === 'screens'
      ? 'There are no screens yet. Make one in the Espmon app on your PC.'
      : `${column.deviceName} has no screens. Add some in the Espmon app on your PC.`;
    element.append(note);
  }
  names.forEach((name, index) => {
    const panelElement = document.createElement('div');
    panelElement.className = 'panel';
    const title = document.createElement('div');
    title.className = 'title';
    title.innerHTML = '<span class="where"></span><span class="name"></span><span class="position"></span>';
    title.querySelector('.where').textContent = column.kind === 'device' ? column.deviceName : '';
    title.querySelector('.name').textContent = name;
    title.querySelector('.position').textContent = names.length > 1 ? `${index + 1} / ${names.length}` : '';
    const canvas = document.createElement('canvas');
    canvas.setAttribute('role', 'img');
    canvas.setAttribute('aria-label', column.kind === 'device' ? `${name} on ${column.deviceName}` : `Screen ${name}`);
    panelElement.append(title, canvas);
    const panel = { column, name, index, element: panelElement, canvas, renderer: null, drawn: false, near: false,
                    isLive: column.kind === 'device' && index === column.session.screenIndex, action: null, busy: false };
    if (column.kind === 'device') {
      const action = document.createElement('button');
      action.className = 'action';
      action.addEventListener('click', () => showOnDevice(panel));
      canvas.addEventListener('click', () => showOnDevice(panel));
      panelElement.append(action);
      panel.action = action;
      updateAction(panel);
    }
    element.append(panelElement);
    column.panels.push(panel);
  });
  columns.push(column);
}

function build(names, sessions, deviceScreens) {
  for (const column of columns) for (const panel of column.panels) panel.renderer?.destroy();
  columns = [];
  active = null;
  main.replaceChildren();
  screenNames = names;
  addColumn({ kind: 'screens', key: 'screens' }, names);
  const ready = sessions.filter(isReady).sort((a, b) => a.deviceName.localeCompare(b.deviceName));
  for (const session of ready) {
    addColumn({ kind: 'device', key: `device:${session.deviceName}`, deviceName: session.deviceName, session },
      deviceScreens.get(session.deviceName) ?? []);
  }
  for (const column of columns) {
    for (const panel of column.panels) {
      sizePanel(panel);
      nearby.observe(panel.element);
      inView.observe(panel.element);
    }
    // A device column starts at the screen the device shows, so swiping across lands on it
    const live = liveOf(column);
    if (live) column.element.scrollTop = live.element.offsetTop;
  }
  dots.replaceChildren(...columns.map(column => {
    const dot = document.createElement('button');
    dot.className = 'dot';
    dot.setAttribute('aria-label', column.kind === 'screens' ? 'All screens' : column.deviceName);
    dot.addEventListener('click', () => column.element.scrollIntoView({ inline: 'start', block: 'nearest', behavior: 'smooth' }));
    return dot;
  }));
  dots.hidden = columns.length < 2;
}

function updateAction(panel) {
  if (!panel.action) return;
  panel.element.classList.toggle('live', panel.isLive);
  panel.action.disabled = panel.isLive || panel.busy;
  panel.action.textContent = panel.isLive ? `On ${panel.column.deviceName}`
    : panel.busy ? 'Switching…' : `Show on ${panel.column.deviceName}`;
}

function goTo(panel) {
  panel?.element.scrollIntoView({ block: 'start', inline: 'start' });
}

// ---- drawing ------------------------------------------------------------------------------

async function ensureRenderer(panel) {
  if (!panel.renderer) {
    panel.renderer = await ScreenRenderer.create(panel.canvas);
    if (panel.column.kind === 'device') panel.renderer.setMonochrome(panel.column.session.isMonochrome);
    sizePanel(panel);
  }
  return panel.renderer;
}

/** What the service would send for the panel's screen right now; numbered as the device numbers it. */
async function evaluate(panel) {
  const result = await client.evaluate(panel.name);
  if (panel.column.kind === 'device') result.format.index = panel.index;
  return result;
}

async function drawOnce(panel) {
  const gen = generation;
  try {
    const renderer = await ensureRenderer(panel);
    const column = panel.column;
    if (panel.isLive && column.liveFormat && column.liveData) {
      renderer.show({ format: column.liveFormat, data: column.liveData });
    } else {
      const result = await evaluate(panel);
      if (gen !== generation) return;
      renderer.show(result);
      // The service only sends a device's layout when it changes, so until then the
      // live panel draws the device's values with the layout evaluated here.
      if (panel.isLive && !column.liveFormat) {
        column.liveFormat = result.format;
        column.liveData = result.data;
      }
    }
    panel.drawn = true;
  } catch (e) {
    if (isNotFound(e)) scheduleRebuild();
  }
}

/** Keeps the panel in view up to date. A live panel needs nothing: the device's own updates draw it. */
async function run(panel) {
  const gen = generation;
  try {
    await ensureRenderer(panel);
    if (panel.interval == null) {
      try {
        const json = JSON.parse((await client.screen(panel.name)).json);
        panel.interval = [100, 200, 1000].includes(json.interval) ? json.interval : 1000;
      } catch { panel.interval = 1000; }
    }
    while (active === panel && gen === generation && !panel.isLive) {
      const started = performance.now();
      panel.renderer.show(await evaluate(panel));
      panel.drawn = true;
      const wait = panel.interval - (performance.now() - started);
      if (wait > 0) await new Promise(r => setTimeout(r, wait));
    }
  } catch (e) {
    if (isNotFound(e)) scheduleRebuild();
  }
}

function activate(panel) {
  if (active === panel) return;
  active = panel;
  lastPlace = { column: panel.column.key, screen: panel.name };
  history.replaceState(null, '', routeFor(panel));
  document.title = panel.column.kind === 'device' ? `${panel.column.deviceName} · ${panel.name} · Espmon` : `${panel.name} · Espmon`;
  const index = columns.indexOf(panel.column);
  [...dots.children].forEach((dot, i) => dot.classList.toggle('current', i === index));
  run(panel);
}

const panelOf = element => {
  for (const column of columns) for (const panel of column.panels) if (panel.element === element) return panel;
  return null;
};

// Draw panels as they come close, so swiping never shows a blank screen
const nearby = new IntersectionObserver(entries => {
  for (const e of entries) {
    const panel = panelOf(e.target);
    if (!panel) continue;
    panel.near = e.isIntersecting;
    if (panel.near && !panel.drawn) drawOnce(panel);
  }
}, { rootMargin: '100%' });

// The panel that fills most of the display is the one being looked at
const inView = new IntersectionObserver(entries => {
  for (const e of entries) {
    if (e.intersectionRatio >= 0.6) {
      const panel = panelOf(e.target);
      if (panel) activate(panel);
    }
  }
}, { threshold: [0.6] });

// ---- devices ------------------------------------------------------------------------------

async function showOnDevice(panel) {
  if (panel.isLive || panel.busy) return;
  panel.busy = true;
  updateAction(panel);
  try {
    const session = await client.setScreen(panel.column.session.serialNumber, panel.index);
    setLive(panel.column, session.screenIndex);
  } catch (e) {
    showToast(e instanceof ServiceError ? e.message : `Couldn't switch ${panel.column.deviceName}.`);
  } finally {
    panel.busy = false;
    updateAction(panel);
  }
}

/** The device now shows its screen number `index`. */
function setLive(column, index) {
  if (column.session.screenIndex === index && liveOf(column)?.index === index) return;
  const previous = liveOf(column);
  column.session.screenIndex = index;
  column.liveFormat = null; // the device is sent the new layout next
  column.liveData = null;
  for (const panel of column.panels) {
    panel.isLive = panel.index === index;
    updateAction(panel);
  }
  const live = liveOf(column);
  if (live?.near) drawOnce(live);
  if (active === previous && live && previous !== live) {
    goTo(live); // someone pressed the device's button while we watched it: follow
  } else if (active === previous && previous) {
    run(previous); // it became a preview while in view: keep it updating
  }
  if (active && active.column === column) history.replaceState(null, '', routeFor(active));
}

function columnForSerial(serial) {
  return columns.find(c => c.kind === 'device' && c.session.serialNumber === serial) ?? null;
}

function onSessionChanged(info) {
  const column = columnForSerial(info.serialNumber);
  if (!column) {
    if (isReady(info)) scheduleRebuild(); // a device came online
    return;
  }
  const s = column.session;
  if (!isReady(info) || info.deviceName !== s.deviceName || info.horizontalResolution !== s.horizontalResolution
      || info.verticalResolution !== s.verticalResolution || info.isMonochrome !== s.isMonochrome) {
    scheduleRebuild();
    return;
  }
  setLive(column, info.screenIndex);
}

function onSessionScreen(e) {
  const column = columnForSerial(e.serialNumber);
  if (!column) return;
  column.liveFormat = e.format;
}

function onSessionData(e) {
  const column = columnForSerial(e.serialNumber);
  if (!column || !column.liveFormat) return;
  column.liveData = e.data;
  if (e.screenIndex !== column.session.screenIndex) setLive(column, e.screenIndex);
  const live = liveOf(column);
  if (live?.renderer && live.near) {
    live.renderer.show({ format: column.liveFormat, data: e.data });
    live.drawn = true;
  }
}

// ---- loading ------------------------------------------------------------------------------

async function load() {
  const [names, sessions] = await Promise.all([client.screenNames(), client.sessions()]);
  const deviceScreens = new Map();
  await Promise.all(sessions.filter(isReady).map(async s => {
    try {
      const json = JSON.parse((await client.device(s.deviceName)).json);
      deviceScreens.set(s.deviceName, Array.isArray(json.screens) ? json.screens.filter(n => typeof n === 'string') : []);
    } catch { deviceScreens.set(s.deviceName, []); }
  }));
  generation++;
  build(names, sessions, deviceScreens);
}

/** Puts the view back where it was, as near as the new layout allows. */
function restore(place) {
  if (!place) return false;
  const column = columns.find(c => c.key === place.column);
  if (!column) return false;
  goTo(column.panels.find(p => p.name === place.screen) ?? liveOf(column) ?? column.panels[0] ?? null);
  if (!column.panels.length) column.element.scrollIntoView({ inline: 'start', block: 'nearest' });
  return true;
}

let rebuildTimer = 0;
function scheduleRebuild() {
  clearTimeout(rebuildTimer);
  rebuildTimer = setTimeout(async () => {
    const place = lastPlace;
    try { await load(); } catch { return; } // a lost connection is handled by retry()
    if (!restore(place)) goTo(columns[0].panels[0]);
  }, 150);
}

async function start() {
  connection.hidden = false;
  try {
    const wsUrl = new URL('ws', base);
    wsUrl.protocol = 'ws:';
    await client.connect(wsUrl.href);
  } catch {
    return retry();
  }
  connection.hidden = true;
  client.onclose = () => { generation++; active = null; retry(); };
  client.on(P.ServiceCommand.EventScreenChanged, P.screenChangedEventRead, scheduleRebuild);
  client.on(P.ServiceCommand.EventScreenRemoved, P.nameKeyRead, scheduleRebuild);
  client.on(P.ServiceCommand.EventDeviceChanged, P.deviceChangedEventRead, scheduleRebuild);
  client.on(P.ServiceCommand.EventDeviceRemoved, P.nameKeyRead, scheduleRebuild);
  client.on(P.ServiceCommand.EventSessionRemoved, P.sessionKeyRead, scheduleRebuild);
  client.on(P.ServiceCommand.EventSessionChanged, P.sessionInfoRead, onSessionChanged);
  client.on(P.ServiceCommand.EventSessionScreen, P.sessionScreenEventRead, onSessionScreen);
  client.on(P.ServiceCommand.EventSessionData, P.sessionDataEventRead, onSessionData);
  await client.subscribe(EVENTS);

  const wanted = lastPlace ? null : requestedPlace(); // after a reconnect, stay where we were
  const place = lastPlace;
  await load();
  if (!restore(place)) {
    const target = resolvePlace(wanted);
    if (target) goTo(target);
    else goTo(columns[0].panels[0] ?? null);
  }
}

let retrying = false;
async function retry() {
  if (retrying) return;
  retrying = true;
  connection.textContent = 'Reconnecting…';
  connection.hidden = false;
  await new Promise(r => setTimeout(r, 2000));
  try {
    // Forgotten from the app? Then this browser has to pair again.
    const paired = await fetch('api/paired', { cache: 'no-store' });
    if (paired.status === 401) { location.href = 'pair.html'; return; }
  } catch { /* the service is down; keep trying */ }
  retrying = false;
  client = new ServiceClient(); // event handlers belong to the old connection
  start();
}

let resizeTimer = 0;
window.addEventListener('resize', () => {
  clearTimeout(resizeTimer);
  resizeTimer = setTimeout(() => {
    const keep = active;
    for (const column of columns) {
      for (const panel of column.panels) {
        sizePanel(panel);
        panel.drawn = false;
      }
    }
    goTo(keep);
    for (const column of columns) for (const panel of column.panels) if (panel.near && panel !== active) drawOnce(panel);
  }, 150);
});

start();
