'use strict';
// SoundSocket window. Plain JavaScript, no outside libraries.

const $ = s => document.querySelector(s);
const SVG = 'http://www.w3.org/2000/svg';

function el(tag, attrs = {}, ...kids) {
  const e = document.createElement(tag);
  for (const [k, v] of Object.entries(attrs)) {
    if (v === undefined || v === null || v === false) continue;
    if (k === 'class') e.className = v;
    else if (k.startsWith('on')) e.addEventListener(k.slice(2), v);
    else if (k === 'value') e.value = v;
    else if (k === 'checked' || k === 'selected' || k === 'disabled') e[k] = !!v;
    else e.setAttribute(k, v === true ? '' : v);
  }
  for (const k of kids.flat()) if (k !== null && k !== undefined && k !== false) e.append(k.nodeType ? k : document.createTextNode(k));
  return e;
}
function svgEl(tag, attrs = {}) {
  const e = document.createElementNS(SVG, tag);
  for (const [k, v] of Object.entries(attrs)) e.setAttribute(k, v);
  return e;
}

async function api(path, method = 'GET', body) {
  const r = await fetch('/api' + path, {
    method,
    headers: { 'Content-Type': 'application/json', 'X-SoundSocket': '1' },
    body: body === undefined ? undefined : JSON.stringify(body),
  });
  if (!r.ok) throw new Error((await r.text()) || r.statusText);
  return r.json();
}

let S = null;   // settings (includes the graph)
let D = null;   // devices
let ST = null;  // engine state
let P = null;   // file paths
let sel = null; // { kind: 'node' | 'link', id }
let side = null; // { kind: 'fx' | 'link' | 'settings', id }

const NODE_W = 250;

// Canvas view: drag the background to pan, scroll to zoom. Remembered per browser.
let view = { x: 0, y: 0, z: 1 };
/** AI noise engines and their badge names. */
const AI_ENGINES = { nsnet2: 'NSNet2', ssns1: 'SSNS-1', ssns2: 'SSNS-2' };
try { const v = JSON.parse(localStorage.getItem('soundsocket.view')); if (v && isFinite(v.x) && isFinite(v.y) && isFinite(v.z)) view = v; } catch { }
const clamp = (v, a, b) => Math.min(b, Math.max(a, v));

function applyView() {
  $('#world').style.transform = `translate(${view.x}px, ${view.y}px) scale(${view.z})`;
  if (activeDrag && lastPointer) activeDrag(lastPointer);
  const c = $('#canvas');
  c.style.backgroundSize = `${22 * view.z}px ${22 * view.z}px`;
  c.style.backgroundPosition = `${view.x}px ${view.y}px`;
  $('#z-reset').textContent = Math.round(view.z * 100) + '%';
  try { localStorage.setItem('soundsocket.view', JSON.stringify(view)); } catch { }
}
/** Screen position → position on the canvas (node coordinates). */
function toWorld(cx, cy) {
  const r = $('#canvas').getBoundingClientRect();
  return { x: (cx - r.left - view.x) / view.z, y: (cy - r.top - view.y) / view.z };
}
// While something is being dragged, zooming or panning keeps it under the mouse:
// moves are measured on the board (not on the screen), and a view change re-runs the drag.
let activeDrag = null, lastPointer = null;
document.addEventListener('mousemove', e => { lastPointer = { clientX: e.clientX, clientY: e.clientY }; }, true);
/** Starts a drag: returns how far (in board units) the mouse has moved since e. */
function beginDrag(e, move) {
  const w0 = toWorld(e.clientX, e.clientY);
  activeDrag = move;
  lastPointer = { clientX: e.clientX, clientY: e.clientY };
  return ev => { const w = toWorld(ev.clientX, ev.clientY); return { x: w.x - w0.x, y: w.y - w0.y }; };
}
function endDrag() { activeDrag = null; }
function zoomAt(cx, cy, factor) {
  const r = $('#canvas').getBoundingClientRect();
  const mx = cx - r.left, my = cy - r.top;
  const z = clamp(view.z * factor, 0.25, 2.5);
  view.x = mx - (mx - view.x) * (z / view.z);
  view.y = my - (my - view.y) * (z / view.z);
  view.z = z;
  applyView();
}
function zoomCenter(factor) {
  const r = $('#canvas').getBoundingClientRect();
  zoomAt(r.left + r.width / 2, r.top + r.height / 2, factor);
}
function fitView() {
  const divs = [...document.querySelectorAll('.node')];
  if (!divs.length) { view = { x: 0, y: 0, z: 1 }; applyView(); return; }
  let x1 = Infinity, y1 = Infinity, x2 = -Infinity, y2 = -Infinity;
  for (const d of divs) {
    const n = nodeById(d.dataset.id);
    if (!n) continue;
    x1 = Math.min(x1, n.x); y1 = Math.min(y1, n.y);
    x2 = Math.max(x2, n.x + d.offsetWidth); y2 = Math.max(y2, n.y + d.offsetHeight);
  }
  const r = $('#canvas').getBoundingClientRect(), pad = 50;
  const z = clamp(Math.min((r.width - pad * 2) / (x2 - x1), (r.height - pad * 2) / (y2 - y1)), 0.25, 1);
  view = { z, x: (r.width - (x2 - x1) * z) / 2 - x1 * z, y: (r.height - (y2 - y1) * z) / 2 - y1 * z };
  applyView();
}
function setupCanvas() {
  const c = $('#canvas');
  const isBackground = t => ['canvas', 'world', 'nodes', 'wires', 'groups'].includes(t.id);
  c.addEventListener('wheel', e => {
    e.preventDefault();
    zoomAt(e.clientX, e.clientY, Math.exp(-e.deltaY * 0.0015));
  }, { passive: false });
  c.addEventListener('mousedown', e => {
    if (!paint.on || e.button !== 0 || e.target.closest('.paint-ctl, .zoom-ctl')) return;
    e.preventDefault();
    e.stopPropagation(); // don't drag, wire or select while painting
    let changed = paintAt(e.clientX, e.clientY);
    const move = ev => { if (paintAt(ev.clientX, ev.clientY)) changed = true; };
    const up = () => {
      document.removeEventListener('mousemove', move);
      document.removeEventListener('mouseup', up);
      if (changed) save();
    };
    document.addEventListener('mousemove', move);
    document.addEventListener('mouseup', up);
  }, true);
  $('#paint-toggle').onclick = () => setPaint(!paint.on);

  c.addEventListener('mousedown', e => {
    // Left-drag on empty space, or middle-drag anywhere, moves the view.
    if (!(e.button === 1 || (e.button === 0 && isBackground(e.target)))) return;
    e.preventDefault();
    const sx = e.clientX, sy = e.clientY, ox = view.x, oy = view.y;
    let moved = false;
    c.classList.add('panning');
    const move = ev => {
      if (Math.abs(ev.clientX - sx) + Math.abs(ev.clientY - sy) > 3) moved = true;
      view.x = ox + ev.clientX - sx;
      view.y = oy + ev.clientY - sy;
      applyView();
    };
    const up = () => {
      document.removeEventListener('mousemove', move);
      document.removeEventListener('mouseup', up);
      c.classList.remove('panning');
      if (!moved && e.button === 0) select(null); // a plain click on empty space clears the selection
    };
    document.addEventListener('mousemove', move);
    document.addEventListener('mouseup', up);
  });
  $('#z-in').onclick = () => zoomCenter(1.2);
  $('#z-out').onclick = () => zoomCenter(1 / 1.2);
  $('#z-reset').onclick = () => zoomCenter(1 / view.z);
  $('#z-fit').onclick = fitView;
  applyView();
}
const TYPES = {
  input:      { label: 'Mic / Input',     icon: '🎤', kind: 'src' },
  loopback:   { label: 'Speaker capture', icon: '🔊', kind: 'src' },
  app:        { label: 'App audio',       icon: '🪟', kind: 'src' },
  soundboard: { label: 'Soundboard',      icon: '🎹', kind: 'src' },
  gate:       { label: 'Noise gate',      icon: '🚪', kind: 'fx' },
  eq:         { label: 'Equalizer',       icon: '🎚', kind: 'fx' },
  compressor: { label: 'Compressor',      icon: '🗜', kind: 'fx' },
  limiter:    { label: 'Limiter',         icon: '🧱', kind: 'fx' },
  denoise:    { label: 'Noise suppression', icon: '🧹', kind: 'fx' },
  ducker:     { label: 'Ducker',          icon: '🦆', kind: 'fx' },
  echocancel: { label: 'Echo canceller',  icon: '🧽', kind: 'fx' },
  stereo:     { label: 'Stereo tools',    icon: '↔️', kind: 'fx' },
  delay:      { label: 'Delay / Echo',    icon: '🔁', kind: 'fx' },
  reverb:     { label: 'Reverb',          icon: '🏛', kind: 'fx' },
  deesser:    { label: 'De-esser',        icon: '🐍', kind: 'fx' },
  pitch:      { label: 'Voice changer',   icon: '🎭', kind: 'fx' },
  leveler:    { label: 'Auto-gain',       icon: '📏', kind: 'fx' },
  modulation: { label: 'Chorus / Flanger / Phaser', icon: '🌀', kind: 'fx' },
  distortion: { label: 'Distortion',      icon: '🔥', kind: 'fx' },
  gain:       { label: 'Gain / Mixer',    icon: '🎚', kind: 'fx' },
  switch:     { label: 'Switch',          icon: '🔀', kind: 'fx' },
  fader:      { label: 'Slider',          icon: '🎛', kind: 'fx' },
  spectrum:   { label: 'Spectrum analyzer', icon: '📊', kind: 'fx' },
  output:     { label: 'Output',          icon: '🎧', kind: 'dst' },
  recorder:   { label: 'Recorder',        icon: '⏺', kind: 'dst' },
  replay:     { label: 'Instant replay',  icon: '⏪', kind: 'dst' },
  micsend:    { label: 'Virtual mic',     icon: '🔌', kind: 'dst' },
  note:       { label: 'Note',            icon: '📝', kind: 'note' },
  group:      { label: 'Group',           icon: '▭', kind: 'group' },
  'rack-key':      { label: 'Key press',   icon: '⌨', kind: 'rack' },
  'rack-timer':    { label: 'Timer',       icon: '⏱', kind: 'rack' },
  'rack-delay':    { label: 'Delay',       icon: '⏳', kind: 'rack' },
  'rack-repeat':   { label: 'Repeat',      icon: '🔁', kind: 'rack' },
  'rack-mute':     { label: 'Mute',        icon: '🔇', kind: 'rack' },
  'rack-bypass':   { label: 'Bypass',      icon: '⏻', kind: 'rack' },
  'rack-switch':   { label: 'Switch',      icon: '🔀', kind: 'rack' },
  'rack-record':   { label: 'Record',      icon: '⏺', kind: 'rack' },
  'rack-faderup':  { label: 'Slider up',   icon: '⬆', kind: 'rack' },
  'rack-faderdown':{ label: 'Slider down', icon: '⬇', kind: 'rack' },
  'rack-setslider':{ label: 'Set slider to', icon: '🎚', kind: 'rack' },
  'rack-and':      { label: 'AND',         icon: '∧', kind: 'rack' },
  'rack-or':       { label: 'OR',          icon: '∨', kind: 'rack' },
  'rack-not':      { label: 'NOT',         icon: '¬', kind: 'rack' },
  'rack-gate':     { label: 'Gate',        icon: '⊳', kind: 'rack' },
  'rack-pedalon':  { label: 'Pedal is on?', icon: '💡', kind: 'rack' },
  'rack-compare':  { label: 'Compare',     icon: '⚖', kind: 'rack' },
  'rack-counter':  { label: 'Counter',     icon: '🔢', kind: 'rack' },
  'rack-number':   { label: 'Number',      icon: '#', kind: 'rack' },
};
/** Rack blocks: they wire to each other through typed sockets (exec, bool, num); the audio never sees them. */
/** One output socket per Rack block: its kind. Mirrors NodeTypes.RackOutput in the backend. */
const RACK_OUT = { 'rack-key': 'exec', 'rack-timer': 'exec', 'rack-gate': 'exec', 'rack-delay': 'exec', 'rack-repeat': 'exec', 'rack-and': 'bool', 'rack-or': 'bool', 'rack-not': 'bool', 'rack-pedalon': 'bool', 'rack-compare': 'bool', 'rack-counter': 'num', 'rack-number': 'num' };
/** Input sockets of each Rack block: socket name to the kind it takes. Mirrors NodeTypes.RackInputs. */
const RACK_IN = {
  'rack-mute': { in: 'exec' }, 'rack-bypass': { in: 'exec' }, 'rack-switch': { in: 'exec' }, 'rack-record': { in: 'exec' },
  'rack-faderup': { in: 'exec' }, 'rack-faderdown': { in: 'exec' }, 'rack-setslider': { in: 'exec', value: 'num' },
  'rack-gate': { in: 'exec', cond: 'bool' }, 'rack-delay': { in: 'exec' }, 'rack-repeat': { in: 'exec' }, 'rack-and': { a: 'bool', b: 'bool' }, 'rack-or': { a: 'bool', b: 'bool' },
  'rack-not': { a: 'bool' }, 'rack-compare': { a: 'num', b: 'num' }, 'rack-counter': { inc: 'exec', reset: 'exec' },
};
const RACK_KIND_WORD = { exec: 'a chain step', bool: 'true or false', num: 'a number' };
/** Pedal control sockets a Rack wire can drive, stacked on the left edge below the audio input. Mirrors NodeTypes.PedalInputs. */
const PEDAL_CONTROL = ['mute', 'bypass', 'level'];
const PEDAL_CONTROL_NAME = { mute: 'Mute', bypass: 'Bypass', level: 'Level' };
const PEDAL_BYPASS = ['gate', 'eq', 'compressor', 'limiter', 'denoise', 'ducker', 'stereo', 'delay', 'reverb', 'deesser', 'pitch', 'leveler', 'modulation', 'distortion', 'gain', 'spectrum', 'switch', 'fader', 'echocancel'];
/** Centre height of a pedal control socket: 83 px from the top, then 30 px apart. */
const pedalControlY = slot => 83 + 30 * PEDAL_CONTROL.indexOf(slot);
function pedalInputs(type) {
  if (isRack(type) || !TYPES[type]) return {};
  const d = { mute: 'bool' };
  if (PEDAL_BYPASS.includes(type)) d.bypass = 'bool';
  if (type === 'fader') d.level = 'num';
  return d;
}
/** The sockets a Rack wire can land on for a block, and where each one sits. */
const socketsOf = type => isRack(type) ? (RACK_IN[type] || {}) : pedalInputs(type);
const socketY = (type, slot) => isRack(type) ? rackSlotY(type, slot) : pedalControlY(slot);
const isRackTrigger = type => type === 'rack-key' || type === 'rack-timer';
const isRack = type => !!RACK_OUT[type] || !!RACK_IN[type];
const isRackAction = type => ['rack-mute', 'rack-bypass', 'rack-switch', 'rack-record', 'rack-faderup', 'rack-faderdown', 'rack-setslider'].includes(type);
/** The keybind action each Rack action block runs (Set slider does its own work). */
const RACK_ACTION_OF = { 'rack-mute': 'mute', 'rack-bypass': 'bypass', 'rack-switch': 'switch', 'rack-record': 'record', 'rack-faderup': 'faderup', 'rack-faderdown': 'faderdown' };
/** Where each socket sits, from the top of a block: the header is 23 px, sockets are 22 px apart. */
const rackSlotY = (type, slot) => 23 + 22 * Math.max(0, Object.keys(RACK_IN[type] || {}).indexOf(slot));
const hasOut = type => !!TYPES[type] && (TYPES[type].kind === 'src' || TYPES[type].kind === 'fx' || type === 'replay' || !!RACK_OUT[type]); // socket on the right (a replay plays its takes out of it)
const hasIn = type => !!TYPES[type] && (TYPES[type].kind === 'fx' || TYPES[type].kind === 'dst' || !!RACK_IN[type]);  // socket on the left
/** Pedals with a second input socket: the Ducker's trigger, the echo canceller's speakers. */
const hasSide = type => type === 'ducker' || type === 'echocancel';
const isDecoration = type => !!TYPES[type] && (TYPES[type].kind === 'note' || TYPES[type].kind === 'group');
const ACTIONS = {
  record:  'Start/stop recording',
  restart: 'Restart audio engine',
  mute:    'Mute/unmute a node',
  monitor: 'Monitor on/off for a node',
  bypass:  'Pedal on/bypass',
  switch:  'Switch on/off (Slider: silent/back)',
  faderup: 'Slider up a step',
  faderdown: 'Slider down a step',
  link:    'Mute/unmute a wire',
  ptt:     'Push-to-talk (hold) on a Switch',
  ptm:     'Push-to-mute (hold) on a Switch',
  clip:    'Play a soundboard sound',
  stopclips: 'Stop a soundboard',
  muteall: 'Mute all / unmute all',
  replay:  'Save instant replay',
  playreplay: 'Play instant replay (trimmed)',
  stopreplay: 'Stop instant replay playing',
};
// Hotkey actions that need something picked (a node, wire, scene or sound)
const TARGETED = ['mute', 'monitor', 'link', 'bypass', 'switch', 'faderup', 'faderdown', 'ptt', 'ptm', 'clip', 'stopclips', 'replay', 'playreplay', 'stopreplay'];
// Switch pedal modes, and the hotkey action each one uses
const SWITCH_MODES = { toggle: 'Press to switch on/off', 'hold-talk': 'Push-to-talk (hold the key to talk)', 'hold-mute': 'Push-to-mute (hold the key to go silent)', flipflop: 'Flip/flop (swaps Out 1 ↔ Out 2)' };
const SWITCH_ACTION = { toggle: 'switch', 'hold-talk': 'ptt', 'hold-mute': 'ptm', flipflop: 'switch' };
const isFlipFlop = n => !!n && n.type === 'switch' && n.fx.switch.mode === 'flipflop';
const BAND_TYPES = { highpass: 'Low cut', lowshelf: 'Low shelf', peak: 'Peak', highshelf: 'High shelf', lowpass: 'High cut', notch: 'Notch', bandpass: 'Band pass' };

const uid = () => Math.random().toString(36).slice(2, 10);
const fmtDb = v => (v > 0 ? '+' : '') + (+v).toFixed(1) + ' dB';
const fmtMs = v => (+v).toFixed(v < 10 ? 1 : 0) + ' ms';
const fmtHz = v => v >= 1000 ? (v / 1000).toFixed(1) + ' kHz' : Math.round(v) + ' Hz';
const shortHz = v => v >= 1000 ? +(v / 1000).toFixed(1) + 'k' : Math.round(v) + '';
const fmtRatio = v => (+v).toFixed(1) + ':1';
const fmtPct = v => Math.round(v * 100) + '%';
const fmtSemi = v => (v > 0 ? '+' : '') + Math.round(v) + ' st';
const fmtHzK = v => v >= 1000 ? (v / 1000).toFixed(1) + 'k' : Math.round(v) + '';
const MOD_MODES = { chorus: 'Chorus', flanger: 'Flanger', phaser: 'Phaser' };
const DIST_MODES = { overdrive: 'Overdrive (smooth)', fuzz: 'Fuzz (hard)', bitcrush: 'Bitcrusher (lo-fi)', radio: 'Radio / walkie-talkie' };
const PITCH_PRESETS = [['Normal', 0, false], ['Deep', -5, false], ['Chipmunk', 7, false], ['Robot', 0, true], ['Monster', -10, true]];
function modeSelect(n, obj, key, options, after) {
  return el('select', { class: 'small', onchange: e => { obj[key] = e.target.value; save(); syncSide(n); if (after) after(); } },
    ...Object.entries(options).map(([k, v]) => el('option', { value: k, selected: k === obj[key] }, v)));
}
const fmtPan = v => Math.abs(v) < 0.02 ? 'Center' : (v < 0 ? 'L ' : 'R ') + Math.round(Math.abs(v) * 100);
const STEREO_MODES = { stereo: 'Stereo (normal)', mono: 'Mono (mix both)', left: 'Left only (both sides)', right: 'Right only (both sides)', swap: 'Swap left/right' };

function toast(msg) {
  const t = $('#toast');
  t.textContent = msg;
  t.classList.remove('hidden');
  clearTimeout(toast.timer);
  toast.timer = setTimeout(() => t.classList.add('hidden'), 3500);
}

/**
 * A notification card in the bottom-right corner.
 * actions: [{ label, primary, onClick }]. Cards with buttons stay until you pick one or close them.
 */
function notify(title, text, actions = [], kind = '') {
  const box = $('#notices');
  const card = el('div', { class: `notice ${kind}` });
  const close = () => card.remove();
  card.append(el('div', { class: 'row' },
    el('div', { class: 'msg' }, el('b', {}, title), text || ''),
    el('button', { class: 'icon-btn', title: 'Close', onclick: close }, '✕')));
  if (actions.length)
    card.append(el('div', { class: 'actions' }, ...actions.map(a =>
      el('button', { class: `btn small ${a.primary ? 'accent' : ''}`, onclick: async () => { close(); if (a.onClick) await a.onClick(); } }, a.label))));
  box.append(card);
  if (!actions.length) setTimeout(close, 6000);
  return card;
}

async function restartPcNow() {
  try { notify('Restarting', (await api('/system/restart', 'POST')).message, [], 'warn'); }
  catch (e) { toast('Couldn\'t restart: ' + e.message); }
}
function askRestart(reason) {
  notify('Restart needed', (reason || 'Restart your PC to finish setting up.') + ' Restart now?', [
    { label: 'Later' },
    { label: 'Restart now', primary: true, onClick: restartPcNow },
  ], 'warn');
}

let saveTimer;
let savePending = false;
let knownRevision = -1;
function save() {
  prunePoints();
  historyTouch();
  clearTimeout(saveTimer);
  savePending = true;
  saveTimer = setTimeout(async () => {
    try { await putSettings(); }
    catch (e) { toast('Couldn\'t save: ' + e.message); }
    finally { savePending = false; }
  }, 200);
}

/**
 * Sends the board to SoundSocket. "base" tells it which version we last saw, so a hotkey pressed
 * meanwhile (push-to-talk, mute all…) isn't undone by this save; if that happened, reload.
 */
async function putSettings() {
  const r = await api(`/settings${knownRevision >= 0 ? `?base=${knownRevision}` : ''}`, 'PUT', S);
  knownRevision = r.revision;
  if (r.rebased) {
    S = await api('/settings');
    renderNodes();
    if (side && !document.activeElement.closest('#side')) renderSide();
  }
}

/** True while the user is typing into a text box (so shortcuts must not fire). Sliders and buttons don't count. */
function isTyping() {
  const a = document.activeElement;
  if (!a) return false;
  if (a.tagName === 'TEXTAREA' || a.isContentEditable) return true;
  if (a.tagName === 'SELECT') return true;
  if (a.tagName !== 'INPUT') return false;
  return !['range', 'checkbox', 'radio', 'button', 'color', 'file'].includes((a.type || 'text').toLowerCase());
}

function defaultFx() {
  return {
    gate: { enabled: false, thresholdDb: -45, attackMs: 2, holdMs: 120, releaseMs: 150, rangeDb: -80,
      expert: false, hysteresisDb: 4, sidechainLowCutHz: 0, sidechainHighCutHz: 0, lookaheadMs: 0 },
    eq: { enabled: false, expert: false, outputDb: 0, bands: defaultBands() },
    compressor: { enabled: false, thresholdDb: -18, ratio: 3, attackMs: 10, releaseMs: 150, makeupDb: 0,
      expert: false, kneeDb: 0, detection: 'peak', sidechainLowCutHz: 0, lookaheadMs: 0, mix: 1, autoMakeup: false },
    limiter: { ceilingDb: -1, releaseMs: 80 },
    denoise: { amount: 1, reductionDb: -20, engine: 'basic', aiReductionDb: -60 },
    ducker: { thresholdDb: -40, amountDb: -15, attackMs: 40, holdMs: 400, releaseMs: 700 },
    stereo: { mode: 'stereo', pan: 0, width: 1 },
    delay: { timeMs: 300, feedback: 0.35, mix: 0.35, delayOnly: false },
    reverb: { roomSize: 0.6, damping: 0.5, mix: 0.3, width: 1 },
    deEsser: { freqHz: 6000, thresholdDb: -30, amountDb: -10 },
    pitch: { semitones: 0, mix: 1, robot: false },
    leveler: { targetDb: -18, maxBoostDb: 12, speedMs: 800 },
    modulation: { mode: 'chorus', rateHz: 0.8, depth: 0.5, mix: 0.5, feedback: 0.3 },
    distortion: { mode: 'overdrive', driveDb: 12, toneHz: 6000, levelDb: -6, mix: 1, bits: 8, downsample: 4 },
    gain: { gainDb: 0, invertPhase: false },
    switch: { on: true, fadeMs: 15, mode: 'toggle' },
    replay: { seconds: 60 },
    echo: { maxDelayMs: 250, suppression: 0.5 },
    fader: { level: 1, lastLevel: 1, step: 0.1, glideMs: 150 },
  };
}
function defaultBands() {
  return [
    { type: 'highpass', freq: 80, gainDb: 0, q: 0.707, enabled: false },
    { type: 'lowshelf', freq: 120, gainDb: 0, q: 0.707, enabled: true },
    { type: 'peak', freq: 400, gainDb: 0, q: 1, enabled: true },
    { type: 'peak', freq: 1500, gainDb: 0, q: 1, enabled: true },
    { type: 'peak', freq: 4000, gainDb: 0, q: 1, enabled: true },
    { type: 'highshelf', freq: 9000, gainDb: 0, q: 0.707, enabled: true },
  ];
}

function deviceList(type) {
  switch (type) {
    case 'input': return D.inputs;
    case 'loopback': return D.loopbacks;
    case 'output': return D.outputs;
    case 'app': return [{ id: 'discord', name: 'Discord (finds it by itself)' }, ...D.apps.filter(a => a.id.toLowerCase() !== 'discord')];
    case 'micsend': return D.isWindows
      ? [...(D.vbCable ? [{ id: 'vbcable', name: 'VB-Cable (Discord picks "CABLE Output")' }] : []),
         ...(pluginOn() ? D.inputs.map(d => ({ ...d, name: 'Plug-in on: ' + d.name + (PLUG.installed.has(d.id) ? '  ✓' : '') })) : [])]
      : null;
    default: return null;
  }
}
const nodeById = id => S.graph.nodes.find(n => n.id === id);
const linkById = id => S.graph.links.find(l => l.id === id);

// ---------- Nodes ----------

function renderNodes() {
  const box = $('#nodes'), groups = $('#groups');
  box.innerHTML = '';
  groups.innerHTML = '';
  for (const n of S.graph.nodes) {
    if (!TYPES[n.type]) continue; // made by a newer SoundSocket: leave it alone
    (n.type === 'group' ? groups : box).append(nodeEl(n));
  }
  drawWires();
  renderTopbar();
  // Undo or a change from elsewhere replaces the board's objects: point the EQ editor at the new one.
  if (eqx) { const nn = nodeById(eqx.n.id); if (!nn || nn.type !== 'eq') closeEqEditor(); else if (nn !== eqx.n) { eqx.n = nn; nn.fx.eq.bands.forEach(bandDefaults); renderEqPanel(); drawEqx(); } }
}

/** A Rack block: a name, a one-line summary, and its socket. Edit opens its settings; ✕ removes it. */
function rackEl(n, div) {
  const t = TYPES[n.type];
  const head = el('div', { class: 'node-head' },
    el('span', { class: 'node-title' }, `${t.icon} ${n.name || t.label}`),
    el('button', { class: 'icon-btn', title: 'Remove', onclick: e => { e.stopPropagation(); removeNode(n.id); } }, '✕'));
  head.addEventListener('mousedown', e => startDrag(e, n, div)); // same drag as every pedal
  div.append(head);
  const body = el('div', { class: 'node-body' }, // same padding and footer row as the pedals
    el('div', { class: 'note' }, rackSummary(n)),
    el('div', { class: 'foot' }, el('span', { class: 'label' }),
      el('button', { class: 'toggle', onclick: e => { e.stopPropagation(); select('node', n.id); openSide('fx', n.id); } }, 'Edit')));
  div.append(body);
  // Input sockets, one per slot, stacked down the left edge (rackSlotY matches this spacing).
  Object.entries(RACK_IN[n.type] || {}).forEach(([slot, kind], i) => {
    const port = el('div', { class: `port in rk-${kind}`, title: `${slot}: ${RACK_KIND_WORD[kind]}`, 'data-slot': slot });
    port.style.top = (15 + 22 * i) + 'px';
    div.append(port);
  });
  if (RACK_OUT[n.type]) div.append(el('div', { class: `port out rk-${RACK_OUT[n.type]}`, title: `Drag to a block: ${RACK_KIND_WORD[RACK_OUT[n.type]]}`, onmousedown: e => startWire(e, n) }));
  return div;
}
function rackSummary(n) {
  if (n.type === 'rack-key') return n.rackKeys ? `Key: ${n.rackKeys}` : 'No key yet. Press Edit to set one.';
  if (n.type === 'rack-timer') return `Every ${n.rackSeconds || 10} s`;
  if (n.type === 'rack-delay') return `Waits ${n.rackSeconds ?? 1} s, then runs on`;
  if (n.type === 'rack-repeat') return `Runs on ${n.rackValue || 3} times, ${n.rackSeconds || 1} s apart`;
  if (n.type === 'rack-number') return `Number: ${n.rackValue ?? 0}`;
  if (n.type === 'rack-compare') return `A ${RACK_OPS.find(o => o[0] === (n.rackOp || 'gt'))?.[1] || '>'} B`;
  if (n.type === 'rack-counter') return 'Counts up each time it is reached';
  if (n.type === 'rack-gate') return 'Passes the chain while Cond is true';
  if (n.type === 'rack-and' || n.type === 'rack-or' || n.type === 'rack-not') return TYPES[n.type].label + ' of its inputs';
  const target = n.rackTarget ? (nodeById(n.rackTarget) || {}).name : null;
  if (n.type === 'rack-pedalon') return `On: ${target || 'pick a pedal in Edit'}`;
  if (n.type === 'rack-setslider') return `Set ${target || 'a slider'} to its number`;
  return `${ACTIONS[RACK_ACTION_OF[n.type]] || TYPES[n.type].label}${target ? ' → ' + target : ''}`;
}
/** Compare operators: the value stored on the block, and how it reads. */
const RACK_OPS = [['gt', '>'], ['lt', '<'], ['ge', '≥'], ['le', '≤'], ['eq', '='], ['ne', '≠']];

function nodeEl(n) {
  const t = TYPES[n.type] || TYPES.input;
  const err = ST && ST.engine.errors[n.id];
  const div = el('div', {
    class: `node ${t.kind} ${n.type === 'app' && n.deviceId === 'discord' ? 'discord' : ''} ${n.type === 'micsend' ? 'micsend' : ''} ${t.kind === 'fx' && n.bypass ? 'bypassed' : ''} ${sel && sel.kind === 'node' && sel.id === n.id ? 'selected' : ''} ${err ? 'error' : ''}`,
    'data-id': n.id,
  });
  div.style.left = n.x + 'px';
  div.style.top = n.y + 'px';
  if (n.color) { div.classList.add('tinted'); div.style.setProperty('--tint', n.color); }
  div.addEventListener('mousedown', () => select('node', n.id));
  if (t.kind === 'note') return noteEl(n, div);
  if (t.kind === 'group') return groupEl(n, div);
  if (isRack(n.type)) return rackEl(n, div);

  const title = el('span', { class: 'node-title', title: 'Double-click to rename' }, n.name || t.label);
  title.addEventListener('dblclick', () => {
    const v = prompt('Name this node', n.name);
    if (v !== null) { n.name = v.trim(); save(); renderNodes(); }
  });
  const head = el('div', { class: 'node-head' },
    el('span', {}, n.type === 'app' && n.deviceId === 'discord' ? '💬' : t.icon), title,
    // Only show the type when the node has its own name (e.g. "Mic gate"), so it isn't said twice.
    n.name && n.name.trim().toLowerCase() !== t.label.toLowerCase() ? el('span', { class: 'node-type' }, t.label) : null,
    el('button', { class: 'icon-btn', title: 'Remove', onclick: e => { e.stopPropagation(); removeNode(n.id); } }, '✕'));
  head.addEventListener('mousedown', e => startDrag(e, n, div));

  const body = el('div', { class: 'node-body' });
  if (t.kind === 'fx') {
    body.append(...pedalControls(n));
  } else {
    const list = deviceList(n.type);
    if (list) {
      const s = el('select', { onchange: e => {
        n.deviceId = e.target.value || null;
        n.deviceName = n.deviceId ? e.target.selectedOptions[0].textContent.replace(/ \(default\)$/, '') : null; // so shared setups can find it on another PC
        if (n.type === 'micsend' && DEFAULT_MICSEND_NAMES.has(n.name)) { n.name = micsendName(n); renderNodes(); }
        save();
      } });
      s.append(el('option', { value: '' }, n.type === 'app' ? '— pick an app —' : 'System default'));
      let found = !n.deviceId;
      for (const d of list) {
        s.append(el('option', { value: d.id, selected: d.id === n.deviceId }, d.name + (d.isDefault ? ' (default)' : '')));
        if (d.id === n.deviceId) found = true;
      }
      // A saved device that isn't here now (unplugged, or a setup from another PC): show its name, not Windows' id.
      if (!found) s.append(el('option', { value: n.deviceId, selected: true }, `${n.deviceName || 'Saved device'} (not plugged in)`));
      body.append(s);
    }
    if (n.type === 'soundboard') body.append(soundboardPads(n));
    if (n.type === 'recorder') body.append(el('div', { class: 'note' }, 'Press Record to save what\'s wired in here.'));
    if (n.type === 'replay') body.append(replayControls(n));
    if (n.type === 'micsend') body.append(el('div', { class: 'note' }, D.isWindows
      ? (n.deviceId === 'vbcable' ? 'In Discord, pick "CABLE Output" as your input device.'
        : n.deviceId && PLUG.installed.has(n.deviceId) ? 'In Discord, keep this mic selected. It hears what you wire in here.'
        : D.vbCable ? 'Pick VB-Cable above.'
        : 'VB-Cable isn\'t installed yet: open ⚙ Settings → VB-Cable and press Install.')
      : 'In Discord, pick "SoundSocket Discord Mic" as your input device.'));
    if (n.type === 'app' && n.deviceId === 'discord') body.append(el('div', { class: 'note' },
      D.isWindows ? 'Your friends\' voices. Discord still plays them too; set Discord\'s output to whatever you won\'t double up on.'
        : 'Your friends\' voices. While this is on, Discord is only heard through SoundSocket: wire it to your headphones.'));

    const val = el('span', { class: 'val' }, fmtDb(n.gainDb));
    const gain = el('input', {
      type: 'range', min: -60, max: 12, step: 0.5, value: n.gainDb, title: n.type === 'replay' ? 'Playback volume (double-click for 0 dB). Recording always keeps the full level.' : 'Volume (double-click for 0 dB)',
      oninput: e => { n.gainDb = +e.target.value; val.textContent = fmtDb(n.gainDb); save(); },
      ondblclick: e => { n.gainDb = 0; e.target.value = 0; val.textContent = fmtDb(0); save(); },
    });
    body.append(el('div', { class: 'node-row' }, gain, val));

    const row = el('div', { class: 'node-row' });
    row.append(toggleBtn('Mute', 'mute', n.muted, v => n.muted = v));
    if ((t.kind === 'src' || n.type === 'replay') && S.monitorEnabled) row.append(toggleBtn('Monitor', '', n.monitor, v => n.monitor = v));
    body.append(row);
  }
  body.append(el('div', { class: 'meter' }, el('i', { 'data-meter': n.id })));
  if (err) body.append(el('div', { class: 'node-err' }, '⚠ ' + err));

  div.append(head, body);
  if (hasIn(n.type)) div.append(el('div', { class: 'port in', title: n.type === 'ducker' ? 'Main input: the sound to turn down (music, game…)'
    : n.type === 'echocancel' ? 'Main input: your mic' : 'Drop a wire here' }));
  if (n.type === 'ducker') div.append(el('div', { class: 'port in trig', title: 'Trigger: wire your mic here' }));
  if (n.type === 'echocancel') div.append(el('div', { class: 'port in trig', title: 'Speakers: wire in whatever you send to your speakers (Discord, game, music)' }));
  // Control sockets: a Rack wire sets Mute, Bypass or Level. Labelled, with the wire colour of the kind they take.
  Object.entries(pedalInputs(n.type)).forEach(([slot, kind]) => {
    const port = el('div', { class: `port in rk-${kind} ctl`, title: `${PEDAL_CONTROL_NAME[slot]}: wire a Rack ${kind === 'num' ? 'number' : 'true/false'} here`, 'data-slot': slot },
      el('span', {}, PEDAL_CONTROL_NAME[slot]));
    port.style.top = (pedalControlY(slot) - 8) + 'px';
    div.append(port);
  });
  if (isFlipFlop(n)) {
    const on1 = n.fx.switch.on;
    div.append(
      el('div', { class: `port out fxport ff ${on1 ? 'live' : 'idle'}`, title: 'Out 1: drag a wire from here', onmousedown: e => startWire(e, n, null) }, el('span', {}, '1')),
      el('div', { class: `port out fxport ff out2 ${on1 ? 'idle' : 'live'}`, title: 'Out 2: drag a wire from here', onmousedown: e => startWire(e, n, 'out2') }, el('span', {}, '2')));
  } else if (hasOut(n.type)) div.append(el('div', { class: `port out ${t.kind === 'fx' ? 'fxport' : ''}`, title: 'Drag to a pedal or destination', onmousedown: e => startWire(e, n) }));
  return div;
}

/** The knobs right on a pedal, plus its footswitch. "Edit" opens every setting. */
function pedalControls(n) {
  const f = n.fx;
  const kids = [];
  if (n.type === 'gate') kids.push(knob('Threshold', n, f.gate, 'thresholdDb', -80, 0, 1, fmtDb));
  if (n.type === 'compressor') kids.push(
    knob('Threshold', n, f.compressor, 'thresholdDb', -60, 0, 1, fmtDb),
    knob('Ratio', n, f.compressor, 'ratio', 1, 20, 0.5, fmtRatio));
  if (n.type === 'limiter') kids.push(knob('Ceiling', n, f.limiter, 'ceilingDb', -24, 0, 0.5, fmtDb));
  if (n.type === 'eq') {
    if (f.eq.expert) {
      const cv = el('canvas', { class: 'eq-mini-canvas', width: 220, height: 64, title: 'Open the EQ editor',
        onmousedown: e => e.stopPropagation(), onclick: e => { e.stopPropagation(); openEqEditor(n); } });
      requestAnimationFrame(() => drawEqMini(cv, f.eq));
      kids.push(cv, el('div', { class: 'xbadge' }, `EXPERT · ${f.eq.bands.filter(b => b.enabled).length} bands`));
    } else kids.push(eqMini(n));
  }
  if ((n.type === 'compressor' && f.compressor.expert) || (n.type === 'gate' && f.gate.expert)) kids.push(el('div', { class: 'xbadge' }, 'EXPERT'));
  if (n.type === 'denoise') {
    const d = f.denoise;
    if (AI_ENGINES[d.engine]) kids.push(
      el('div', { class: 'xbadge' }, 'AI · ' + AI_ENGINES[d.engine]),
      el('div', { class: 'echo-live denoise-live', 'data-denoise': n.id }, 'Starting the AI…'),
      knob('Max cut', n, d, 'aiReductionDb', -80, -3, 1, fmtDb));
    else kids.push(
      knob('Amount', n, d, 'amount', 0, 2, 0.05, fmtPct),
      knob('Max cut', n, d, 'reductionDb', -40, -3, 1, fmtDb));
  }
  if (n.type === 'echocancel') kids.push(
    el('div', { class: 'echo-live', 'data-echo': n.id }, 'Wire your mic in on top, and your speakers\' sound into the pink socket.'),
    knob('Suppression', n, f.echo, 'suppression', 0, 1, 0.05, fmtPct));
  if (n.type === 'ducker') kids.push(
    el('div', { class: 'side-label' }, '◀ Trigger (your mic)'),
    knob('Lower by', n, f.ducker, 'amountDb', -40, 0, 1, fmtDb),
    knob('Trigger at', n, f.ducker, 'thresholdDb', -70, -10, 1, fmtDb));
  if (n.type === 'stereo') kids.push(
    el('select', { class: 'small', onchange: e => { f.stereo.mode = e.target.value; save(); syncSide(n); } },
      ...Object.entries(STEREO_MODES).map(([k, v]) => el('option', { value: k, selected: k === f.stereo.mode }, v))),
    knob('Pan', n, f.stereo, 'pan', -1, 1, 0.02, fmtPan),
    knob('Width', n, f.stereo, 'width', 0, 2, 0.05, fmtPct));
  if (n.type === 'reverb') kids.push(
    knob('Room', n, f.reverb, 'roomSize', 0, 1, 0.01, fmtPct),
    knob('Mix', n, f.reverb, 'mix', 0, 1, 0.01, fmtPct));
  if (n.type === 'deesser') kids.push(
    knob('Freq', n, f.deEsser, 'freqHz', 2000, 12000, 100, fmtHzK),
    knob('Max cut', n, f.deEsser, 'amountDb', -24, 0, 1, fmtDb));
  if (n.type === 'pitch') kids.push(
    knob('Pitch', n, f.pitch, 'semitones', -12, 12, 1, fmtSemi),
    el('div', { class: 'preset-row' }, ...PITCH_PRESETS.map(([name, st, robot]) =>
      el('button', { class: `toggle ${f.pitch.semitones === st && f.pitch.robot === robot ? 'on' : ''}`,
        onclick: e => { e.stopPropagation(); f.pitch.semitones = st; f.pitch.robot = robot; save(); refreshNode(n.id); syncSide(n); } }, name))));
  if (n.type === 'leveler') kids.push(
    knob('Target', n, f.leveler, 'targetDb', -30, -6, 1, fmtDb),
    knob('Max boost', n, f.leveler, 'maxBoostDb', 0, 24, 1, fmtDb));
  if (n.type === 'modulation') kids.push(
    modeSelect(n, f.modulation, 'mode', MOD_MODES),
    knob('Speed', n, f.modulation, 'rateHz', 0.05, 5, 0.05, v => (+v).toFixed(2) + ' Hz'),
    knob('Depth', n, f.modulation, 'depth', 0, 1, 0.01, fmtPct));
  if (n.type === 'distortion') kids.push(
    modeSelect(n, f.distortion, 'mode', DIST_MODES, () => refreshNode(n.id)),
    f.distortion.mode === 'bitcrush'
      ? knob('Bits', n, f.distortion, 'bits', 2, 16, 1, v => Math.round(v) + ' bit')
      : knob('Drive', n, f.distortion, 'driveDb', 0, 40, 1, fmtDb),
    knob('Level', n, f.distortion, 'levelDb', -24, 6, 0.5, fmtDb));
  if (n.type === 'gain') kids.push(
    knob('Gain', n, f.gain, 'gainDb', -40, 24, 0.5, fmtDb),
    el('div', { class: 'note', style: 'margin:0' }, 'Wire several things in to mix them.'));
  if (n.type === 'spectrum') kids.push(el('canvas', { class: 'spectrum', width: 226, height: 80, 'data-spectrum': n.id }));
  if (n.type === 'delay') kids.push(
    knob('Time', n, f.delay, 'timeMs', 1, 2000, 1, v => Math.round(v) + ' ms'),
    knob('Feedback', n, f.delay, 'feedback', 0, 0.95, 0.01, fmtPct),
    knob('Echo level', n, f.delay, 'mix', 0, 1, 0.01, fmtPct),
    el('label', { class: 'check small' },
      el('input', { type: 'checkbox', checked: f.delay.delayOnly, onchange: e => { f.delay.delayOnly = e.target.checked; save(); syncSide(n); } }),
      'Delay only (to sync with video)'));

  if (n.type === 'switch') {
    const on = f.switch.on, mode = f.switch.mode || 'toggle';
    if (mode === 'flipflop') {
      kids.push(
        switchModeSelect(n),
        el('div', { class: 'flipflop', title: 'Click or press the hotkey to swap outputs' },
          ...[true, false].map(o => el('button', { class: `ffbtn ${on === o ? 'on' : ''}`, onclick: e => {
            e.stopPropagation(); if (f.switch.on === o) return; f.switch.on = o; save(); refreshNode(n.id); drawWires(); syncSide(n); } },
            `OUT ${o ? 1 : 2}`, el('small', {}, on === o ? 'sound goes here' : '')))),
        hotkeyField('Hotkey', 'switch', n));
      return kids;
    }
    const hint = mode === 'hold-talk' ? (on ? 'talking (key held)' : 'hold the key to talk')
      : mode === 'hold-mute' ? (on ? 'audio passes through' : 'silent (key held)')
      : (on ? 'audio passes through' : 'silent');
    kids.push(
      switchModeSelect(n),
      el('button', { class: `bigswitch ${on ? '' : 'off'}`, title: mode === 'toggle' ? 'Click or press the hotkey to switch' : 'Hold the hotkey (clicking flips it too)',
        onclick: e => { e.stopPropagation(); f.switch.on = !f.switch.on; save(); refreshNode(n.id); syncSide(n); } },
        on ? 'ON' : 'OFF', el('small', {}, hint)),
      hotkeyField('Hotkey', SWITCH_ACTION[mode], n));
  }
  if (n.type === 'fader') {
    const pct = el('span', { class: 'pct' }, fmtPct(f.fader.level));
    kids.push(
      el('div', { class: 'fader-big' },
        el('input', { type: 'range', min: 0, max: 1, step: 0.01, value: f.fader.level, title: 'Drag, or use the hotkeys',
          oninput: e => { f.fader.level = +e.target.value; if (f.fader.level > 0.001) f.fader.lastLevel = f.fader.level; pct.textContent = fmtPct(f.fader.level); save(); syncSide(n); } }),
        pct),
      hotkeyField('Up', 'faderup', n),
      hotkeyField('Down', 'faderdown', n),
      hotkeyField('Silent/back', 'switch', n));
  }

  const isSwitchLike = n.type === 'switch' || n.type === 'fader';
  const led = el('span', { class: `led ${n.bypass ? '' : 'on'}` });
  const label = el('span', { class: 'label' }, n.bypass ? 'Bypassed' : 'On');
  const sw = el('button', { class: 'footswitch', title: 'Footswitch: on / bypass' });
  sw.onclick = e => {
    e.stopPropagation();
    n.bypass = !n.bypass;
    led.classList.toggle('on', !n.bypass);
    label.textContent = n.bypass ? 'Bypassed' : 'On';
    sw.closest('.node').classList.toggle('bypassed', n.bypass);
    save();
    syncSide(n);
  };
  const foot = isSwitchLike ? el('div', { class: 'foot' }, el('span', { class: 'label' })) : el('div', { class: 'foot' }, sw, led, label);
  if (S.monitorEnabled) foot.append(toggleBtn('Monitor', '', n.monitor, v => n.monitor = v));
  foot.append(el('button', { class: 'toggle', onclick: e => { e.stopPropagation(); select('node', n.id); openSide('fx', n.id); } }, 'Edit'));
  kids.push(foot);
  return kids;
}

/**
 * A box on a pedal: click it, press keys, and that becomes the hotkey for this pedal's action.
 * It's the same list as Settings → Hotkeys. ✕ removes it.
 */
function hotkeyField(label, action, n, targetId, targetName) {
  if (targetId === undefined) { targetId = n.id; targetName = n.name; }
  n = { id: targetId, name: targetName }; // what the key is for
  const binding = S.hotkeys.find(h => h.action === action && h.target === n.id);
  const input = el('input', { type: 'text', readonly: true, value: binding ? binding.keys : '',
    placeholder: 'click, then press keys', title: 'Click here, then press the key combo (Esc to cancel)' });
  input.addEventListener('mousedown', e => e.stopPropagation());
  input.addEventListener('keydown', e => {
    e.preventDefault();
    if (e.key === 'Escape') { input.blur(); return; }
    const c = comboFromEvent(e);
    if (!c) return;
    const other = S.hotkeys.find(h => normCombo(h.keys) === normCombo(c) && !(h.action === action && h.target === n.id));
    if (other) {
      if (!confirm(`${c} is already used for "${ACTIONS[other.action] || other.action}". Use it here instead?`)) { input.blur(); return; }
      S.hotkeys = S.hotkeys.filter(h => h !== other);
    }
    let b = S.hotkeys.find(h => h.action === action && h.target === n.id);
    if (!b) { b = { keys: c, action, target: n.id }; S.hotkeys.push(b); } else b.keys = c;
    input.value = c;
    input.blur();
    save();
    toast(`${c} → ${n.name}: ${ACTIONS[action]}`);
  });
  const clear = el('button', { class: 'icon-btn', title: 'Remove this hotkey', onclick: e => {
    e.stopPropagation();
    S.hotkeys = S.hotkeys.filter(h => !(h.action === action && h.target === n.id));
    input.value = '';
    save();
  } }, '✕');
  return el('div', { class: 'hk-field' }, el('span', {}, label), input, clear);
}

function knob(label, n, obj, key, min, max, step, fmt) {
  const val = el('span', { class: 'val' }, fmt(obj[key]));
  const inp = el('input', {
    type: 'range', min, max, step, value: obj[key],
    oninput: e => { obj[key] = +e.target.value; val.textContent = fmt(obj[key]); save(); syncSide(n); },
  });
  return el('div', { class: 'knob-row' }, el('span', {}, label), inp, val);
}

function eqMini(n) {
  const row = el('div', { class: 'eq-mini' });
  for (const b of n.fx.eq.bands) {
    const isPass = b.type === 'highpass' || b.type === 'lowpass';
    const col = el('div', { class: `b ${b.enabled ? '' : 'off'}` });
    if (isPass) {
      col.append(el('div', { class: 'cut' }, el('input', {
        type: 'checkbox', checked: b.enabled, title: `${BAND_TYPES[b.type]} at ${fmtHz(b.freq)}`,
        onchange: e => { b.enabled = e.target.checked; col.classList.toggle('off', !b.enabled); save(); syncSide(n); },
      })));
    } else {
      const tip = () => `${BAND_TYPES[b.type]} ${fmtHz(b.freq)}: ${fmtDb(b.gainDb)} (double-click = 0)`;
      col.append(el('input', {
        type: 'range', min: -15, max: 15, step: 0.5, value: b.gainDb, title: tip(),
        oninput: e => { b.gainDb = +e.target.value; e.target.title = tip(); save(); syncSide(n); },
        ondblclick: e => { b.gainDb = 0; e.target.value = 0; e.target.title = tip(); save(); syncSide(n); },
      }));
    }
    col.append(el('span', {}, isPass ? (b.type === 'highpass' ? 'cut' : 'hi') : shortHz(b.freq)));
    row.append(col);
  }
  return row;
}

/** Keep the side panel in step when a knob on the pedal moves. */
function syncSide(n) {
  if (side && side.kind === 'fx' && side.id === n.id) renderSide();
}

/** Redraw one node (after its settings changed in the side panel). */
function refreshNode(id) {
  const old = document.querySelector(`.node[data-id="${id}"]`);
  const n = nodeById(id);
  if (old && n) old.replaceWith(nodeEl(n));
}

/** Can you get from "start" to "goal" by following wires? (Used to stop loops.) */
function reaches(start, goal) {
  const seen = new Set();
  const stack = [start];
  while (stack.length) {
    const id = stack.pop();
    if (id === goal) return true;
    if (seen.has(id)) continue;
    seen.add(id);
    for (const l of S.graph.links) if (l.from === id) stack.push(l.to);
  }
  return false;
}

function toggleBtn(label, cls, on, set) {
  const b = el('button', { class: `toggle ${cls} ${on ? 'on' : ''}` }, label);
  b.onclick = e => { e.stopPropagation(); on = !on; b.classList.toggle('on', on); set(on); save(); };
  return b;
}

/** Adds a node. at = canvas position from a drag-and-drop; without it, a free spot in the middle of the view. */
function addNode(type, at) {
  if ((type === 'app' || type === 'discord') && !D.supportsAppCapture) {
    toast(D.isWindows
      ? (type === 'discord'
        ? 'Capturing just Discord needs Windows 11. On Windows 10: set Discord\'s output to a VB-Cable, then add that cable\'s "Output" as a 🎤 Mic / Input node.'
        : `Capturing one app needs Windows 11 (this PC is Windows build ${D.osBuild}). On Windows 10, send the app to a VB-Cable and add the cable as a 🎤 Mic / Input node.`)
      : 'Capturing one app isn\'t available on this system.');
    return;
  }
  if (type === 'discord') return addNode2('app', { name: 'Discord', deviceId: 'discord' }, at);
  return addNode2(type, {}, at);
}

/** Size a node of this kind usually takes up (for finding room for it). */
const nodeSize = type => type === 'group' ? { w: 440, h: 280 } : TYPES[type] && TYPES[type].kind === 'note' ? { w: 200, h: 110 } : { w: NODE_W, h: 190 };

/** True if a node at (x, y) would overlap an existing one. */
function spotTaken(x, y, size) {
  const pad = 16;
  return S.graph.nodes.some(o => {
    if (o.type === 'group') return false;
    const d = document.querySelector(`.node[data-id="${o.id}"]`);
    const ow = d ? d.offsetWidth : NODE_W, oh = d ? d.offsetHeight : 190;
    return x < o.x + ow + pad && x + size.w + pad > o.x && y < o.y + oh + pad && y + size.h + pad > o.y;
  });
}

/** Nearest free spot to (x, y), searching outward in a spiral. */
function freeSpot(x, y, size) {
  const step = 40;
  for (let ring = 0; ring < 30; ring++) {
    for (let dx = -ring; dx <= ring; dx++)
      for (let dy = -ring; dy <= ring; dy++) {
        if (Math.max(Math.abs(dx), Math.abs(dy)) !== ring) continue; // only the edge of this ring
        const px = Math.max(0, x + dx * step), py = Math.max(0, y + dy * step);
        if (!spotTaken(px, py, size)) return { x: px, y: py };
      }
  }
  return { x, y };
}

function addNode2(type, extra, at) {
  const t = TYPES[type];
  const same = S.graph.nodes.filter(n => n.type === type).length;
  const n = {
    id: uid(), type, name: t.label + (same ? ` ${same + 1}` : ''), deviceId: null,
    x: 0, y: 0,
    gainDb: 0, muted: false, monitor: false, bypass: false, fx: defaultFx(),
    ...extra,
  };
  if (type === 'soundboard') n.clips = [];
  if (type === 'rack-key') n.rackKeys = null;
  if (type === 'rack-timer') n.rackSeconds = 10;
  if (type === 'rack-delay') n.rackSeconds = 1;
  if (type === 'rack-repeat') { n.rackSeconds = 1; n.rackValue = 3; }
  if (type === 'rack-number') n.rackValue = 0;
  if (type === 'rack-compare') n.rackOp = 'gt';
  if (isRackAction(type)) n.rackTarget = null;
  if (type === 'group') { n.name = 'Group' + (same ? ` ${same + 1}` : ''); n.width = 440; n.height = 280; }
  if (type === 'micsend') {
    if (D.isWindows && D.vbCable) n.deviceId = 'vbcable'; // simplest choice when it's there
    n.name = micsendName(n);
  }
  const size = nodeSize(type);
  if (at) {
    // dropped: put the node's top-left so the mouse is over its header
    n.x = snap(Math.max(0, Math.round(at.x - 40)));
    n.y = snap(Math.max(0, Math.round(at.y - 15)));
  } else {
    // clicked: middle of what you're looking at, in a free spot
    const r = $('#canvas').getBoundingClientRect();
    const mid = toWorld(r.left + r.width / 2, r.top + r.height / 2);
    const spot = freeSpot(Math.round(mid.x - size.w / 2), Math.round(mid.y - size.h / 2), size);
    n.x = snap(spot.x);
    n.y = snap(spot.y);
  }
  S.graph.nodes.push(n);
  save();
  renderNodes();
  select('node', n.id);
}

function removeNode(id) {
  const goneLinks = new Set(S.graph.links.filter(l => l.from === id || l.to === id).map(l => l.id));
  S.graph.nodes = S.graph.nodes.filter(n => n.id !== id);
  S.graph.links = S.graph.links.filter(l => !goneLinks.has(l.id));
  // Its hotkeys go too: a leftover one would keep that key "eaten" in every app (Undo brings them back).
  S.hotkeys = S.hotkeys.filter(h => !(h.target === id || (h.target || '').startsWith(id + '/') || (h.action === 'link' && goneLinks.has(h.target))));
  if (side && side.id === id) closeSide();
  sel = null;
  save();
  renderNodes();
}

function removeLink(id) {
  S.graph.links = S.graph.links.filter(l => l.id !== id);
  S.hotkeys = S.hotkeys.filter(h => !(h.action === 'link' && h.target === id));
  if (side && side.id === id) closeSide();
  sel = null;
  save();
  drawWires();
}

function select(kind, id) {
  sel = kind ? { kind, id } : null;
  document.querySelectorAll('.node').forEach(d => d.classList.toggle('selected', kind === 'node' && d.dataset.id === id));
  document.querySelectorAll('#wires path[data-link]').forEach(p => p.classList.toggle('selected', kind === 'link' && p.dataset.link === id));
}

/** Snap to the canvas dot grid when "Snap pedals to the grid" is on. */
function snap(v) {
  if (!S.snapToGrid) return v;
  const g = S.gridSize || 22;
  return Math.round(v / g) * g;
}

/** A sticky note: just text, no sockets, no audio. */
function noteEl(n, div) {
  const head = el('div', { class: 'node-head' },
    el('span', { class: 'node-title' }, '📝'),
    el('button', { class: 'icon-btn', title: 'Remove note', onclick: e => { e.stopPropagation(); removeNode(n.id); } }, '✕'));
  head.addEventListener('mousedown', e => startDrag(e, n, div));
  const area = el('textarea', { placeholder: 'Write a note…', spellcheck: 'true' });
  area.value = n.text || '';
  const grow = () => { area.style.height = 'auto'; area.style.height = Math.max(60, area.scrollHeight) + 'px'; drawWires(); };
  area.addEventListener('input', () => { n.text = area.value; grow(); save(); });
  setTimeout(grow, 0);
  div.append(head, area);
  return div;
}

// ---------- Adding nodes: click a button, or drag it onto the canvas ----------
// The pedals live in a bottom dock: category chips, each opening a row of pedals above them.
const DOCK_CATS = [
  ['common', 'Common', ['input', 'loopback', 'gate', 'eq', 'denoise', 'output', 'recorder', 'gain']],
  ['sources', 'Sources', ['input', 'loopback', 'app', 'discord', 'soundboard']],
  ['gate', 'Gate & noise', ['gate', 'denoise', 'echocancel', 'deesser']],
  ['dynamics', 'Dynamics', ['compressor', 'limiter', 'leveler', 'ducker']],
  ['effects', 'Effects', ['eq', 'stereo', 'delay', 'reverb', 'pitch', 'modulation', 'distortion', 'spectrum']],
  ['routing', 'Routing', ['gain', 'switch', 'fader', 'output', 'recorder', 'replay', 'micsend']],
  ['rack-triggers', 'Rack: triggers', ['rack-key', 'rack-timer']],
  ['rack-actions', 'Rack: actions', ['rack-mute', 'rack-bypass', 'rack-switch', 'rack-record', 'rack-faderup', 'rack-faderdown', 'rack-setslider']],
  ['rack-logic', 'Rack: logic', ['rack-and', 'rack-or', 'rack-not', 'rack-gate', 'rack-pedalon']],
  ['rack-math', 'Rack: math', ['rack-compare', 'rack-counter', 'rack-number']],
  ['rack-timing', 'Rack: timing', ['rack-delay', 'rack-repeat']],
  ['tools', 'Tools', ['note', 'group']],
];
let dockCat = null;
function buildDock() {
  const src = $('#pedal-src'), panel = $('#dock-panel'), chips = $('#dock-chips');
  for (const [id, name, types] of DOCK_CATS) {
    const body = el('div', { class: 'cat-body hidden', 'data-cat': id });
    for (const t of types) {
      const orig = src.querySelector(`.add[data-type="${t}"]`);
      if (!orig) continue;
      const copy = orig.cloneNode(true);
      copy.removeAttribute('id'); // the original keeps the id; copies are for the dock
      body.append(copy);
    }
    if (id === 'tools') body.append(src.querySelector('.help'));
    panel.append(body);
    chips.append(el('div', { class: 'chip', 'data-cat': id },
      el('span', { class: 'chip-name', onclick: () => toggleDock(id) }, name),
      el('button', { class: 'chip-arrow', title: `Show or hide ${name}`, onclick: () => toggleDock(id) }, '▲')));
  }
}
function toggleDock(id) { dockCat = dockCat === id ? null : id; renderDock(); }
function renderDock() {
  $('#dock').classList.toggle('open', !!dockCat);
  document.querySelectorAll('.cat-body').forEach(b => b.classList.toggle('hidden', b.dataset.cat !== dockCat));
  document.querySelectorAll('.chip').forEach(c => c.classList.toggle('on', c.dataset.cat === dockCat));
}
function setupPalette() {
  document.querySelectorAll('.add').forEach(btn => {
    let dragged = false;
    btn.addEventListener('click', e => {
      if (dragged) { dragged = false; return; } // that was a drag, not a click
      addNode(btn.dataset.type);
    });
    btn.addEventListener('mousedown', e => {
      if (e.button !== 0) return;
      const sx = e.clientX, sy = e.clientY;
      let ghost = null;
      const move = ev => {
        if (!ghost && Math.abs(ev.clientX - sx) + Math.abs(ev.clientY - sy) < 6) return;
        if (!ghost) {
          dragged = true;
          ghost = el('div', { class: 'drag-ghost' }, btn.querySelector('b').textContent);
          document.body.append(ghost);
          document.body.classList.add('dragging-node');
        }
        ghost.style.left = ev.clientX + 'px';
        ghost.style.top = ev.clientY + 'px';
        const over = document.elementFromPoint(ev.clientX, ev.clientY);
        ghost.classList.toggle('ok', !!(over && over.closest('#canvas') && !over.closest('.zoom-ctl, .paint-ctl')));
      };
      const up = ev => {
        document.removeEventListener('mousemove', move);
        document.removeEventListener('mouseup', up);
        if (!ghost) return;
        ghost.remove();
        document.body.classList.remove('dragging-node');
        const over = document.elementFromPoint(ev.clientX, ev.clientY);
        if (over && over.closest('#canvas') && !over.closest('.zoom-ctl, .paint-ctl'))
          addNode(btn.dataset.type, toWorld(ev.clientX, ev.clientY));
        // the browser fires a click after this mouseup; "dragged" makes the click do nothing
        setTimeout(() => { dragged = false; }, 0);
      };
      document.addEventListener('mousemove', move);
      document.addEventListener('mouseup', up);
    });
  });
}

// ---------- Paint tool ----------
const PAINT_COLORS = ['#e53e3e', '#dd6b20', '#d69e2e', '#38a169', '#319795', '#3182ce', '#805ad5', '#d53f8c', '#a0aec0'];
const paint = { on: false, color: PAINT_COLORS[5] };

function setPaint(on) {
  paint.on = on;
  $('#canvas').classList.toggle('painting', on);
  $('#paint-toggle').classList.toggle('on', on);
  $('#paint-toggle').textContent = on ? '✓ Done' : '🖌 Paint';
  const tools = $('#paint-tools');
  tools.classList.toggle('hidden', !on);
  if (on) renderPaintTools();
}
function renderPaintTools() {
  const tools = $('#paint-tools');
  tools.innerHTML = '';
  for (const c of PAINT_COLORS)
    tools.append(el('button', { class: `swatch ${paint.color === c ? 'on' : ''}`, style: `background:${c}`, title: 'Paint with this color',
      onclick: () => { paint.color = c; renderPaintTools(); } }));
  tools.append(el('button', { class: `${paint.color === null ? 'on' : ''}`, title: 'Eraser: back to the normal look',
    onclick: () => { paint.color = null; renderPaintTools(); } }, '⌫ Eraser'));
}
/** Paints whatever pedal, note or wire is under the brush. Returns true if something changed. */
function paintAt(cx, cy) {
  const target = document.elementFromPoint(cx, cy);
  if (!target) return false;
  const nodeDiv = target.closest('.node');
  if (nodeDiv) {
    const n = nodeById(nodeDiv.dataset.id);
    if (n && (n.color || null) !== paint.color) { n.color = paint.color; refreshNode(n.id); return true; }
    return false;
  }
  const many = target.getAttribute && target.getAttribute('data-links');
  if (many) { // a bus: paint every wire in it
    let changed = false;
    for (const l of many.split(',').map(linkById).filter(Boolean))
      if ((l.color || null) !== paint.color) { l.color = paint.color; changed = true; }
    if (changed) drawWires();
    return changed;
  }
  const id = target.getAttribute && target.getAttribute('data-link');
  if (id) {
    const l = linkById(id);
    if (l && (l.color || null) !== paint.color) { l.color = paint.color; drawWires(); return true; }
  }
  return false;
}

function startDrag(e, n, div) {
  if (e.button !== 0 || e.target.closest('button')) return;
  e.preventDefault();
  const ox = n.x, oy = n.y;
  let delta;
  const move = ev => {
    n.x = snap(Math.max(0, Math.round(ox + delta(ev).x)));
    n.y = snap(Math.max(0, Math.round(oy + delta(ev).y)));
    div.style.left = n.x + 'px';
    div.style.top = n.y + 'px';
    drawWires();
  };
  const up = () => {
    document.removeEventListener('mousemove', move);
    document.removeEventListener('mouseup', up);
    endDrag();
    if (n.x !== ox || n.y !== oy) save();
  };
  delta = beginDrag(e, move);
  document.addEventListener('mousemove', move);
  document.addEventListener('mouseup', up);
}

// ---------- Wires ----------

const portPos = (n, out, port) => ({
  x: n.x + (out ? NODE_W + 1 : -1),
  y: n.y + (out && isFlipFlop(n) ? (port === 'out2' ? 103 : 63) : port === 'side' ? 53 : (!out && isRack(n.type) && port) ? rackSlotY(n.type, port) : (!out && port && PEDAL_CONTROL.includes(port)) ? pedalControlY(port) : 23),
});
function pathD(a, b) {
  const dx = Math.max(60, Math.abs(b.x - a.x) / 2);
  return `M${a.x},${a.y} C${a.x + dx},${a.y} ${b.x - dx},${b.y} ${b.x},${b.y}`;
}

// Bend points: dots wires can be steered through. Wires that pass through the same two dots in a
// row share that stretch, which is drawn once as a thick "bus" with the number of wires on it.
const pointById = id => (S.graph.points || []).find(p => p.id === id);
const segKey = (a, b) => (a < b ? a + '|' + b : b + '|' + a);
const gridSnap = v => { const g = S.gridSize || 22; return Math.round(v / g) * g; };

/** Forget dots no wire goes through (and wire entries pointing at dots that are gone). */
function prunePoints() {
  const g = S.graph;
  g.points = g.points || [];
  const ids = new Set(g.points.map(p => p.id));
  for (const l of g.links) {
    if (!l.via) continue;
    l.via = l.via.filter((id, i, a) => ids.has(id) && id !== a[i - 1]);
    if (!l.via.length) l.via = null;
  }
  const used = new Set(g.links.flatMap(l => l.via || []));
  g.points = g.points.filter(p => used.has(p.id));
}

/** The corners a wire goes through: its two sockets and every dot in between. */
function wireCorners(l) {
  const a = nodeById(l.from), b = nodeById(l.to);
  if (!a || !b) return null;
  // "key" names each corner, so stretches between the same two corners can be found across wires.
  const pts = [{ ...portPos(a, true, l.fromPort), port: true, key: `o:${a.id}:${l.fromPort || ''}` }];
  for (const id of l.via || []) { const p = pointById(id); if (p) pts.push({ x: p.x, y: p.y, id, key: id }); }
  pts.push({ ...portPos(b, false, l.toPort), port: true, key: `i:${b.id}:${l.toPort || ''}` });
  return pts;
}

/** Path for one stretch of a wire. Dot→dot stretches are straight; ends at sockets curve out sideways. */
function segD(pts, i) {
  const a = pts[i], b = pts[i + 1];
  if (a.port && b.port) return pathD(a, b);
  if (!a.port && !b.port) return `M${a.x},${a.y} L${b.x},${b.y}`;
  const dist = Math.hypot(b.x - a.x, b.y - a.y);
  const unit = (x, y) => { const m = Math.hypot(x, y) || 1; return { x: x / m, y: y / m }; };
  if (a.port) {
    // From an output socket into a dot: leave sideways, arrive lined up with where the wire goes next.
    const next = pts[i + 2];
    const into = unit(b.x - a.x, b.y - a.y);
    const on = next && !next.port ? unit(next.x - b.x, next.y - b.y) : into;
    const t = unit(into.x + on.x, into.y + on.y); // halfway between arriving and leaving: no hooks
    const k = Math.max(40, dist / 2.5);
    return `M${a.x},${a.y} C${a.x + k},${a.y} ${b.x - t.x * dist / 3},${b.y - t.y * dist / 3} ${b.x},${b.y}`;
  }
  // From a dot into an input socket.
  const prev = pts[i - 1];
  const out = unit(b.x - a.x, b.y - a.y);
  const came = prev && !prev.port ? unit(a.x - prev.x, a.y - prev.y) : out;
  const t = unit(came.x + out.x, came.y + out.y);
  const k = Math.max(40, dist / 2.5);
  return `M${a.x},${a.y} C${a.x + t.x * dist / 3},${a.y + t.y * dist / 3} ${b.x - k},${b.y} ${b.x},${b.y}`;
}

function drawWires() {
  const svg = $('#wires');
  svg.innerHTML = '';
  const g = S.graph;
  g.points = g.points || [];
  // Which stretches are shared by two or more wires (= buses)? A stretch needs at least one dot:
  // two wires straight from the same socket to the same socket can't exist.
  const corners = new Map(), uses = new Map();
  for (const l of g.links) {
    const pts = wireCorners(l);
    if (!pts) continue;
    corners.set(l.id, pts);
    for (let i = 0; i < pts.length - 1; i++) {
      if (pts[i].port && pts[i + 1].port) continue;
      const k = segKey(pts[i].key, pts[i + 1].key);
      if (!uses.has(k)) uses.set(k, { a: pts[i], b: pts[i + 1], d: segD(pts, i), links: [] });
      if (!uses.get(k).links.includes(l.id)) uses.get(k).links.push(l.id);
    }
  }
  const isBus = k => uses.has(k) && uses.get(k).links.length > 1;
  const overlays = [], badges = [];

  for (const l of g.links) {
    const pts = corners.get(l.id);
    if (!pts) continue;
    const a = nodeById(l.from);
    // flip/flop: the output that isn't playing is drawn faded
    const idle = isFlipFlop(a) && ((l.fromPort === 'out2') === a.fx.switch.on);
    const kindCls = ['exec', 'bool', 'num'].includes(l.fromPort) ? 'rk-' + l.fromPort : ''; // Rack wires: colour by kind
    const cls = `${l.toPort === 'side' ? 'side' : ''} ${kindCls} ${l.muted ? 'muted' : ''} ${idle ? 'idle' : ''} ${sel && sel.kind === 'link' && sel.id === l.id ? 'selected' : ''}`;
    let own = '', full = '', shared = false;
    for (let i = 0; i < pts.length - 1; i++) {
      const d = segD(pts, i);
      full += d + ' ';
      if (isBus(segKey(pts[i].key, pts[i + 1].key))) shared = true;
      else own += d + ' ';
    }
    if (own) {
      const p = svgEl('path', { d: own, 'data-link': l.id, class: cls });
      if (l.color) p.style.stroke = l.color;
      const hit = svgEl('path', { d: own, class: 'hit', 'data-link': l.id });
      hit.addEventListener('mousedown', e => { e.stopPropagation(); select('link', l.id); openLinkSoon(l.id); });
      hit.addEventListener('dblclick', e => { e.stopPropagation(); clearTimeout(linkOpenTimer); addBendPoint(l, e); });
      svg.append(p, hit);
    }
    // When this wire is selected, its whole route is shown on top, through any buses.
    if (shared) overlays.push(svgEl('path', { d: full, 'data-link': l.id, class: 'full ' + cls }));
  }

  // Buses: one thick line per shared stretch, with how many wires run inside it.
  for (const [k, u] of uses) {
    if (u.links.length < 2) continue;
    const d = u.d;
    const colors = new Set(u.links.map(id => (linkById(id) || {}).color || null));
    const p = svgEl('path', { d, class: 'bus', 'data-bus': k, 'data-links': u.links.join(',') });
    if (colors.size === 1 && [...colors][0]) p.style.stroke = [...colors][0];
    const hit = svgEl('path', { d, class: 'hit', 'data-bus': k, 'data-links': u.links.join(',') });
    hit.addEventListener('mousedown', e => e.stopPropagation());
    hit.addEventListener('dblclick', e => { e.stopPropagation(); addBusPoint(u.a.key, u.b.key, e); });
    const names = u.links.map(id => { const l = linkById(id); return `${(nodeById(l.from) || {}).name} → ${(nodeById(l.to) || {}).name}`; });
    hit.append(svgEl('title', {}));
    hit.lastChild.textContent = `Bus: ${u.links.length} wires\n${names.join('\n')}\nDouble-click to add a dot to all of them.`;
    svg.append(p, hit);
    const m = p.getPointAtLength(p.getTotalLength() / 2); // badge in the middle of the stretch
    const badge = svgEl('g', { class: 'bus-count', transform: `translate(${m.x},${m.y})` });
    badge.append(svgEl('circle', { r: 8 }), svgEl('text', { 'text-anchor': 'middle', dy: '3.5' }));
    badge.lastChild.textContent = u.links.length;
    badges.push(badge);
  }

  svg.append(...overlays, ...badges);

  // The dots themselves, on top.
  const count = new Map();
  for (const l of g.links) for (const id of new Set(l.via || [])) count.set(id, (count.get(id) || 0) + 1);
  for (const pt of g.points) {
    if (!count.get(pt.id)) continue;
    const c = svgEl('circle', { cx: pt.x, cy: pt.y, r: count.get(pt.id) > 1 ? 6 : 5, class: 'bend' + (count.get(pt.id) > 1 ? ' shared' : '') });
    c.append(svgEl('title', {}));
    c.lastChild.textContent = 'Drag to move. Drop it on another dot to bundle the wires. Double-click to remove.';
    c.addEventListener('mousedown', e => startPointDrag(e, pt));
    c.addEventListener('dblclick', e => { e.stopPropagation(); removeBendPoint(pt.id); });
    svg.append(c);
  }
}

/**
 * Clicking a wire opens its settings. When those open in the middle of the screen they'd cover the
 * wire and swallow a double-click, so wait a moment to see if it's a double-click (add a dot) first.
 */
let linkOpenTimer;
function openLinkSoon(id) {
  clearTimeout(linkOpenTimer);
  if (!S.panelsInMiddle) return openSide('link', id);
  linkOpenTimer = setTimeout(() => openSide('link', id), 300);
}

/** Where along a wire's corners a click landed: the index of the stretch nearest to it. */
function nearestStretch(pts, w) {
  let best = 0, bestD = Infinity;
  for (let i = 0; i < pts.length - 1; i++) {
    const a = pts[i], b = pts[i + 1];
    const dx = b.x - a.x, dy = b.y - a.y, len = dx * dx + dy * dy || 1;
    const t = clamp(((w.x - a.x) * dx + (w.y - a.y) * dy) / len, 0, 1);
    const d = Math.hypot(a.x + t * dx - w.x, a.y + t * dy - w.y);
    if (d < bestD) { bestD = d; best = i; }
  }
  return best;
}

function newPoint(e) {
  const w = toWorld(e.clientX, e.clientY);
  const p = { id: uid(), x: gridSnap(w.x), y: gridSnap(w.y) };
  S.graph.points = S.graph.points || [];
  S.graph.points.push(p);
  return p;
}

/** Double-click on a wire: put a dot there that can be dragged to steer it. */
function addBendPoint(l, e) {
  const pts = wireCorners(l);
  if (!pts) return;
  const i = nearestStretch(pts, toWorld(e.clientX, e.clientY));
  const p = newPoint(e);
  l.via = l.via || [];
  l.via.splice(i, 0, p.id);
  save();
  drawWires();
}

/** Double-click on a bus: one new dot shared by every wire in it. */
function addBusPoint(aKey, bKey, e) {
  const p = newPoint(e);
  for (const l of S.graph.links) {
    const pts = wireCorners(l);
    if (!pts) continue;
    for (let i = 0; i < pts.length - 1; i++)
      if ((pts[i].key === aKey && pts[i + 1].key === bKey) || (pts[i].key === bKey && pts[i + 1].key === aKey)) {
        l.via = l.via || [];
        l.via.splice(i, 0, p.id); // corner i+1 is via[i]
        break;
      }
  }
  save();
  drawWires();
}

function removeBendPoint(id) {
  for (const l of S.graph.links) if (l.via) l.via = l.via.filter(v => v !== id);
  save();
  drawWires();
}

/** Every wire through dot "from" now goes through dot "to" instead. */
function mergePoints(fromId, toId) {
  for (const l of S.graph.links) {
    if (!l.via || !l.via.includes(fromId)) continue;
    let v = l.via.map(id => (id === fromId ? toId : id));
    // If the wire now passes the same dot twice, cut out the loop in between.
    const first = v.indexOf(toId), last = v.lastIndexOf(toId);
    if (first !== last) v = [...v.slice(0, first + 1), ...v.slice(last + 1)];
    l.via = v;
  }
}

function startPointDrag(e, pt) {
  if (e.button !== 0) return;
  e.stopPropagation();
  e.preventDefault();
  const sx = e.clientX, sy = e.clientY, ox = pt.x, oy = pt.y;
  let delta;
  let moved = false;
  const move = ev => {
    if (Math.abs(ev.clientX - sx) + Math.abs(ev.clientY - sy) > 3) moved = true;
    if (!moved) return;
    pt.x = gridSnap(ox + delta(ev).x);
    pt.y = gridSnap(oy + delta(ev).y);
    drawWires();
  };
  const up = () => {
    document.removeEventListener('mousemove', move);
    document.removeEventListener('mouseup', up);
    endDrag();
    if (!moved) return;
    // Dropped on another dot? Join them: that's how wires get bundled into a bus.
    const other = (S.graph.points || []).find(o => o !== pt && Math.hypot(o.x - pt.x, o.y - pt.y) < 12);
    if (other) {
      mergePoints(pt.id, other.id);
      toast('Joined! Wires running between the same two points share one thick bus.');
    }
    save();
    drawWires();
  };
  delta = beginDrag(e, move);
  document.addEventListener('mousemove', move);
  document.addEventListener('mouseup', up);
}

function startWire(e, n, fromPort = null) {
  e.stopPropagation();
  e.preventDefault();
  if (isRack(n.type)) fromPort = RACK_OUT[n.type] || null; // a Rack block's output is its kind: exec, bool or num
  const svg = $('#wires');
  const temp = svgEl('path', { class: 'temp' });
  svg.append(temp);
  const a = portPos(n, true, fromPort);
  const move = ev => temp.setAttribute('d', pathD(a, toWorld(ev.clientX, ev.clientY)));
  const up = ev => {
    document.removeEventListener('mousemove', move);
    document.removeEventListener('mouseup', up);
    temp.remove();
    const target = document.elementFromPoint(ev.clientX, ev.clientY);
    const nodeDiv = target && target.closest('.node');
    if (!nodeDiv) return;
    const to = nodeById(nodeDiv.dataset.id);
    if (!to || to.id === n.id) return;
    const fromRack = isRack(n.type), toRack = isRack(to.type);
    if (!hasIn(to.type) && !(fromRack && Object.keys(pedalInputs(to.type)).length)) { toast('That one has no input. Wires go into pedals (🚪 🎚 🗜 🧱) or destinations (🎧 ⏺).'); return; }
    if (!fromRack && toRack) { toast('Rack blocks only take wires from other Rack blocks.'); return; }
    if (reaches(to.id, n.id)) { toast('That would make a loop, so it wasn\'t connected.'); return; }
    let rackSocket = null;
    if (fromRack) {
      // A Rack wire joins the same kind of socket: the nearest one of that kind on the block (or pedal) you drop on.
      const kind = RACK_OUT[n.type];
      const socks = Object.entries(socketsOf(to.type)).filter(([, k]) => k === kind).map(([slot]) => slot);
      if (!socks.length) { toast(`${TYPES[to.type].label} doesn't take ${RACK_KIND_WORD[kind] || 'that'}.`); return; }
      const localY = toWorld(ev.clientX, ev.clientY).y - to.y;
      rackSocket = socks.reduce((best, slot) => Math.abs(localY - socketY(to.type, slot)) < Math.abs(localY - socketY(to.type, best)) ? slot : best, socks[0]);
    }
    // Ducker: dropping on (or next to) the pink socket wires the trigger.
    let toPort = null;
    if (hasSide(to.type)) {
      const localY = toWorld(ev.clientX, ev.clientY).y - to.y;
      if (target.closest('.port.trig') || (!target.closest('.port.in') && localY > 38 && localY < 72)) toPort = 'side';
    }
    if (fromRack) toPort = rackSocket;
    if (S.graph.links.some(l => l.from === n.id && l.to === to.id && (l.toPort || null) === toPort && (l.fromPort || null) === fromPort)) return;
    const link = { id: uid(), from: n.id, to: to.id, gainDb: 0, muted: false, toPort, fromPort };
    S.graph.links.push(link);
    save();
    drawWires();
  };
  document.addEventListener('mousemove', move);
  document.addEventListener('mouseup', up);
  move(e);
}

// ---------- Side panel ----------

function openSide(kind, id) { side = { kind, id }; renderSide(); }
function closeSide() { side = null; $('#side').classList.add('hidden'); $('#side-backdrop').classList.add('hidden'); }

function renderSide() {
  if (!side) return closeSide();
  const body = $('#side-body');
  body.innerHTML = '';
  $('#side').classList.remove('hidden');
  // "In the middle" setting: the panel becomes a window over a dimmed board.
  // Settings and Scenes always open in the middle; other panels follow the "middle" option.
  const middle = !!S.panelsInMiddle || side.kind === 'settings' || side.kind === 'scenes';
  $('#side').classList.toggle('popup', middle);
  $('#side-backdrop').classList.toggle('hidden', !middle);
  $('#side').classList.toggle('wide', side.kind === 'settings');
  if (side.kind === 'fx') {
    const n = nodeById(side.id);
    if (!n) return closeSide();
    $('#side-title').textContent = `${n.name} · ${n.type === 'soundboard' ? 'Sounds' : 'Settings'}`;
    renderFx(body, n);
  } else if (side.kind === 'link') {
    const l = linkById(side.id);
    if (!l) return closeSide();
    $('#side-title').textContent = 'Wire';
    renderLink(body, l);
  } else if (side.kind === 'scenes') {
    $('#side-title').textContent = 'Scenes';
    renderSceneList(body);
  } else {
    $('#side-title').textContent = 'Settings';
    renderSettings(body);
  }
}

function slider(label, obj, key, min, max, step, fmt = v => v, onchange) {
  const val = el('span', { class: 'val' }, fmt(obj[key]));
  const inp = el('input', {
    type: 'range', min, max, step, value: obj[key],
    oninput: e => { obj[key] = +e.target.value; val.textContent = fmt(obj[key]); save(); onchange && onchange(); },
  });
  return el('div', { class: 'field' }, el('label', {}, label), inp, val);
}
function check(label, obj, key, onchange) {
  return el('label', { class: 'check' },
    el('input', { type: 'checkbox', checked: !!obj[key], onchange: e => { obj[key] = e.target.checked; save(); onchange && onchange(); } }),
    label);
}
function section(title, obj, key, ...kids) {
  const h = el('h4', {});
  if (obj) h.append(el('input', { type: 'checkbox', checked: !!obj[key], title: 'On/off', onchange: e => { obj[key] = e.target.checked; save(); renderNodes(); } }));
  h.append(el('span', { class: 'grow' }, title));
  return el('div', { class: 'section' }, h, ...kids);
}

/** Settings for a Rack block: a key or interval for triggers, a target for actions that need one. */
function renderRackSide(body, n) {
  if (n.type === 'rack-key') {
    const keys = el('input', { type: 'text', readonly: true, value: n.rackKeys || '', title: 'Click, then press the keys', placeholder: 'Click, then press keys' });
    keys.addEventListener('keydown', e => {
      e.preventDefault();
      if (e.key === 'Escape') { keys.blur(); return; }
      const c = comboFromEvent(e);
      if (c) { n.rackKeys = c; keys.value = c; save(); renderNodes(); }
    });
    body.append(el('div', { class: 'field wide' }, el('label', {}, 'Key'), keys));
  } else if (n.type === 'rack-timer') {
    body.append(el('div', { class: 'field wide' }, el('label', {}, 'Every (seconds)'),
      el('input', { type: 'number', min: 0.5, step: 0.5, value: n.rackSeconds || 10,
        onchange: e => { n.rackSeconds = Math.max(0.5, +e.target.value || 10); save(); renderNodes(); } })));
  } else if (n.type === 'rack-delay') {
    body.append(el('div', { class: 'field wide' }, el('label', {}, 'Wait (seconds)'),
      el('input', { type: 'number', min: 0, step: 0.5, value: n.rackSeconds ?? 1,
        onchange: e => { n.rackSeconds = Math.max(0, +e.target.value || 0); save(); renderNodes(); } })));
  } else if (n.type === 'rack-repeat') {
    body.append(el('div', { class: 'field wide' }, el('label', {}, 'Times'),
      el('input', { type: 'number', min: 1, step: 1, value: n.rackValue || 3,
        onchange: e => { n.rackValue = Math.max(1, Math.round(+e.target.value) || 1); save(); renderNodes(); } })));
    body.append(el('div', { class: 'field wide' }, el('label', {}, 'Gap (seconds)'),
      el('input', { type: 'number', min: 0.5, step: 0.5, value: n.rackSeconds || 1,
        onchange: e => { n.rackSeconds = Math.max(0.5, +e.target.value || 1); save(); renderNodes(); } })));
  } else if (n.type === 'rack-number') {
    body.append(el('div', { class: 'field wide' }, el('label', {}, 'Value'),
      el('input', { type: 'number', step: 'any', value: n.rackValue ?? 0,
        onchange: e => { n.rackValue = +e.target.value || 0; save(); renderNodes(); } })));
  } else if (n.type === 'rack-compare') {
    body.append(el('div', { class: 'field wide' }, el('label', {}, 'Compare A with B'),
      el('select', { onchange: e => { n.rackOp = e.target.value; save(); renderNodes(); } },
        ...RACK_OPS.map(([v, sym]) => el('option', { value: v, selected: (n.rackOp || 'gt') === v }, `A ${sym} B`)))));
  } else if (n.type === 'rack-setslider' || n.type === 'rack-pedalon') {
    // Set slider works on Slider pedals; Pedal is on? works on any pedal.
    const targets = (S.graph.nodes || []).filter(x => n.type === 'rack-setslider' ? x.type === 'fader' : (TYPES[x.type] || {}).kind === 'fx');
    body.append(el('div', { class: 'field wide' }, el('label', {}, n.type === 'rack-setslider' ? 'Slider' : 'Pedal'),
      el('select', { onchange: e => { n.rackTarget = e.target.value || null; save(); renderNodes(); } },
        el('option', { value: '' }, '— pick one —'),
        ...targets.map(t => el('option', { value: t.id, selected: t.id === n.rackTarget }, t.name)))));
  } else if (TARGETED.includes(RACK_ACTION_OF[n.type])) {
    const targets = actionTargets(RACK_ACTION_OF[n.type]);
    body.append(el('div', { class: 'field wide' }, el('label', {}, 'To'),
      el('select', { onchange: e => { n.rackTarget = e.target.value || null; save(); renderNodes(); } },
        el('option', { value: '' }, '— pick one —'),
        ...targets.map(t => el('option', { value: t.id, selected: t.id === n.rackTarget }, t.name)))));
  }
  body.append(el('div', { class: 'note' }, 'Wires: a trigger starts a chain (white). Gates and actions take the chain. Orange carries true/false, blue carries numbers.'));
}

function renderFx(body, n) {
  if (isRack(n.type)) { renderRackSide(body, n); return; }
  const f = n.fx;
  if (n.type === 'soundboard') { renderSoundboardSide(body, n); return; }
  body.append(el('label', { class: 'check' },
    el('input', { type: 'checkbox', checked: !n.bypass, onchange: e => { n.bypass = !e.target.checked; save(); refreshNode(n.id); } }),
    'Pedal on (untick to bypass)'));
  if (n.type === 'switch' || n.type === 'fader') body.lastChild.remove(); // these are the on/off control themselves

  if (n.type === 'gate') {
    const g = f.gate;
    body.append(section('Noise gate', null, null,
      expertToggle(n, g, 'Noise gate'),
      ...(g.expert ? gateExpertSide(n).slice(0, 1) : []),
      el('div', { class: 'note' }, 'Silences quiet background noise (fans, keyboard) between words. Put it first in the chain.'),
      slider('Threshold', g, 'thresholdDb', -80, 0, 1, fmtDb),
      slider('Attack', g, 'attackMs', 0.1, 50, 0.1, fmtMs),
      slider('Hold', g, 'holdMs', 0, 1000, 10, fmtMs),
      slider('Release', g, 'releaseMs', 5, 2000, 5, fmtMs),
      slider('Closed level', g, 'rangeDb', -80, 0, 1, v => v <= -80 ? 'silent' : fmtDb(v)),
      ...(g.expert ? [el('h5', { class: 'xsub' }, 'Expert'), ...gateExpertSide(n).slice(1)] : [])));
  }

  if (n.type === 'eq') {
    const eq = f.eq;
    const bands = el('div', {});
    eq.bands.forEach(b => {
      const isPass = b.type === 'highpass' || b.type === 'lowpass';
      const gv = el('span', { class: 'val' }, isPass ? '' : fmtDb(b.gainDb));
      bands.append(el('div', { class: 'band' },
        el('label', { class: 'check', style: 'margin:0' },
          el('input', { type: 'checkbox', checked: b.enabled, onchange: e => { b.enabled = e.target.checked; save(); } }),
          BAND_TYPES[b.type] || b.type),
        isPass
          ? el('span', { class: 'note', style: 'margin:0' }, b.type === 'highpass' ? 'Removes rumble below' : 'Removes hiss above')
          : el('input', { type: 'range', min: -15, max: 15, step: 0.5, value: b.gainDb, title: 'Double-click for 0 dB',
              oninput: e => { b.gainDb = +e.target.value; gv.textContent = fmtDb(b.gainDb); save(); },
              ondblclick: e => { b.gainDb = 0; e.target.value = 0; gv.textContent = fmtDb(0); save(); refreshNode(n.id); } }),
        gv,
        el('span', { class: 'note', style: 'margin:0' }, 'Freq / Q'),
        el('span', {},
          el('input', { type: 'number', min: 10, max: 20000, step: 1, value: Math.round(b.freq), title: 'Frequency (Hz)',
            onchange: e => { b.freq = Math.min(20000, Math.max(10, +e.target.value || 1000)); save(); } }),
          ' ',
          el('input', { type: 'number', min: 0.1, max: 20, step: 0.1, value: b.q, title: 'Width (Q)',
            onchange: e => { b.q = Math.min(20, Math.max(0.1, +e.target.value || 1)); save(); } })),
        el('span', { class: 'val' }, fmtHz(b.freq))));
    });
    body.append(section('Equalizer', null, null,
      expertToggle(n, eq, 'Equalizer'),
      ...(eq.expert ? eqExpertSide(n) : [
      el('div', { class: 'note' }, 'Shape the tone. Low cut at 80 Hz is great for mics.'),
      bands]),
      el('button', { class: 'btn small', onclick: () => { eq.bands = defaultBands(); save(); renderSide(); refreshNode(n.id); } }, 'Reset EQ')));
  }

  if (n.type === 'compressor') {
    const c = f.compressor;
    body.append(section('Compressor', null, null,
      expertToggle(n, c, 'Compressor'),
      ...(c.expert ? compExpertSide(n).slice(0, 1) : []),
      el('div', { class: 'note' }, 'Evens out volume: loud parts get turned down. Raise Makeup to bring the level back up.'),
      slider('Threshold', c, 'thresholdDb', -60, 0, 1, fmtDb),
      slider('Ratio', c, 'ratio', 1, 20, 0.5, fmtRatio),
      slider('Attack', c, 'attackMs', 0.1, 100, 0.1, fmtMs),
      slider('Release', c, 'releaseMs', 10, 2000, 10, fmtMs),
      slider('Makeup', c, 'makeupDb', 0, 24, 0.5, fmtDb),
      ...(c.expert ? [el('h5', { class: 'xsub' }, 'Expert'), ...compExpertSide(n).slice(1)] : [])));
  }

  if (n.type === 'denoise') {
    const d = f.denoise;
    d.engine = d.engine === 'socketai' ? 'ssns1' : (d.engine || 'basic');
    if (d.aiReductionDb === undefined) d.aiReductionDb = -60;
    const engines = [
      ['basic', 'Basic', false],
      ['nsnet2', 'NSNet2', false],
      ['ssns2', 'SSNS-2', false],
      ['ssns1', 'SSNS-1', false],
    ];
    const pick = el('select', { title: 'Which noise remover this pedal uses', onchange: e => {
      d.engine = e.target.value; save(); refreshNode(n.id); renderSide();
    } }, ...engines.map(([v, label, off]) => el('option', { value: v, selected: v === d.engine, disabled: off }, label)));
    const parts = [el('div', { class: 'field' }, el('label', {}, 'Engine'), pick, el('span'))];
    if (AI_ENGINES[d.engine]) parts.push(
      el('div', { class: 'note' }, 'AI noise removal: it has learned what voices sound like, so it removes anything else, including keyboards, clicks, barking and fans. Uses more of your processor than Basic. Adds about 30 ms of delay (fine for voice chat).'),
      el('div', { class: 'echo-live denoise-live', 'data-denoise': n.id }, 'Starting the AI…'),
      slider('Max cut', d, 'aiReductionDb', -80, -3, 1, fmtDb),
      el('div', { class: 'note' }, 'If your voice sounds thin or choppy, make Max cut smaller (closer to 0). Don\'t stack it with Discord\'s Krisp.'),
      el('div', { class: 'note small' }, d.engine === 'ssns2'
        ? 'SSNS-2 is SoundSocket\'s own AI noise model: keeps more of your voice than NSNet2 while removing about as much noise. A third of NSNet2\'s size, so it uses less of your processor.'
        : d.engine === 'ssns1'
        ? 'SSNS-1 is SoundSocket\'s own first AI noise model: removes the most noise of the AI engines, but can make voices a little thinner. Try SSNS-2 if you sound thin.'
        : 'NSNet2 is Microsoft\'s noise suppression model (DNS Challenge), used under CC BY 4.0. SoundSocket runs it with its own code.'));
    else parts.push(
      el('div', { class: 'note' }, 'Learns what your steady background noise sounds like (fans, hiss, hum) and turns it down. Give it a second or two of quiet to learn. Put it before a gate or compressor. Adds about 5 ms of delay.'),
      slider('Amount', d, 'amount', 0, 2, 0.05, fmtPct),
      slider('Max cut', d, 'reductionDb', -40, -3, 1, fmtDb),
      el('div', { class: 'note' }, 'If your voice sounds watery or robotic, lower Amount or make Max cut smaller (closer to 0).'));
    body.append(section('Noise suppression', null, null, ...parts));
  }

  if (n.type === 'ducker') {
    const d = f.ducker;
    body.append(section('Ducker', null, null,
      el('div', { class: 'note' }, 'Turns the main input (music, game) down while the trigger (your mic) is loud. Main input: the orange socket at the top. Trigger: the pink socket below it.'),
      slider('Lower by', d, 'amountDb', -40, 0, 1, fmtDb),
      slider('Trigger at', d, 'thresholdDb', -70, -10, 1, fmtDb),
      slider('Fade down', d, 'attackMs', 1, 500, 1, fmtMs),
      slider('Hold', d, 'holdMs', 0, 3000, 10, fmtMs),
      slider('Fade up', d, 'releaseMs', 10, 5000, 10, fmtMs)));
  }

  if (n.type === 'echocancel') {
    const ec = f.echo;
    body.append(section('Echo canceller', null, null,
      el('div', { class: 'note' }, 'Stops friends hearing themselves when you use speakers. Wire your mic into the top (orange) socket, and whatever you send to your speakers (Discord, game, music) into the pink socket below it too. Then wire this pedal on toward Discord. It needs a few seconds of them talking to learn your room; moving the mic or speakers makes it learn again. Headphones don\'t need it.'),
      el('div', { class: 'field' }, el('label', {}, 'Longest echo'),
        el('select', { onchange: e => { ec.maxDelayMs = +e.target.value; save(); } },
          ...[[100, '100 ms (small room, close speakers)'], [250, '250 ms (most rooms)'], [500, '500 ms (Bluetooth speakers, big rooms)']]
            .map(([v, t]) => el('option', { value: v, selected: v === ec.maxDelayMs }, t))), el('span')),
      slider('Suppression', ec, 'suppression', 0, 1, 0.05, fmtPct),
      el('div', { class: 'note' }, 'Suppression turns down the echo that\'s left after the main filter. Higher removes more, but can make your voice sound a bit thinner while they\'re talking. Your mic comes out mono.')));
  }

  if (n.type === 'stereo') {
    const st = f.stereo;
    body.append(section('Stereo tools', null, null,
      el('div', { class: 'note' }, 'Fix a mic that only comes in on one side with "Left only" or "Right only".'),
      el('div', { class: 'field wide' }, el('label', {}, 'Mode'),
        el('select', { onchange: e => { st.mode = e.target.value; save(); } },
          ...Object.entries(STEREO_MODES).map(([k, v]) => el('option', { value: k, selected: k === st.mode }, v)))),
      slider('Pan', st, 'pan', -1, 1, 0.02, fmtPan),
      slider('Width', st, 'width', 0, 2, 0.05, fmtPct)));
  }

  if (n.type === 'delay') {
    const d = f.delay;
    body.append(section('Delay / Echo', null, null,
      el('div', { class: 'note' }, 'Echo: repeats the sound. Delay only: just makes the sound later, to line it up with video in OBS.'),
      slider('Time', d, 'timeMs', 1, 2000, 1, v => Math.round(v) + ' ms'),
      slider('Feedback', d, 'feedback', 0, 0.95, 0.01, fmtPct),
      slider('Echo level', d, 'mix', 0, 1, 0.01, fmtPct),
      check('Delay only (no echo, for syncing)', d, 'delayOnly')));
  }

  if (n.type === 'reverb') {
    const r = f.reverb;
    body.append(section('Reverb', null, null,
      el('div', { class: 'note' }, 'Makes it sound like a room. Small Room + low Mix = natural; big Room + high Mix = cathedral.'),
      slider('Room size', r, 'roomSize', 0, 1, 0.01, fmtPct),
      slider('Damping', r, 'damping', 0, 1, 0.01, fmtPct),
      slider('Mix', r, 'mix', 0, 1, 0.01, fmtPct),
      slider('Width', r, 'width', 0, 1, 0.01, fmtPct)));
  }

  if (n.type === 'deesser') {
    const d = f.deEsser;
    body.append(section('De-esser', null, null,
      el('div', { class: 'note' }, 'Turns your voice down for a moment when harsh "sss" sounds get loud. Lower Threshold = acts more often.'),
      slider('Frequency', d, 'freqHz', 2000, 12000, 100, fmtHz),
      slider('Threshold', d, 'thresholdDb', -60, 0, 1, fmtDb),
      slider('Max cut', d, 'amountDb', -24, 0, 1, fmtDb)));
  }

  if (n.type === 'pitch') {
    const p = f.pitch;
    body.append(section('Voice changer', null, null,
      el('div', { class: 'note' }, 'Raises or lowers your pitch. 12 steps = one octave. Robot adds a metallic buzz.'),
      el('div', { class: 'preset-row' }, ...PITCH_PRESETS.map(([name, st, robot]) =>
        el('button', { class: 'btn small', onclick: () => { p.semitones = st; p.robot = robot; save(); renderSide(); refreshNode(n.id); } }, name))),
      slider('Pitch', p, 'semitones', -12, 12, 1, fmtSemi),
      slider('Mix', p, 'mix', 0, 1, 0.01, fmtPct),
      check('Robot voice', p, 'robot')));
  }

  if (n.type === 'leveler') {
    const l = f.leveler;
    body.append(section('Auto-gain', null, null,
      el('div', { class: 'note' }, 'Slowly turns quiet audio up and loud audio down toward the Target, so you don\'t have to ride the volume. It doesn\'t boost silence.'),
      slider('Target', l, 'targetDb', -30, -6, 1, fmtDb),
      slider('Max boost', l, 'maxBoostDb', 0, 24, 1, fmtDb),
      slider('Speed', l, 'speedMs', 100, 5000, 50, v => v < 1000 ? Math.round(v) + ' ms' : (v / 1000).toFixed(1) + ' s')));
  }

  if (n.type === 'modulation') {
    const m = f.modulation;
    body.append(section('Chorus / Flanger / Phaser', null, null,
      el('div', { class: 'field wide' }, el('label', {}, 'Type'), modeSelect(n, m, 'mode', MOD_MODES, () => renderSide())),
      el('div', { class: 'note' }, m.mode === 'chorus' ? 'Chorus: sounds like several voices at once.'
        : m.mode === 'flanger' ? 'Flanger: the jet-plane "whoosh". Feedback makes it stronger.'
        : 'Phaser: a smooth, sweeping swirl. Feedback makes it stronger.'),
      slider('Speed', m, 'rateHz', 0.05, 5, 0.05, v => (+v).toFixed(2) + ' Hz'),
      slider('Depth', m, 'depth', 0, 1, 0.01, fmtPct),
      slider('Mix', m, 'mix', 0, 1, 0.01, fmtPct),
      m.mode !== 'chorus' ? slider('Feedback', m, 'feedback', 0, 0.9, 0.01, fmtPct) : null));
  }

  if (n.type === 'distortion') {
    const d = f.distortion;
    const crush = d.mode === 'bitcrush';
    body.append(section('Distortion', null, null,
      el('div', { class: 'field wide' }, el('label', {}, 'Type'), modeSelect(n, d, 'mode', DIST_MODES, () => { renderSide(); refreshNode(n.id); })),
      crush ? slider('Bits', d, 'bits', 2, 16, 1, v => Math.round(v) + ' bit') : slider('Drive', d, 'driveDb', 0, 40, 1, fmtDb),
      crush ? slider('Downsample', d, 'downsample', 1, 32, 1, v => '÷' + Math.round(v)) : slider('Tone', d, 'toneHz', 500, 20000, 100, fmtHz),
      slider('Level', d, 'levelDb', -24, 6, 0.5, fmtDb),
      slider('Mix', d, 'mix', 0, 1, 0.01, fmtPct)));
  }

  if (n.type === 'gain') {
    const g = f.gain;
    body.append(section('Gain / Mixer', null, null,
      el('div', { class: 'note' }, 'A volume knob. Wire several sources into it to mix them, and use each wire\'s volume as a fader.'),
      slider('Gain', g, 'gainDb', -40, 24, 0.5, fmtDb),
      check('Flip phase (fixes some mics that cancel out)', g, 'invertPhase')));
  }

  if (n.type === 'switch') {
    const w = f.switch;
    body.append(section('Switch', null, null,
      el('div', { class: 'note' }, (w.mode || 'toggle') === 'toggle'
        ? 'Audio passes through while it\'s ON. One press of the hotkey turns it OFF (silent), the next press turns it back ON. It fades quickly, so there\'s no click.'
        : w.mode === 'flipflop' ? 'Flip/flop: two outputs on the right (1 and 2). The sound goes to one of them; each press of the hotkey swaps it to the other, with a quick fade. Wire Out 1 and Out 2 to different places (e.g. headphones and speakers).'
        : w.mode === 'hold-talk' ? 'Push-to-talk: silent until you hold the hotkey down. Let go and it goes quiet again.'
        : 'Push-to-mute: audio passes through, except while you hold the hotkey down.'),
      el('div', { class: 'field wide' }, el('label', {}, 'Mode'), switchModeSelect(n)),
      w.mode === 'flipflop'
        ? check('Send to Out 1 (untick for Out 2)', w, 'on', () => { refreshNode(n.id); drawWires(); })
        : check('On (audio passes through)', w, 'on', () => refreshNode(n.id)),
      slider('Fade time', w, 'fadeMs', 1, 500, 1, fmtMs),
      hotkeyField('Hotkey', SWITCH_ACTION[w.mode || 'toggle'], n)));
  }

  if (n.type === 'fader') {
    const fd = f.fader;
    body.append(section('Slider', null, null,
      el('div', { class: 'note' }, 'A volume fader from 0% to 100%. The Up/Down hotkeys move it one step; Silent/back jumps to 0% and back to where it was. It glides smoothly between levels.'),
      slider('Level', fd, 'level', 0, 1, 0.01, fmtPct),
      slider('Step per press', fd, 'step', 0.01, 0.5, 0.01, fmtPct),
      slider('Glide time', fd, 'glideMs', 1, 2000, 1, fmtMs),
      hotkeyField('Up', 'faderup', n),
      hotkeyField('Down', 'faderdown', n),
      hotkeyField('Silent/back', 'switch', n)));
  }

  if (n.type === 'spectrum') {
    body.append(section('Spectrum analyzer', null, null,
      el('div', { class: 'note' }, 'Shows how loud each frequency is, from deep bass on the left to treble on the right. Handy for setting the EQ. Audio passes through unchanged.')));
  }

  if (n.type === 'limiter') {
    const l = f.limiter;
    body.append(section('Limiter', null, null,
      el('div', { class: 'note' }, 'A brick wall: nothing gets louder than the ceiling. Put it last, before an output, to stop clipping and ear-blasting.'),
      slider('Ceiling', l, 'ceilingDb', -24, 0, 0.5, fmtDb),
      slider('Release', l, 'releaseMs', 5, 1000, 5, fmtMs)));
  }
}

function renderLink(body, l) {
  const a = nodeById(l.from), b = nodeById(l.to);
  body.append(el('p', {}, `${a ? a.name : '?'} → ${b ? b.name : '?'}`));
  body.append(slider('Volume', l, 'gainDb', -60, 12, 0.5, fmtDb));
  body.append(check('Muted', l, 'muted', drawWires));
  body.append(el('div', { class: 'note' }, 'Tip: in Settings → Hotkeys you can add a key that mutes/unmutes this wire.'));
  body.append(el('div', { class: 'note' }, 'Tidy wires: double-click a wire to add a dot, then drag it. Drop a dot onto another wire\'s dot to bundle them: wires running between the same two points share one thick bus (double-click a bus to add a dot to all its wires). Double-click a dot to remove it.'));
  if (l.via && l.via.length)
    body.append(el('button', { class: 'btn', onclick: () => { l.via = null; save(); drawWires(); renderSide(); } }, `Straighten (remove ${l.via.length} dot${l.via.length > 1 ? 's' : ''}, leave any bus)`));
  body.append(el('button', { class: 'btn danger', onclick: () => removeLink(l.id) }, 'Delete wire'));
}

// ---------- Settings ----------

const KEY_NAMES = {
  Space: 'Space', ArrowUp: 'Up', ArrowDown: 'Down', ArrowLeft: 'Left', ArrowRight: 'Right',
  PageUp: 'PageUp', PageDown: 'PageDown', Home: 'Home', End: 'End', Insert: 'Insert', Delete: 'Delete',
  Minus: 'Minus', Equal: 'Equal', Comma: 'Comma', Period: 'Period', Slash: 'Slash', Semicolon: 'Semicolon',
  Quote: 'Quote', BracketLeft: 'BracketLeft', BracketRight: 'BracketRight', Backslash: 'Backslash', Backquote: 'Backquote',
  Pause: 'Pause', ScrollLock: 'ScrollLock', AudioVolumeMute: 'VolumeMute', AudioVolumeDown: 'VolumeDown', AudioVolumeUp: 'VolumeUp',
  MediaTrackNext: 'MediaNext', MediaTrackPrevious: 'MediaPrev', MediaStop: 'MediaStop', MediaPlayPause: 'MediaPlayPause',
  CapsLock: 'CapsLock', Tab: 'Tab', Enter: 'Enter', Backspace: 'Backspace', NumpadEnter: 'Enter',
  NumpadAdd: 'NumAdd', NumpadSubtract: 'NumSubtract', NumpadMultiply: 'NumMultiply', NumpadDivide: 'NumDivide', NumpadDecimal: 'NumDecimal',
};
function comboFromEvent(e) {
  let key = null;
  if (/^Key[A-Z]$/.test(e.code)) key = e.code.slice(3);
  else if (/^Digit[0-9]$/.test(e.code)) key = e.code.slice(5);
  else if (/^F([1-9]|1[0-9]|2[0-4])$/.test(e.code)) key = e.code;
  else if (/^Numpad[0-9]$/.test(e.code)) key = 'Num' + e.code.slice(6);
  else if (KEY_NAMES[e.code]) key = KEY_NAMES[e.code];
  if (!key) return null;
  const parts = [];
  if (e.ctrlKey) parts.push('Ctrl');
  if (e.altKey) parts.push('Alt');
  if (e.shiftKey) parts.push('Shift');
  if (e.metaKey) parts.push('Win');
  parts.push(key);
  return parts.join('+');
}
function normCombo(s) {
  const p = (s || '').split('+').map(x => x.trim().toLowerCase()).filter(Boolean);
  const order = ['ctrl', 'alt', 'shift', 'win'];
  const mods = order.filter(m => p.includes(m) || (m === 'ctrl' && p.includes('control')) || (m === 'win' && (p.includes('meta') || p.includes('super'))));
  const keys = p.filter(x => !['ctrl', 'control', 'alt', 'shift', 'win', 'meta', 'super'].includes(x));
  return [...mods, ...keys].join('+');
}

const SET_PAGES = [['general', 'General'], ['devices', 'Audio devices'], ['hotkeys', 'Hotkeys'], ['looks', 'Looks'], ['updates', 'Updates'], ['about', 'About']];
let settingsPage = 'general';
function renderSettings(root) {
  // Each block goes to a page; `cur` is switched before each block below.
  const pages = Object.fromEntries(SET_PAGES.map(([id]) => [id, el('div', {})]));
  let cur = 'general';
  const body = { append: (...n) => pages[cur].append(...n) };
  body.append(section('Canvas', null, null,
    check('Snap pedals to the grid when dragging', S, 'snapToGrid'),
    check('Open Edit panels in the middle of the screen (instead of on the right)', S, 'panelsInMiddle', renderSide)));

  cur = 'hotkeys';
  body.append(midiSection());
  if (!midiInfo) refreshMidi(true);

  cur = 'about';
  body.append(section('Share & setup', null, null,
    el('div', { class: 'note' }, 'Save your whole board (pedals, wires, presets, hotkeys) to a .soundsocket file, and load a friend\'s. Devices are matched by name; anything not found uses the default. Soundboard sounds aren\'t included.'),
    el('div', { class: 'list-row' },
      el('button', { class: 'btn small', onclick: exportSetup }, '⬇ Export setup'),
      el('button', { class: 'btn small', onclick: importSetup }, '⬆ Import setup')),
    el('button', { class: 'btn small', onclick: () => {
      if (confirm('Run the setup wizard? It replaces what\'s on your board now (you can undo with Ctrl+Z).')) showWizard();
    } }, '🧭 Run setup wizard again')));

  cur = 'general';
  body.append(section('General', null, null,
    check('Start SoundSocket when I log in', S, 'autoStart'),
    check('…and keep the window closed (runs in the background)', S, 'startInBackground'),
    check('Check for updates when SoundSocket starts', S, 'checkUpdatesOnStart')));

  const monSel = el('select', { onchange: e => { S.monitorDeviceId = e.target.value || null; save(); } },
    el('option', { value: '' }, 'System default'),
    ...D.outputs.map(d => el('option', { value: d.id, selected: d.id === S.monitorDeviceId }, d.name)));
  cur = 'devices';
  body.append(section('Audio monitoring', S, 'monitorEnabled',
    el('div', { class: 'note' }, 'Lets you listen to any source (e.g. your own mic) in your headphones. Turn on "Monitor" on a node.'),
    el('div', { class: 'field wide' }, el('label', {}, 'Listen on'), monSel)));

  cur = 'general';
  body.append(section('Recording', null, null,
    el('div', { class: 'field wide' }, el('label', {}, 'Save to'),
      el('input', { type: 'text', value: S.recordingsFolder || '', placeholder: P ? P.recordings : '',
        onchange: e => { S.recordingsFolder = e.target.value.trim() || null; save(); } })),
    el('button', { class: 'btn small', onclick: () => api('/recordings/open', 'POST') }, 'Open recordings folder')));

  cur = 'hotkeys';
  // Hotkeys
  const hk = el('div', {});
  const targets = actionTargets;
  S.hotkeys.forEach((b, i) => {
    const keys = el('input', { type: 'text', value: b.keys, readonly: true, title: 'Click, then press the keys', placeholder: 'Click, then press keys' });
    keys.addEventListener('keydown', e => {
      e.preventDefault();
      if (e.key === 'Escape') { keys.blur(); return; }
      const c = comboFromEvent(e);
      if (c) { b.keys = c; keys.value = c; save(); }
    });
    const act = el('select', { onchange: e => { b.action = e.target.value; b.target = null; save(); renderSide(); } },
      ...Object.entries(ACTIONS).map(([k, v]) => el('option', { value: k, selected: k === b.action }, v)));
    const row = el('div', { class: 'hk' }, keys, act,
      el('button', { class: 'icon-btn', title: 'Remove', onclick: () => { S.hotkeys.splice(i, 1); save(); renderSide(); } }, '✕'));
    if (TARGETED.includes(b.action)) {
      row.append(el('select', { class: 'target', onchange: e => { b.target = e.target.value || null; save(); } },
        el('option', { value: '' }, '— pick one —'),
        ...targets(b.action).map(t => el('option', { value: t.id, selected: t.id === b.target }, t.name))));
    }
    hk.append(row);
  });
  body.append(section('Hotkeys', null, null,
    el('div', { class: 'note' }, ST && ST.hotkeysGlobal
      ? 'These work everywhere, even in games.'
      : 'These work while this window is focused. For system-wide keys, add a shortcut in your desktop\'s keyboard settings that runs: SoundSocket --action record   (or restart, mute <id>, …)'),
    hk,
    ...(ST ? ST.hotkeyProblems.map(p => el('div', { class: 'problem' }, p)) : []),
    ...(D.isWindows ? [el('div', { style: 'display:flex;align-items:center;gap:10px;flex-wrap:wrap;margin-top:8px' },
      check('Show a pop-up when a keybind or MIDI button does something', S, 'keybindNotifications'),
      el('button', { class: 'btn small', onclick: async () => toast((await api('/keypopup/test', 'POST')).message) }, 'Show me'))] : []),
    el('button', { class: 'btn small', onclick: () => { S.hotkeys.push({ keys: '', action: 'record', target: null }); save(); renderSide(); } }, '+ Add hotkey')));

  cur = 'devices';
  // VB-Cable (Windows)
  if (D.isWindows) {
    body.append(section('VB-Cable', null, null,
      el('div', { class: D.vbCable ? 'note' : 'problem' }, D.vbCable
        ? '✓ Installed. Add the 🔌 CABLE Input node from the left panel, and pick "CABLE Output" as your mic in Discord.'
        : 'Not installed (or your PC needs a restart after installing). It\'s how Discord hears SoundSocket.'),
      !D.vbCable && D.vbCablePackage
        ? el('button', { class: 'btn small accent', onclick: installVbCable }, 'Install VB-Cable') : null,
      el('div', { class: 'note' }, 'VB-Cable is a virtual audio cable made by VB-Audio. VB-CABLE is a donationware, all participations are welcome.'),
      el('button', { class: 'btn small', onclick: () => window.open('https://vb-cable.com', '_blank') }, 'vb-cable.com')));
  }

  // Discord mic plug-in (Windows)
  if (D.isWindows) {
    const rows = el('div', {});
    for (const m of PLUG.mics) {
      const state = m.installed ? (m.connected ? 'Installed · running' : 'Installed · idle (no app using the mic)') : 'Not installed';
      rows.append(el('div', { class: 'plug-row' },
        el('div', {}, m.name + (m.isDefault ? ' (default)' : ''), el('div', { class: `state ${m.installed ? 'on' : ''}` }, state)),
        el('button', { class: `btn small ${m.installed ? 'danger' : 'accent'}`, onclick: () => pluginAction(m.installed ? 'uninstall' : 'install', m) },
          m.installed ? 'Remove' : 'Install')));
    }
    const toggle = el('label', { class: 'check' },
      el('input', { type: 'checkbox', checked: pluginOn(), disabled: PLUG.installed.size > 0,
        onchange: e => { S.micPluginEnabled = e.target.checked; save(); renderNodes(); renderSide(); } }),
      'Use the mic plug-in (backup if VB-Cable doesn\'t work for you)');
    body.append(section('Mic plug-in (backup)', null, null, toggle,
      ...(pluginOn() ? [
        el('div', { class: 'note' }, 'Lets Discord hear SoundSocket through your real mic, without VB-Cable. Install it on the mic you use in Discord, then set a 🔌 Virtual mic node to "Plug-in on: <that mic>". When SoundSocket is closed, the mic works like normal.'),
        el('div', { class: 'note' }, 'Installing asks for admin once, and Windows sound restarts for a few seconds. "Audio enhancements" must be on for that mic. Remove it here before uninstalling SoundSocket.'),
        rows.childNodes.length ? rows : el('div', { class: 'note' }, 'No microphones found.'),
      ] : [])));
  }

  // Virtual devices
  if (D.supportsVirtualDevices) {
    const name = el('input', { type: 'text', placeholder: 'e.g. Game, Music, Chat' });
    body.append(section('Virtual devices', null, null,
      el('div', { class: 'note' }, 'Each one adds a "SoundSocket <name>" output (apps can play into it) and a "SoundSocket <name> Mic" input (Discord, OBS etc. can listen to it). Wire anything into the output to feed the mic.'),
      ...S.virtualDevices.map((v, i) => el('div', { class: 'list-row' }, el('span', {}, v),
        el('button', { class: 'icon-btn', title: 'Remove', onclick: () => { S.virtualDevices.splice(i, 1); saveAndReloadDevices(); } }, '✕'))),
      ...(ST ? ST.virtualDeviceProblems.map(p => el('div', { class: 'problem' }, p)) : []),
      el('div', { class: 'list-row' }, name, el('button', { class: 'btn small', onclick: () => {
        const v = name.value.trim();
        if (v && !S.virtualDevices.includes(v)) { S.virtualDevices.push(v); saveAndReloadDevices(); }
      } }, 'Add'))));
  } else {
    body.append(section('Virtual devices', null, null,
      el('div', { class: 'note' }, 'Windows needs a signed driver for brand-new devices, so SoundSocket uses VB-Cable (above) for that.')));
  }

  cur = 'looks';
  body.append(section('Looks', null, null,
    el('div', { class: 'note' }, 'Each scene has its own look: Classic, Basic, Windows, Hardware, Techno, or Custom. "Set as global" in the scenes panel gives every scene the same look.'),
    el('button', { class: 'btn small', onclick: () => openSide('scenes') }, 'Choose looks for scenes')));
  cur = 'updates';
  // Updates
  const u = ST ? ST.update : {};
  body.append(section('Updates', null, null,
    el('div', {}, `This version: ${u.current || '?'}`),
    el('div', {}, `Newest: ${u.latest || '—'}`),
    u.error ? el('div', { class: 'problem' }, u.error) : null,
    u.available && u.notes ? el('div', { class: 'notes' }, u.notes) : null,
    el('div', { class: 'list-row' },
      el('button', { class: 'btn small', onclick: checkForUpdates }, 'Check now'),
      u.available ? el('button', { class: 'btn small accent', onclick: applyUpdate }, `Update to ${u.latest}`) : null)));

  cur = 'about';
  body.append(section('About', null, null,
    el('div', { class: 'note' }, ST ? `Audio system: ${ST.platform}` : ''),
    P ? el('div', { class: 'note' }, `Settings: ${P.settings}`) : null,
    P ? el('div', { class: 'note' }, `Log: ${P.log}`) : null,
    el('button', { class: 'btn small', title: 'Opens the folder with soundsocket.log, handy when something goes wrong',
      onclick: () => api('/system/open-log', 'POST') }, 'Open log folder'),
    el('button', { class: 'btn small danger', onclick: async () => {
      if (!confirm('Quit SoundSocket? All audio routing stops.')) return;
      await api('/quit', 'POST');
      document.body.innerHTML = '<p style="padding:40px">SoundSocket has closed. You can close this window.</p>';
    } }, 'Quit SoundSocket')));

  const nav = el('nav', { class: 'set-nav' }, ...SET_PAGES.map(([id, label]) =>
    el('button', { class: id === settingsPage ? 'on' : '', onclick: () => { settingsPage = id; renderSide(); } }, label)));
  root.append(el('div', { class: 'set-wrap' }, nav, el('div', { class: 'set-pane' }, pages[settingsPage])));
}

async function saveAndReloadDevices() {
  clearTimeout(saveTimer);
  try { await putSettings(); } finally { savePending = false; } // (was left "pending" forever)
  await Promise.all([loadDevices(), pollState()]);
  renderNodes();
  renderSide();
}

// ---------- Updates ----------

async function checkForUpdates() {
  toast('Checking for updates…');
  let u;
  try { u = await api('/update/check'); } catch (e) { notify('Couldn\'t check for updates', e.message, [], 'warn'); return; }
  await pollState();
  if (side && side.kind === 'settings') renderSide();
  if (u.error) notify('Couldn\'t check for updates', u.error, [], 'warn');
  else if (u.available) tellUpdate(u.latest, true);
  else notify('You\'re up to date', `SoundSocket v${u.current} is the newest version.`, [], 'ok');
}

/**
 * One "Update available" card per version, whether the update was found by itself or by "Check now".
 * A manual check shows it again only if you closed the card.
 */
let updateCard = null, toldUpdateVersion = null;
function tellUpdate(version, manual) {
  if (updateCard && updateCard.isConnected && updateCard.dataset.version === version) return;
  if (!manual && toldUpdateVersion === version) return;
  toldUpdateVersion = version;
  updateCard = notify(`Update available: v${version}`, 'A new version of SoundSocket is ready.', [
    { label: 'Later' }, { label: 'Update now', primary: true, onClick: applyUpdate }]);
  updateCard.dataset.version = version;
}

async function applyUpdate() {
  if (!confirm(`Update SoundSocket to ${ST.update.latest}? Audio stops for a few seconds while it restarts.`)) return;
  toast('Downloading update…');
  const r = await api('/update/apply', 'POST').catch(e => ({ ok: false, error: e.message }));
  if (!r.ok) { toast(r.error || 'Update failed.'); return; }
  toast('Installing… SoundSocket will be back in a few seconds.');
  const old = ST.instance;
  const started = Date.now();
  const tick = async () => {
    try {
      const p = await api('/state');
      if (p.instance !== old) { location.reload(); return; } // a new SoundSocket is running
    } catch { /* restarting */ }
    if (Date.now() - started > 90000) { toast('SoundSocket didn\'t come back. Start it again from its folder.'); return; }
    setTimeout(tick, 1000);
  };
  setTimeout(tick, 2000);
}

// ---------- Polling ----------

let lastErrors = '', seenInstance = null, toldUpdateProblem = false;
async function pollState() {
  try {
    ST = await api('/state');
    document.body.dataset.skin = ST.skin || 'classic';
    applyCustomColors(ST.skin === 'custom' ? ST.customColors : null);
  } catch {
    $('#engine-pill').textContent = 'Not connected';
    $('#engine-pill').className = 'pill bad';
    return;
  }
  // SoundSocket restarted (e.g. after an update): reload so this window runs the new version's page.
  if (ST.instance) {
    if (seenInstance && ST.instance !== seenInstance) { location.reload(); return; }
    seenInstance = ST.instance;
  }
  if (ST.updateProblem && !toldUpdateProblem) {
    toldUpdateProblem = true;
    notify('The update didn\'t finish', ST.updateProblem, [
      { label: 'Later' },
      { label: 'Download the installer', primary: true, onClick: async () => toast((await api('/system/open-download', 'POST')).message) },
    ], 'warn');
  }
  $('#version').textContent = 'v' + ST.version;
  const errs = Object.keys(ST.engine.errors).length;
  const pill = $('#engine-pill');
  if (!ST.engine.running) { pill.textContent = 'Engine stopped'; pill.className = 'pill bad'; }
  else if (errs) { pill.textContent = `Running · ${errs} problem${errs > 1 ? 's' : ''}`; pill.className = 'pill warn'; }
  else { pill.textContent = 'Engine running'; pill.className = 'pill ok'; }

  $('#btn-record').classList.toggle('on', ST.engine.recording);
  // "Restart your PC" reminder banner (stays until the PC really restarts)
  const banner = $('#banner');
  const pending = ST.restartPending;
  banner.classList.toggle('hidden', !pending);
  $('.layout').classList.toggle('with-banner', !!pending);
  if (pending && banner.dataset.msg !== pending) {
    banner.dataset.msg = pending;
    banner.innerHTML = '';
    banner.append(el('span', {}, '⟳'), el('span', { class: 'grow' }, pending),
      el('button', { class: 'btn small accent', onclick: restartPcNow }, 'Restart now'));
  }

  // Tell people once when SoundSocket finds an update by itself
  if (ST.update.available) tellUpdate(ST.update.latest, false);

  const ub = $('#btn-update');
  ub.classList.toggle('hidden', !ST.update.available);
  ub.textContent = `Update to v${ST.update.latest}`;

  // Settings changed somewhere else (e.g. a hotkey muted something): reload them.
  if (knownRevision < 0) knownRevision = ST.revision;
  else if (ST.revision > knownRevision && !savePending) {
    knownRevision = ST.revision;
    S = await api('/settings');
    historyReset();
    renderNodes();
    if (side) renderSide();
  }

  const e = JSON.stringify(ST.engine.errors);
  if (e !== lastErrors) { lastErrors = e; renderNodes(); }
}

async function pollSpectrum() {
  // Minimized or hidden: nothing to draw, so don't ask (checks again in a second).
  if (document.hidden) { setTimeout(pollSpectrum, 1000); return; }
  try {
    if (S && S.graph.nodes.some(n => n.type === 'spectrum')) {
      const data = await api('/spectrum');
      for (const [id, bands] of Object.entries(data)) {
        const c = document.querySelector(`canvas[data-spectrum="${id}"]`);
        if (!c) continue;
        const g = c.getContext('2d');
        g.clearRect(0, 0, c.width, c.height);
        const w = c.width / bands.length;
        bands.forEach((db, i) => {
          const h = Math.max(0, Math.min(1, (db + 90) / 90)) * c.height;
          g.fillStyle = `hsl(${170 - i * 3}, 70%, 55%)`;
          g.fillRect(i * w + 1, c.height - h, w - 2, h);
        });
      }
    }
  } catch { /* ignore */ }
  setTimeout(pollSpectrum, 100);
}

async function pollMeters() {
  // Minimized or hidden: nothing to draw, so don't ask (checks again in a second).
  if (document.hidden) { setTimeout(pollMeters, 1000); return; }
  try {
    const m = await api('/meters');
    for (const [id, v] of Object.entries(m)) {
      const bar = document.querySelector(`[data-meter="${id}"]`);
      if (!bar) continue;
      const db = v > 0 ? 20 * Math.log10(v) : -100;
      bar.style.width = Math.max(0, Math.min(100, (db + 60) / 60 * 100)) + '%';
    }
  } catch { /* ignore */ }
  setTimeout(pollMeters, 100);
}

// Names for the virtual-mic node: VB-Cable's real device name when that's what it uses.
const DEFAULT_MICSEND_NAMES = new Set(['', 'Send to Discord mic', 'Virtual mic', 'SoundSocket Discord Mic']);
function micsendName(n) {
  if (!D.isWindows) return 'SoundSocket Discord Mic';
  if (n.deviceId === 'vbcable' && D.vbCableName) return D.vbCableName;
  return 'Virtual mic';
}
function refreshMicsendButton() {
  const bs = [...document.querySelectorAll('.add[data-type="micsend"]')];
  if (!bs.length) return;
  const title = D.isWindows ? (D.vbCableName || 'Virtual mic') : 'SoundSocket Discord Mic';
  const hint = D.isWindows
    ? (D.vbCableName ? 'VB-Cable: Discord picks "CABLE Output" as its mic' : 'Discord (or any app) hears this as a mic')
    : 'Discord picks "SoundSocket Discord Mic" as its mic';
  for (const b of bs) { b.innerHTML = ''; b.append(el('b', {}, '🔌 ' + title), el('small', {}, hint)); }
}

/** The mic plug-in is the backup option: shown only when switched on (or already installed somewhere). */
const pluginOn = () => !!S.micPluginEnabled || PLUG.installed.size > 0;

async function installVbCable() {
  if (!confirm('Install VB-Cable (by VB-Audio)?\n\nWindows will ask for admin. Restart your PC afterwards to finish.')) return;
  toast('Installing VB-Cable… approve the admin prompt.');
  try {
    const r = await api('/vbcable/install', 'POST');
    if (/wasn't|said no|isn't included/.test(r.message)) notify('VB-Cable', r.message, [], 'warn');
    else askRestart('VB-Cable needs your PC to restart before Discord can use it.');
  } catch (e) { toast('Failed: ' + e.message); }
  await loadDevices();
  renderNodes();
  if (side && side.kind === 'settings') renderSide();
}

// Mic plug-in status (Windows)
let PLUG = { mics: [], installed: new Set() };
async function loadPlugin() {
  try {
    const r = await api('/micplugin');
    PLUG = { mics: r.mics || [], installed: new Set((r.mics || []).filter(m => m.installed).map(m => m.deviceId)) };
  } catch { PLUG = { mics: [], installed: new Set() }; }
}
async function pluginAction(action, m) {
  const verb = action === 'install' ? 'Install the mic plug-in on' : 'Remove the mic plug-in from';
  if (!confirm(`${verb} "${m.name}"?\n\nWindows will ask for admin, and all sound stops for a few seconds while Windows audio restarts.`)) return;
  toast(action === 'install' ? 'Installing… approve the admin prompt.' : 'Removing… approve the admin prompt.');
  try {
    const r = await api('/micplugin/' + action, 'POST', { name: m.deviceId });
    toast(r.message);
  } catch (e) { toast('Failed: ' + e.message); }
  await loadPlugin();
  renderNodes();
  if (side && side.kind === 'settings') renderSide();
}

let lastDevices = '';
async function loadDevices() {
  D = await api('/devices');
  if (D.isWindows) await loadPlugin();
  // Don't grey these out silently: if app capture isn't possible, clicking explains why.
  for (const b of document.querySelectorAll('.add[data-type="app"], .add[data-type="discord"]')) b.classList.toggle('unsupported', !D.supportsAppCapture);
  refreshMicsendButton();
  checkCableDefaults();
  const sig = JSON.stringify(D) + JSON.stringify(PLUG.mics);
  const changed = sig !== lastDevices;
  lastDevices = sig;
  return changed;
}

// ---------- VB-Cable as Windows' default device ----------

const isCable = d => !!d && (/VB-Audio Virtual Cable/i.test(d.name) || /^CABLE (Input|Output)/i.test(d.name));
let cableWarned = '';
/**
 * Installing VB-Cable can make Windows send ALL sound into "CABLE Input" (so you hear nothing) and
 * use "CABLE Output" as the default mic (so a "default" mic node hears SoundSocket's own output).
 */
function checkCableDefaults() {
  if (!D.isWindows) return;
  const out = D.outputs.find(d => d.isDefault), mic = D.inputs.find(d => d.isDefault);
  const badOut = isCable(out), badMic = isCable(mic);
  const key = (badOut ? out.id : '') + '|' + (badMic ? mic.id : '');
  if ((!badOut && !badMic) || key === cableWarned) { if (!badOut && !badMic) cableWarned = ''; return; }
  cableWarned = key;
  const parts = [];
  if (badOut) parts.push('Windows is playing all sound into "CABLE Input", so you won\'t hear your PC. In Sound settings, set Output to your headphones or speakers.');
  if (badMic) parts.push('Windows\' default mic is "CABLE Output" (SoundSocket\'s own output). In Sound settings, set Input to your real microphone.');
  notify('Check your Windows sound devices', parts.join(' '), [
    { label: 'Later' },
    { label: 'Open Sound settings', primary: true, onClick: async () => toast((await api('/system/sound-settings', 'POST')).message) },
  ], 'warn');
}

// ---------- Targets for hotkeys and MIDI ----------

/** What an action can be pointed at (a node, a wire, a scene, a sound…). */
function actionTargets(action) {
  const named = list => list.map(n => ({ id: n.id, name: n.name }));
  const wires = () => S.graph.links.map(l => ({ id: l.id, name: `${(nodeById(l.from) || {}).name} → ${(nodeById(l.to) || {}).name}` }));
  switch (action) {
    case 'clip': return S.graph.nodes.filter(n => n.type === 'soundboard').flatMap(n => (n.clips || []).map(c => ({ id: `${n.id}/${c.id}`, name: `${n.name}: ${c.name}` })));
    case 'stopclips': return named(S.graph.nodes.filter(n => n.type === 'soundboard'));
    case 'replay': case 'playreplay': case 'stopreplay': return named(S.graph.nodes.filter(n => n.type === 'replay'));
    case 'ptt': case 'ptm': return named(S.graph.nodes.filter(n => n.type === 'switch'));
    case 'link': case 'linkvolume': return wires();
    case 'faderlevel': return named(S.graph.nodes.filter(n => n.type === 'fader'));
    case 'nodevolume': return named(S.graph.nodes.filter(n => TYPES[n.type] && (TYPES[n.type].kind === 'src' || TYPES[n.type].kind === 'dst')));
    case 'monitor': return named(S.graph.nodes.filter(n => hasOut(n.type)));
    case 'bypass': return named(S.graph.nodes.filter(n => (TYPES[n.type] || {}).kind === 'fx' && n.type !== 'switch' && n.type !== 'fader'));
    case 'switch': return named(S.graph.nodes.filter(n => n.type === 'switch' || n.type === 'fader'));
    case 'faderup': case 'faderdown': return named(S.graph.nodes.filter(n => n.type === 'fader'));
    default: return named(S.graph.nodes.filter(n => TYPES[n.type] && !isDecoration(n.type)));
  }
}

// ---------- Instant replay ----------

function replayControls(n) {
  const r = n.fx.replay || (n.fx.replay = { seconds: 60 });
  return el('div', {},
    el('div', { class: 'node-row' },
      el('label', { class: 'small-label' }, 'Keep last'),
      el('select', { class: 'small', onmousedown: e => e.stopPropagation(), onchange: e => { r.seconds = +e.target.value; save(); } },
        ...[15, 30, 60, 120, 300].map(v => el('option', { value: v, selected: v === r.seconds }, v < 60 ? `${v} seconds` : v === 60 ? '1 minute' : `${v / 60} minutes`)))),
    el('button', { class: 'bigswitch replay-save', title: 'Save the last few seconds as a .wav file', onclick: async e => {
      e.stopPropagation();
      const res = await api('/action', 'POST', { action: 'replay', target: n.id });
      if (res.message.startsWith('💾')) notify('Replay saved', res.message.replace(/^💾\s*/, ''), [
        { label: 'OK' }, { label: 'Open folder', primary: true, onClick: () => api('/recordings/open', 'POST') }], 'ok');
      else toast(res.message);
    } }, '💾 Save replay', el('small', {}, 'saves what you just heard')),
    hotkeyField('Hotkey', 'replay', n),
    el('button', { class: 'btn accent', style: 'width:100%;margin-top:8px', title: 'Grab what it has, trim it, and play it out of this node\'s socket',
      onmousedown: e => e.stopPropagation(), onclick: e => { e.stopPropagation(); openReplayEditor(n); } }, '✂ Edit & play out'),
    el('div', { class: 'note' }, 'Keeps the last few seconds in memory. 💾 saves them to your recordings folder. To play one back, wire the right socket to your headphones or Discord.'));
}

// ---------- MIDI controller ----------

const MIDI_KNOB_ACTIONS = { nodevolume: 'Volume of a node', linkvolume: 'Volume of a wire', faderlevel: 'Slider pedal level' };
let midiInfo = null, midiLearn = null; // learn: { mapping, seq }

function midiLabel(m) {
  if (m.number < 0) return 'Not set: press Learn';
  return `${m.kind === 'note' ? 'Pad/key' : 'CC'} ${m.number}${m.channel >= 0 ? ` · ch ${m.channel + 1}` : ''}`;
}

function midiSection() {
  const cfg = S.midi || (S.midi = { enabled: false, device: null, mappings: [] });
  const status = el('div', { class: 'note midi-status' }, midiInfo ? midiInfo.status : '');
  const devSel = el('select', { onchange: e => { cfg.device = e.target.value || null; save(); } },
    el('option', { value: '' }, 'First one found'),
    ...((midiInfo && midiInfo.devices) || []).map(d => el('option', { value: d, selected: d === cfg.device }, d)),
    ...(cfg.device && !(midiInfo && midiInfo.devices.includes(cfg.device)) ? [el('option', { value: cfg.device, selected: true }, `${cfg.device} (not plugged in)`)] : []));
  const rows = el('div', { class: 'midi-rows' });
  cfg.mappings.forEach((m, i) => {
    const learning = midiLearn && midiLearn.mapping === m;
    const actions = { ...(m.kind === 'note' ? {} : MIDI_KNOB_ACTIONS), ...ACTIONS };
    const knob = !!MIDI_KNOB_ACTIONS[m.action];
    const tSel = el('select', { onchange: e => { m.target = e.target.value || null; save(); } },
      el('option', { value: '' }, m.action === 'replay' ? 'All replays' : '— pick —'),
      ...actionTargets(m.action).map(t => el('option', { value: t.id, selected: t.id === m.target }, t.name)));
    rows.append(el('div', { class: `midi-row ${learning ? 'learning' : ''}` },
      el('button', { class: 'btn small learn', title: 'Click, then move the knob or press the pad', onclick: () => {
        midiLearn = learning ? null : { mapping: m, seq: midiInfo ? midiInfo.last.seq : 0 };
        renderSide();
      } }, learning ? '🎛 Move a knob or press a pad…' : midiLabel(m)),
      el('button', { class: 'icon-btn', title: 'Remove', onclick: () => { cfg.mappings.splice(i, 1); save(); renderSide(); } }, '✕'),
      el('select', { onchange: e => { m.action = e.target.value; m.target = null; save(); renderSide(); } },
        ...Object.entries(actions).map(([k, v]) => el('option', { value: k, selected: k === m.action }, v))),
      TARGETED.includes(m.action) || knob ? tSel : el('span')));
  });
  return section('MIDI controller', null, null,
    el('div', { class: 'note' }, 'Use a MIDI controller\'s knobs and faders for volumes, and its pads or buttons for any hotkey action. Push-to-talk follows the pad being held.'),
    check('Use a MIDI controller', cfg, 'enabled', () => { refreshMidi(true); }),
    ...(cfg.enabled ? [
      el('div', { class: 'field wide' }, el('label', {}, 'Controller'), devSel),
      status,
      rows,
      el('button', { class: 'btn small accent', onclick: () => {
        const m = { id: uid(), kind: 'cc', channel: -1, number: -1, action: 'nodevolume', target: null };
        cfg.mappings.push(m);
        midiLearn = { mapping: m, seq: midiInfo ? midiInfo.last.seq : 0 };
        save(); renderSide();
      } }, '+ Add a knob or button'),
    ] : []));
}

/** Keeps the device list/status fresh while Settings is open, and catches "Learn". */
async function refreshMidi(rerender) {
  try { midiInfo = await api('/midi'); } catch { return; }
  if (midiLearn && midiInfo.last.seq > midiLearn.seq) {
    const m = midiLearn.mapping, l = midiInfo.last;
    m.kind = l.kind; m.number = l.number; m.channel = l.channel;
    if (m.kind === 'note' && MIDI_KNOB_ACTIONS[m.action]) { m.action = 'mute'; m.target = null; } // pads can't be volume knobs
    midiLearn = null;
    save();
    toast(`Learned ${midiLabel(m)}.`);
    rerender = true;
  }
  if (rerender && side && side.kind === 'settings') renderSide();
  else { const st = document.querySelector('.midi-status'); if (st) st.textContent = midiInfo.status; }
}
setInterval(() => { if (side && side.kind === 'settings' && S && S.midi && S.midi.enabled) refreshMidi(false); }, 300);

// ---------- Switch modes ----------

/** Toggle / push-to-talk / push-to-mute. Moves the Switch's hotkey to the matching action. */
function switchModeSelect(n) {
  const w = n.fx.switch;
  return el('select', { class: 'small', title: 'How the hotkey works', onmousedown: e => e.stopPropagation(), onchange: e => {
    const old = SWITCH_ACTION[w.mode || 'toggle'];
    w.mode = e.target.value;
    const now = SWITCH_ACTION[w.mode];
    for (const h of S.hotkeys) if (h.target === n.id && h.action === old) h.action = now;
    w.on = w.mode !== 'hold-talk'; // push-to-talk starts silent (flip/flop starts on Out 1)
    if (w.mode !== 'flipflop') {
      // Out 2 is gone: its wires move to the normal output (dropping exact duplicates).
      for (const l of S.graph.links.filter(l => l.from === n.id && l.fromPort === 'out2')) {
        if (S.graph.links.some(o => o !== l && o.from === n.id && o.to === l.to && !o.fromPort && (o.toPort || null) === (l.toPort || null)))
          S.graph.links = S.graph.links.filter(o => o !== l);
        else l.fromPort = null;
      }
    }
    save(); refreshNode(n.id); drawWires(); syncSide(n);
  } }, ...Object.entries(SWITCH_MODES).map(([k, v]) => el('option', { value: k, selected: k === (w.mode || 'toggle') }, v)));
}
const heldKeys = new Map(); // in-window push-to-talk keys being held (code → binding)

// ---------- Group boxes ----------

/** A labelled box behind the pedals. Drag its title bar to move it and everything inside it. */
function groupEl(n, div) {
  div.classList.add('groupbox');
  div.style.width = (n.width || 440) + 'px';
  div.style.height = (n.height || 280) + 'px';
  const title = el('span', { class: 'node-title', title: 'Double-click to rename' }, n.name || 'Group');
  title.addEventListener('dblclick', () => {
    const v = prompt('Name this group', n.name);
    if (v !== null) { n.name = v.trim(); save(); renderNodes(); }
  });
  const head = el('div', { class: 'node-head' }, el('span', {}, '▭'), title,
    el('button', { class: 'icon-btn', title: 'Remove the box (what\'s inside stays)', onclick: e => { e.stopPropagation(); removeNode(n.id); } }, '✕'));
  head.addEventListener('mousedown', e => startGroupDrag(e, n, div));
  const grip = el('div', { class: 'grip', title: 'Drag to resize' });
  grip.addEventListener('mousedown', e => startGroupResize(e, n, div));
  div.append(head, grip);
  return div;
}

/** Nodes whose top-left corner is inside the group. */
function nodesInGroup(g) {
  const w = g.width || 440, h = g.height || 280;
  return S.graph.nodes.filter(o => o.type !== 'group' && o.x >= g.x && o.y >= g.y && o.x < g.x + w && o.y < g.y + h);
}

function startGroupDrag(e, g, div) {
  if (e.button !== 0 || e.target.closest('button')) return;
  e.preventDefault();
  e.stopPropagation();
  select('node', g.id);
  const gx = g.x, gy = g.y;
  let delta;
  const inside = nodesInGroup(g).map(o => ({ o, x: o.x, y: o.y, div: document.querySelector(`.node[data-id="${o.id}"]`) }));
  const move = ev => {
    const nx = snap(Math.max(0, Math.round(gx + delta(ev).x)));
    const ny = snap(Math.max(0, Math.round(gy + delta(ev).y)));
    const dx = nx - gx, dy = ny - gy;
    g.x = nx; g.y = ny;
    div.style.left = g.x + 'px'; div.style.top = g.y + 'px';
    for (const it of inside) {
      it.o.x = Math.max(0, it.x + dx); it.o.y = Math.max(0, it.y + dy);
      if (it.div) { it.div.style.left = it.o.x + 'px'; it.div.style.top = it.o.y + 'px'; }
    }
    drawWires();
  };
  const up = () => {
    document.removeEventListener('mousemove', move);
    document.removeEventListener('mouseup', up);
    endDrag();
    if (g.x !== gx || g.y !== gy) save();
  };
  delta = beginDrag(e, move);
  document.addEventListener('mousemove', move);
  document.addEventListener('mouseup', up);
}

function startGroupResize(e, g, div) {
  if (e.button !== 0) return;
  e.preventDefault();
  e.stopPropagation();
  const w0 = g.width || 440, h0 = g.height || 280;
  let delta;
  const move = ev => {
    g.width = Math.max(160, snap(Math.round(w0 + delta(ev).x)));
    g.height = Math.max(80, snap(Math.round(h0 + delta(ev).y)));
    div.style.width = g.width + 'px'; div.style.height = g.height + 'px';
  };
  const up = () => {
    document.removeEventListener('mousemove', move);
    document.removeEventListener('mouseup', up);
    endDrag();
    if (g.width !== w0 || g.height !== h0) save();
  };
  delta = beginDrag(e, move);
  document.addEventListener('mousemove', move);
  document.addEventListener('mouseup', up);
}

// ---------- Soundboard ----------

async function playClip(n, c) {
  try { const r = await api('/action', 'POST', { action: 'clip', target: `${n.id}/${c.id}` }); if (!r.message.startsWith('▶')) toast(r.message); }
  catch (e) { toast('Couldn\'t play: ' + e.message); }
}

/** The pads on the Soundboard node. */
function soundboardPads(n) {
  const clips = n.clips || [];
  const grid = el('div', { class: 'pads' });
  for (const c of clips)
    grid.append(el('button', { class: 'pad', title: `Play "${c.name}"`, onmousedown: e => e.stopPropagation(),
      onclick: e => { e.stopPropagation(); playClip(n, c); } }, c.name));
  if (!clips.length) grid.append(el('div', { class: 'note', style: 'margin:0;grid-column:1/-1' }, 'No sounds yet. Press + Add sound.'));
  return el('div', {}, grid, el('div', { class: 'node-row' },
    el('button', { class: 'toggle', onclick: e => { e.stopPropagation(); addSounds(n); } }, '+ Add sound'),
    el('button', { class: 'toggle', title: 'Stop every sound on this board', onclick: e => { e.stopPropagation(); api('/action', 'POST', { action: 'stopclips', target: n.id }); } }, '■ Stop'),
    el('button', { class: 'toggle', onclick: e => { e.stopPropagation(); select('node', n.id); openSide('fx', n.id); } }, 'Edit')));
}

function renderSoundboardSide(body, n) {
  const clips = n.clips || (n.clips = []);
  const list = el('div', {});
  clips.forEach((c, i) => {
    list.append(el('div', { class: 'clip-row' },
      el('div', { class: 'list-row' },
        el('button', { class: 'icon-btn', title: 'Play', onclick: () => playClip(n, c) }, '▶'),
        el('input', { type: 'text', value: c.name, onchange: e => { c.name = e.target.value.trim() || 'Sound'; save(); refreshNode(n.id); } }),
        el('button', { class: 'icon-btn', title: 'Remove this sound', onclick: () => {
          clips.splice(i, 1);
          S.hotkeys = S.hotkeys.filter(h => !(h.action === 'clip' && h.target === `${n.id}/${c.id}`));
          save(); refreshNode(n.id); renderSide();
        } }, '✕')),
      slider('Volume', c, 'volumeDb', -40, 12, 0.5, fmtDb),
      hotkeyField('Hotkey', 'clip', n, `${n.id}/${c.id}`, `${n.name}: ${c.name}`)));
  });
  body.append(section('Soundboard', null, null,
    el('div', { class: 'note' }, 'Wire this into your 🔌 virtual mic (so Discord hears it) and your headphones (so you hear it). Press a pad or its hotkey to play; pressing again restarts it. MP3, WAV, OGG and most other audio files work, up to about 2½ minutes each.'),
    list,
    el('div', { class: 'list-row' },
      el('button', { class: 'btn small accent', onclick: () => addSounds(n) }, '+ Add sound'),
      el('button', { class: 'btn small', onclick: () => api('/action', 'POST', { action: 'stopclips', target: n.id }) }, '■ Stop all')),
    hotkeyField('Stop all key', 'stopclips', n)));
}

/** Pick audio files; the browser decodes them, and SoundSocket stores them as 48 kHz WAV. */
function addSounds(n) {
  const input = el('input', { type: 'file', accept: 'audio/*,.mp3,.wav,.ogg,.flac,.m4a', multiple: true });
  input.onchange = async () => {
    for (const f of input.files) {
      toast(`Adding "${f.name}"…`);
      try {
        const wav = await fileToWav(f);
        const r = await fetch('/api/sounds', { method: 'POST', headers: { 'X-SoundSocket': '1', 'Content-Type': 'audio/wav' }, body: wav });
        if (!r.ok) throw new Error(await r.text());
        const { file } = await r.json();
        (n.clips || (n.clips = [])).push({ id: uid(), name: f.name.replace(/\.[^.]+$/, '').slice(0, 40), file, volumeDb: 0 });
        save();
        refreshNode(n.id);
        syncSide(n);
      } catch (e) { notify(`Couldn't add "${f.name}"`, e.message || 'That file couldn\'t be read as audio.', [], 'warn'); }
    }
  };
  input.click();
}

async function fileToWav(file) {
  const ctx = new AudioContext();
  let audio;
  try { audio = await ctx.decodeAudioData(await file.arrayBuffer()); } finally { ctx.close(); }
  if (audio.duration > 150) throw new Error('That sound is too long (2½ minutes max).');
  const rate = 48000, frames = Math.max(1, Math.ceil(audio.duration * rate));
  const off = new OfflineAudioContext(2, frames, rate); // resample to 48 kHz stereo
  const src = off.createBufferSource();
  src.buffer = audio;
  src.connect(off.destination);
  src.start();
  const out = await off.startRendering();
  const L = out.getChannelData(0), R = out.getChannelData(1);
  const buf = new ArrayBuffer(44 + frames * 4), v = new DataView(buf);
  const str = (o, t) => { for (let i = 0; i < t.length; i++) v.setUint8(o + i, t.charCodeAt(i)); };
  str(0, 'RIFF'); v.setUint32(4, 36 + frames * 4, true); str(8, 'WAVE');
  str(12, 'fmt '); v.setUint32(16, 16, true); v.setUint16(20, 1, true); v.setUint16(22, 2, true);
  v.setUint32(24, rate, true); v.setUint32(28, rate * 4, true); v.setUint16(32, 4, true); v.setUint16(34, 16, true);
  str(36, 'data'); v.setUint32(40, frames * 4, true);
  for (let i = 0, o = 44; i < frames; i++, o += 4) {
    v.setInt16(o, Math.round(clamp(L[i], -1, 1) * 32767), true);
    v.setInt16(o + 2, Math.round(clamp(R[i], -1, 1) * 32767), true);
  }
  return new Blob([buf], { type: 'audio/wav' });
}

function renderTopbar() {
  if (!S) return;
  const bar = $('#scenes');
  bar.innerHTML = '';
  // Scenes: each one is a whole setup. Only the one shown as running processes audio.
  for (const ws of (ST && ST.scenes) || []) {
    const running = ST.currentScene === ws.id;
    bar.append(el('button', { class: `scene scene-main ${running ? 'on' : ''}`, title: running ? `${ws.name} (running)` : `Run ${ws.name} instead`, onclick: async () => {
      if (running) return;
      const r = await api('/scene/switch', 'POST', { id: ws.id });
      toast(r.message);
      pollState();
    } }, ws.name));
  }
  if ((ST && ST.scenes || []).length)
    bar.append(el('button', { class: 'scene', title: 'Rename or delete scenes', onclick: () => side && side.kind === 'scenes' ? closeSide() : openSide('scenes') }, '⋯'));
  const m = $('#btn-muteall');
  m.classList.toggle('on', !!S.muteAll);
  m.textContent = S.muteAll ? '🔇 Unmute' : '🔇 Mute all';
  $('#btn-undo').disabled = !hist.undo.length && !hist.timer;
  $('#btn-redo').disabled = !hist.redo.length;
}

const LOOKS = [['classic', 'Classic'], ['basic', 'Basic'], ['windows', 'Windows'], ['hardware', 'Hardware'], ['techno', 'Techno'], ['custom', 'Custom']];
const COLOR_VARS = [['bg', 'Background', '--bg'], ['panel', 'Panels', '--panel'], ['panel2', 'Inner panels', '--panel-2'], ['line', 'Lines', '--line'], ['text', 'Text', '--text'], ['muted', 'Muted text', '--muted'], ['src', 'Source ports', '--src'], ['dst', 'Destination ports', '--dst'], ['accent', 'Accent', '--accent'], ['danger', 'Danger', '--danger'], ['ok', 'OK', '--ok']];

/** Puts custom colors on the page (null clears them back to the look's own colors). */
function applyCustomColors(c) {
  COLOR_VARS.forEach(([k, , v]) => {
    if (c && c[k]) document.body.style.setProperty(v, c[k]); else document.body.style.removeProperty(v);
  });
}
function normHex(v) {
  v = (v || '').trim();
  if (/^#[0-9a-f]{6}$/i.test(v)) return v.toLowerCase();
  if (/^#[0-9a-f]{3}$/i.test(v)) return ('#' + [...v.slice(1)].map(c => c + c).join('')).toLowerCase();
  return '#000000';
}
/** Classic colors, read from :root, used when a scene has no custom color yet. */
function classicColors() {
  const cs = getComputedStyle(document.documentElement);
  return Object.fromEntries(COLOR_VARS.map(([k, , v]) => [k, normHex(cs.getPropertyValue(v))]));
}

// Color math: hex <-> rgb <-> hsv (h 0-360, s and v 0-1)
function hexToRgb(h) { return [1, 3, 5].map(i => parseInt(h.substr(i, 2), 16)); }
function rgbToHex(r, g, b) { return '#' + [r, g, b].map(v => Math.round(v).toString(16).padStart(2, '0')).join(''); }
function rgbToHsv(r, g, b) {
  r /= 255; g /= 255; b /= 255;
  const max = Math.max(r, g, b), d = max - Math.min(r, g, b);
  let h = 0;
  if (d) {
    if (max === r) h = ((g - b) / d) % 6;
    else if (max === g) h = (b - r) / d + 2;
    else h = (r - g) / d + 4;
    h = (h * 60 + 360) % 360;
  }
  return [h, max ? d / max : 0, max];
}
function hsvToRgb(h, s, v) {
  const c = v * s, x = c * (1 - Math.abs((h / 60) % 2 - 1)), m = v - c;
  const sector = [[c, x, 0], [x, c, 0], [0, c, x], [0, x, c], [x, 0, c], [c, 0, x]][Math.floor(h / 60) % 6];
  return sector.map(t => (t + m) * 255);
}

/** The Custom editor: one row per color, the open row shows an HSV picker and an eyedropper. */
const customUI = { active: 'bg' };
function customEditor(ws) {
  const live = !!ST && ST.currentScene === ws.id;
  const colors = Object.assign(classicColors(), ws.colors || {});
  const wrap = el('div', { class: 'custom-editor' });
  let timer = null;
  const save = () => {
    clearTimeout(timer);
    timer = setTimeout(() => api('/scene/skin', 'POST', { id: ws.id, skin: 'custom', global: false, colors }), 350);
  };
  const setColor = (k, hex) => {
    colors[k] = hex;
    if (live) applyCustomColors(colors);
    save();
    refresh();
  };

  function refresh() {
    wrap.replaceChildren();
    COLOR_VARS.forEach(([k, label]) => {
      const open = customUI.active === k;
      const row = el('div', { class: 'crow' + (open ? ' on' : '') },
        el('button', { class: 'cswatch', title: label, onclick: () => { customUI.active = k; refresh(); } }),
        el('span', { class: 'clabel' }, label),
        el('input', { type: 'text', class: 'chex', value: colors[k], maxlength: 7, onchange: e => {
          const v = e.target.value.trim();
          if (/^#?[0-9a-f]{6}$/i.test(v)) setColor(k, normHex(v.startsWith('#') ? v : '#' + v));
          else refresh();
        } }));
      row.querySelector('.cswatch').style.background = colors[k];
      wrap.append(row);
      if (open) wrap.append(picker(k));
    });
    wrap.append(el('div', { class: 'note' }, live
      ? 'Changes show on the running scene as you pick.'
      : 'Run this scene to see the colors live. Changes are saved either way.'));
  }

  function picker(k) {
    const [h, s, v] = rgbToHsv(...hexToRgb(colors[k]));
    const box = el('div', { class: 'picker' });
    const sv = el('div', { class: 'sv' });
    const dot = el('div', { class: 'sv-dot' });
    sv.append(dot);
    const hue = el('input', { type: 'range', min: 0, max: 360, value: Math.round(h), class: 'hue' });
    let H = h, S = s, V = v;
    const paint = () => {
      const hex = rgbToHex(...hsvToRgb(H, S, V));
      sv.style.background = `linear-gradient(to top,#000,transparent),linear-gradient(to right,#fff,hsl(${H},100%,50%))`;
      dot.style.left = (S * 100) + '%';
      dot.style.top = ((1 - V) * 100) + '%';
      return hex;
    };
    const commit = () => setColor(k, paint());
    let dragging = false;
    const at = e => {
      const r = sv.getBoundingClientRect();
      S = Math.min(1, Math.max(0, (e.clientX - r.left) / r.width));
      V = Math.min(1, Math.max(0, 1 - (e.clientY - r.top) / r.height));
      commit();
    };
    sv.addEventListener('pointerdown', e => { dragging = true; sv.setPointerCapture(e.pointerId); at(e); });
    sv.addEventListener('pointermove', e => { if (dragging) at(e); });
    sv.addEventListener('pointerup', () => { dragging = false; });
    hue.addEventListener('input', e => { H = +e.target.value; commit(); });
    paint();
    const eyeBtn = el('button', { class: 'btn small', title: 'Pick any color from the screen', onclick: async () => {
      if (!('EyeDropper' in window)) return toast('Eyedropper is not available here');
      try {
        const res = await new EyeDropper().open();
        const [nh, ns, nv] = rgbToHsv(...hexToRgb(normHex(res.sRGBHex)));
        H = nh; S = ns; V = nv; hue.value = Math.round(nh);
        setColor(k, normHex(res.sRGBHex));
      } catch { /* cancelled with Esc */ }
    } }, '🎯 Eyedrop');
    box.append(sv, el('div', { class: 'hue-row' }, hue, eyeBtn));
    return box;
  }

  refresh();
  return wrap;
}

function renderSceneList(body) {
  body.append(el('button', { class: 'btn small', title: 'Make a new, empty scene. Other scenes are not changed.', onclick: async () => {
    const name = prompt('Name the new scene (e.g. Gaming, Streaming)', `Scene ${((ST && ST.scenes) || []).length + 1}`);
    if (name === null) return;
    const r = await api('/scene/new', 'POST', { name: name.trim() });
    toast(r.message);
    pollState();
  } }, '＋ Scene'));
  body.append(el('div', { class: 'note' }, 'Each scene is its own setup: its own pedals, wires and devices. Only the running scene processes audio.'));
  body.append(el('div', { class: 'note' }, 'Looks are beta. Classic is the one you know; the others are still being tuned.'));
  (ST && ST.scenes || []).forEach(ws => {
    body.append(el('div', { class: 'section' },
      el('div', { class: 'list-row' },
        el('select', { title: 'Look for this scene', onchange: async e => {
          const r = await api('/scene/skin', 'POST', { id: ws.id, skin: e.target.value, global: false });
          toast(r.message);
          pollState();
        } }, ...LOOKS.map(([v, t]) => el('option', { value: v, selected: (ws.skin || 'classic') === v }, t))),
        el('button', { class: 'btn small', title: 'Give every scene this look, and new scenes too', onclick: async () => {
          const r = await api('/scene/skin', 'POST', { id: ws.id, skin: ws.skin || 'classic', global: true });
          toast(r.message);
          pollState();
        } }, 'Set as global')),
      (ws.skin === 'custom') ? customEditor(ws) : null,
      el('div', { class: 'list-row' },
        el('input', { type: 'text', value: ws.name, onchange: async e => {
          const r = await api('/scene/rename', 'POST', { id: ws.id, name: e.target.value });
          toast(r.message); pollState();
        } }),
        el('button', { class: 'icon-btn', title: 'Delete scene', onclick: async () => {
          if (!confirm(`Delete scene "${ws.name}"? Its pedals and wires are removed for good.`)) return;
          const r = await api('/scene/delete', 'POST', { id: ws.id });
          toast(r.message); pollState();
        } }, '✕'))));
  });
}

// ---------- Undo / redo ----------

const hist = { undo: [], redo: [], base: null, timer: null };
const MAX_HISTORY = 100;
function historyReset() {
  clearTimeout(hist.timer); hist.timer = null;
  hist.base = S ? JSON.stringify(S.graph) : null;
}
/** Called on every save; quick edits (dragging a knob) become one step. */
function historyTouch() {
  if (hist.applying) return;
  clearTimeout(hist.timer);
  hist.timer = setTimeout(historyCommit, 500);
}
function historyCommit() {
  clearTimeout(hist.timer); hist.timer = null;
  const now = JSON.stringify(S.graph);
  if (hist.base !== null && now !== hist.base) {
    hist.undo.push(hist.base);
    if (hist.undo.length > MAX_HISTORY) hist.undo.shift();
    hist.redo = [];
  }
  hist.base = now;
  renderTopbar();
}
function historyApply(from, to, label) {
  if (hist.timer) historyCommit();
  if (!from.length) { toast(`Nothing to ${label}.`); return; }
  to.push(JSON.stringify(S.graph));
  S.graph = JSON.parse(from.pop());
  hist.base = JSON.stringify(S.graph);
  hist.applying = true;
  try { save(); } finally { hist.applying = false; }
  if (sel && !(sel.kind === 'node' ? nodeById(sel.id) : linkById(sel.id))) sel = null;
  renderNodes();
  if (side) renderSide();
}
const undo = () => historyApply(hist.undo, hist.redo, 'undo');
const redo = () => historyApply(hist.redo, hist.undo, 'redo');

// ---------- Share setups ----------

function exportSetup() {
  const graph = JSON.parse(JSON.stringify(S.graph));
  for (const n of graph.nodes) {
    const d = n.deviceId && (deviceList(n.type) || []).find(x => x.id === n.deviceId);
    if (d) n.deviceName = d.name.replace(/^Plug-in on: /, '').replace(/  ✓$/, '');
    if (n.type === 'soundboard') n.clips = []; // the sound files stay on this PC
  }
  const file = { soundsocket: 1, version: ST ? ST.version : '', graph,
    hotkeys: S.hotkeys.filter(h => h.action !== 'clip') };
  const a = el('a', { href: URL.createObjectURL(new Blob([JSON.stringify(file, null, 2)], { type: 'application/json' })), download: 'my-setup.soundsocket' });
  document.body.append(a); a.click(); a.remove();
  toast('Exported. Send the file to a friend; they use ⚙ Settings → Import setup.');
}

function importSetup() {
  const input = el('input', { type: 'file', accept: '.soundsocket,.json' });
  input.onchange = async () => {
    const f = input.files[0];
    if (!f) return;
    let data;
    try { data = JSON.parse(await f.text()); } catch { toast('That isn\'t a SoundSocket setup file.'); return; }
    if (!data || !data.graph || !Array.isArray(data.graph.nodes) || !Array.isArray(data.graph.links)) { toast('That isn\'t a SoundSocket setup file.'); return; }
    if (!confirm(`Load "${f.name}"? It replaces your current board (Ctrl+Z undoes it).`)) return;
    const missing = [];
    for (const n of data.graph.nodes) {
      if (!TYPES[n.type]) continue;
      n.fx = { ...defaultFx(), ...(n.fx || {}) };
      if (!n.deviceId) continue;
      const list = deviceList(n.type) || [];
      if (n.type === 'app' || list.some(d => d.id === n.deviceId) || (n.type === 'micsend' && n.deviceId === 'vbcable' && D.vbCable)) continue;
      const byName = n.deviceName && list.find(d => d.name.toLowerCase() === n.deviceName.toLowerCase());
      if (byName) n.deviceId = byName.id;
      else { missing.push(n.deviceName || n.name); n.deviceId = (n.type === 'micsend' && D.vbCable) ? 'vbcable' : null; }
    }
    data.graph.nodes = data.graph.nodes.filter(n => TYPES[n.type]);
    if (hist.timer) historyCommit();
    hist.undo.push(JSON.stringify(S.graph)); hist.redo = [];
    S.graph = data.graph;
    if (Array.isArray(data.hotkeys)) S.hotkeys = data.hotkeys;
    hist.base = JSON.stringify(S.graph);
    save(); renderNodes(); closeSide(); setTimeout(fitView, 50);
    notify('Setup loaded', missing.length ? `Not found on this PC, so they use the default device: ${missing.join(', ')}.` : 'Every device was found.', [], missing.length ? 'warn' : 'ok');
  };
  input.click();
}

// ---------- Setup wizard ----------

function isFreshBoard() {
  const g = S.graph;
  return g.links.length === 0 && g.nodes.length <= 2 && g.nodes.every(n => n.id === 'mic' || n.id === 'speakers');
}
function maybeShowWizard() {
  if (S.setupDone) return;
  if (isFreshBoard()) showWizard();
  else { S.setupDone = true; save(); } // people updating from an older version already have a board
}

function showWizard() {
  const m = $('#modal');
  // Preselect the real device: VB-Cable is never your mic or headphones, even if Windows made it the default.
  const pick = list => (list.find(d => d.isDefault && !isCable(d)) || list.find(d => !isCable(d)) || {}).id;
  const opt = list => { const p = pick(list); return list.filter(d => !isCable(d)).map(d => el('option', { value: d.id, selected: d.id === p }, d.name + (d.isDefault ? ' (default)' : ''))); };
  const mic = el('select', {}, el('option', { value: '' }, 'System default'), ...opt(D.inputs));
  const head = el('select', {}, el('option', { value: '' }, 'System default'), ...opt(D.outputs));
  const cleanup = el('input', { type: 'checkbox', checked: true });
  const discord = el('input', { type: 'checkbox', checked: true });
  const hear = el('input', { type: 'checkbox' });
  const sb = el('input', { type: 'checkbox' });
  const vbNote = el('div', { class: 'note' });
  const refreshVb = () => {
    vbNote.innerHTML = '';
    if (!D.isWindows) { vbNote.append('Discord: pick "SoundSocket Discord Mic" as your input device.'); return; }
    if (D.vbCable) vbNote.append('✓ VB-Cable is installed. In Discord, pick "CABLE Output" as your input device.');
    else vbNote.append('Discord hears SoundSocket through VB-Cable (free, by VB-Audio). ',
      D.vbCablePackage ? el('button', { class: 'btn small accent', onclick: async () => { await installVbCable(); refreshVb(); } }, 'Install VB-Cable') : 'Get it from vb-cable.com.');
  };
  refreshVb();
  const close = () => { m.classList.add('hidden'); m.innerHTML = ''; };
  const finish = build => {
    if (build) buildFromWizard({ mic: mic.value || null, head: head.value || null, cleanup: cleanup.checked, discord: discord.checked, hear: hear.checked, soundboard: sb.checked });
    S.setupDone = true;
    save();
    close();
  };
  m.innerHTML = '';
  m.append(el('div', { class: 'modal-card' },
    el('h2', {}, '👋 Welcome to SoundSocket'),
    el('p', { class: 'muted' }, 'Answer a few questions and SoundSocket builds your board. You can change everything afterwards.'),
    el('div', { class: 'field wide' }, el('label', {}, '🎤 Your microphone'), mic),
    el('div', { class: 'field wide' }, el('label', {}, '🎧 Your headphones'), head),
    el('label', { class: 'check' }, cleanup, 'Clean up my mic (removes background noise, cuts it when I\'m not talking)'),
    el('label', { class: 'check' }, discord, 'Send my mic to Discord'),
    vbNote,
    el('label', { class: 'check' }, sb, 'Add a soundboard (plays into Discord and my headphones)'),
    el('label', { class: 'check' }, hear, 'Let me hear my own mic in my headphones'),
    el('div', { class: 'list-row end' },
      el('button', { class: 'btn', onclick: () => finish(false) }, 'Skip'),
      el('button', { class: 'btn accent', onclick: () => finish(true) }, 'Build my board'))));
  m.classList.remove('hidden');
}

function buildFromWizard(o) {
  if (hist.timer) historyCommit();
  hist.undo.push(JSON.stringify(S.graph)); hist.redo = [];
  const nodes = [], links = [];
  const name = (list, id) => { const d = id && list.find(x => x.id === id); return d ? d.name : null; };
  const node = (type, x, y, extra = {}) => {
    const n = { id: uid(), type, name: TYPES[type].label, deviceId: null, x, y, gainDb: 0, muted: false, monitor: false, bypass: false, fx: defaultFx(), ...extra };
    nodes.push(n);
    return n;
  };
  const wire = (a, b) => links.push({ id: uid(), from: a.id, to: b.id, gainDb: 0, muted: false, toPort: null });
  let x = 60;
  const micN = node('input', x, 80, { name: 'Microphone', deviceId: o.mic, deviceName: name(D.inputs, o.mic) });
  let last = micN;
  if (o.cleanup) {
    const ns = node('denoise', x += 310, 80, { name: 'Noise suppression' });
    const gate = node('gate', x += 310, 80, { name: 'Noise gate' });
    gate.fx.gate.enabled = true;
    wire(last, ns); wire(ns, gate); last = gate;
  }
  x += 310;
  let send = null;
  if (o.discord) {
    send = node('micsend', x, 80, { deviceId: D.isWindows ? 'vbcable' : null }); // without VB-Cable it says "install VB-Cable"

    send.name = micsendName(send);
    wire(last, send);
  }
  let phones = null;
  const needPhones = o.hear || o.soundboard || !o.discord;
  if (needPhones) {
    phones = node('output', x, o.discord ? 330 : 80, { name: 'Headphones', deviceId: o.head, deviceName: name(D.outputs, o.head) });
    if (o.hear || !o.discord) wire(last, phones);
  }
  if (o.soundboard) {
    const board = node('soundboard', 60, 360, { clips: [] });
    if (send) wire(board, send);
    if (phones) wire(board, phones);
  }
  S.graph = { nodes, links };
  hist.base = JSON.stringify(S.graph);
  renderNodes();
  setTimeout(fitView, 50);
  toast('Your board is ready. Drag pedals around, or add more from the left.');
}

// ---------- Expert mode ----------
// EQ: a full-window graph editor. Compressor and gate: extra controls plus a live graph.

const EQ_TYPES = [
  ['highpass', 'Low cut'], ['lowshelf', 'Low shelf'], ['peak', 'Bell'], ['notch', 'Notch'],
  ['bandpass', 'Band pass'], ['highshelf', 'High shelf'], ['lowpass', 'High cut'],
];
const EQ_COLORS = ['#f6ad55', '#68d391', '#63b3ed', '#f687b3', '#b794f4', '#4fd1c5', '#fc8181', '#faf089'];
const EQ_SLOPES = [6, 12, 18, 24, 36, 48];
const EQ_CHANNELS = [['stereo', 'Stereo'], ['left', 'Left'], ['right', 'Right'], ['mid', 'Mid'], ['side', 'Side']];
const hasGainType = t => t === 'peak' || t === 'lowshelf' || t === 'highshelf';
const isCutType = t => t === 'highpass' || t === 'lowpass';
const bandDefaults = b => Object.assign(b, {
  slope: b.slope || 12, channel: b.channel || 'stereo', dynamic: !!b.dynamic,
  thresholdDb: b.thresholdDb ?? -30, attackMs: b.attackMs ?? 10, releaseMs: b.releaseMs ?? 150, solo: !!b.solo,
});

/** Small icons for the band types (drawn as a tiny response curve). */
function typeIcon(t) {
  const paths = {
    highpass: 'M2 14 C6 14 7 4 11 4 L22 4', lowpass: 'M2 4 L13 4 C17 4 18 14 22 14',
    lowshelf: 'M2 4 L7 4 C10 4 12 10 15 10 L22 10', highshelf: 'M2 10 L9 10 C12 10 14 4 17 4 L22 4',
    peak: 'M2 10 L7 10 C10 10 10 3 12 3 C14 3 14 10 17 10 L22 10', notch: 'M2 6 L10 6 L12 16 L14 6 L22 6',
    bandpass: 'M2 15 C8 15 9 4 12 4 C15 4 16 15 22 15',
  };
  const svg = document.createElementNS('http://www.w3.org/2000/svg', 'svg');
  svg.setAttribute('viewBox', '0 0 24 18'); svg.setAttribute('width', '24'); svg.setAttribute('height', '18');
  const p = document.createElementNS('http://www.w3.org/2000/svg', 'path');
  p.setAttribute('d', paths[t] || paths.peak); p.setAttribute('fill', 'none'); p.setAttribute('stroke', 'currentColor'); p.setAttribute('stroke-width', '2');
  svg.append(p);
  return svg;
}

// --- The EQ's response, computed the same way the audio engine does it ---
const FS = 48000;
function biquadCoefs(type, freq, q, gainDb) {
  freq = Math.min(Math.max(freq, 10), FS * 0.45); q = Math.min(Math.max(q, 0.1), 40);
  const A = Math.pow(10, gainDb / 40), w0 = 2 * Math.PI * freq / FS, cos = Math.cos(w0), sin = Math.sin(w0);
  const al = sin / (2 * q), s2 = 2 * Math.sqrt(A) * al;
  let b0, b1, b2, a0, a1, a2;
  switch (type) {
    case 'lowshelf': b0 = A * ((A + 1) - (A - 1) * cos + s2); b1 = 2 * A * ((A - 1) - (A + 1) * cos); b2 = A * ((A + 1) - (A - 1) * cos - s2);
      a0 = (A + 1) + (A - 1) * cos + s2; a1 = -2 * ((A - 1) + (A + 1) * cos); a2 = (A + 1) + (A - 1) * cos - s2; break;
    case 'highshelf': b0 = A * ((A + 1) + (A - 1) * cos + s2); b1 = -2 * A * ((A - 1) + (A + 1) * cos); b2 = A * ((A + 1) + (A - 1) * cos - s2);
      a0 = (A + 1) - (A - 1) * cos + s2; a1 = 2 * ((A - 1) - (A + 1) * cos); a2 = (A + 1) - (A - 1) * cos - s2; break;
    case 'lowpass': b0 = (1 - cos) / 2; b1 = 1 - cos; b2 = b0; a0 = 1 + al; a1 = -2 * cos; a2 = 1 - al; break;
    case 'highpass': b0 = (1 + cos) / 2; b1 = -(1 + cos); b2 = b0; a0 = 1 + al; a1 = -2 * cos; a2 = 1 - al; break;
    case 'notch': b0 = 1; b1 = -2 * cos; b2 = 1; a0 = 1 + al; a1 = -2 * cos; a2 = 1 - al; break;
    case 'bandpass': b0 = al; b1 = 0; b2 = -al; a0 = 1 + al; a1 = -2 * cos; a2 = 1 - al; break;
    case 'lowpass1': case 'highpass1': { const k = Math.tan(w0 / 2);
      if (type === 'lowpass1') { b0 = k; b1 = k; } else { b0 = 1; b1 = -1; } b2 = 0; a0 = k + 1; a1 = k - 1; a2 = 0; break; }
    default: b0 = 1 + al * A; b1 = -2 * cos; b2 = 1 - al * A; a0 = 1 + al / A; a1 = -2 * cos; a2 = 1 - al / A;
  }
  return [b0 / a0, b1 / a0, b2 / a0, a1 / a0, a2 / a0];
}
function biquadMag([b0, b1, b2, a1, a2], f) {
  const w = 2 * Math.PI * f / FS, c1 = Math.cos(w), s1 = Math.sin(w), c2 = Math.cos(2 * w), s2 = Math.sin(2 * w);
  const nr = b0 + b1 * c1 + b2 * c2, ni = -(b1 * s1 + b2 * s2), dr = 1 + a1 * c1 + a2 * c2, di = -(a1 * s1 + a2 * s2);
  return Math.sqrt((nr * nr + ni * ni) / (dr * dr + di * di));
}
/** Same layout as the engine: steep cuts are chains of filters. */
function bandSections(b, expert, gainDb = b.gainDb) {
  if (!isCutType(b.type)) return [biquadCoefs(b.type, b.freq, b.q, gainDb)];
  const order = Math.min(8, Math.max(1, (expert ? b.slope || 12 : 12) / 6)), out = [];
  if (order % 2) out.push(['' + (b.type === 'highpass' ? 'highpass1' : 'lowpass1'), 0.707]);
  const pairs = Math.floor(order / 2);
  for (let k = 1; k <= pairs; k++) {
    const ang = order % 2 === 0 ? (2 * k - 1) * Math.PI / (2 * order) : k * Math.PI / order;
    out.push([b.type, 1 / (2 * Math.cos(ang))]);
  }
  if (pairs) out[out.length - 1][1] *= b.q / 0.7071;
  return out.map(([t, q]) => biquadCoefs(t, b.freq, q, 0));
}
function bandDbAt(secs, f) { let m = 1; for (const c of secs) m *= biquadMag(c, f); return 20 * Math.log10(Math.max(m, 1e-9)); }

/** Draws a small EQ curve (pedal / side panel). */
function drawEqMini(canvas, eq) {
  const g = canvas.getContext('2d'), W = canvas.width, H = canvas.height;
  g.clearRect(0, 0, W, H);
  g.strokeStyle = 'rgba(255,255,255,.12)'; g.beginPath(); g.moveTo(0, H / 2); g.lineTo(W, H / 2); g.stroke();
  const secs = eq.bands.filter(b => b.enabled).map(b => bandSections(b, eq.expert));
  g.strokeStyle = '#f6e05e'; g.lineWidth = 1.5; g.beginPath();
  for (let x = 0; x <= W; x += 2) {
    const f = 20 * Math.pow(1000, x / W);
    let db = (eq.expert ? eq.outputDb || 0 : 0);
    for (const s of secs) db += bandDbAt(s, f);
    const y = H / 2 - Math.max(-18, Math.min(18, db)) / 18 * (H / 2 - 3);
    x ? g.lineTo(x, y) : g.moveTo(x, y);
  }
  g.stroke();
}

// --- The editor window ---
let eqx = null; // { n, sel, range, before, after, gains, hover, drag }

function openEqEditor(n, selIndex = 0) {
  n.fx.eq.bands.forEach(bandDefaults);
  n.fx.eq.expert = true;
  closeEqEditor();
  const box = el('div', { class: 'eqx' });
  const canvas = el('canvas', { class: 'eqx-canvas' });
  const readout = el('div', { class: 'eqx-readout' });
  const panel = el('div', { class: 'eqx-panel' });
  const outVal = el('span', { class: 'val' });
  const outIn = el('input', { type: 'range', min: -24, max: 24, step: 0.5, value: n.fx.eq.outputDb || 0, title: 'Output volume (double-click for 0)',
    oninput: e => { n.fx.eq.outputDb = +e.target.value; outVal.textContent = fmtDb(n.fx.eq.outputDb); save(); drawEqx(); },
    ondblclick: e => { n.fx.eq.outputDb = 0; e.target.value = 0; outVal.textContent = fmtDb(0); save(); drawEqx(); } });
  outVal.textContent = fmtDb(n.fx.eq.outputDb || 0);
  const range = el('select', { class: 'small', title: 'How much of the gain range the graph shows', onchange: e => { eqx.range = +e.target.value; drawEqx(); } },
    ...[6, 12, 18, 24, 30].map(r => el('option', { value: r, selected: r === 18 }, `±${r} dB`)));
  box.append(
    el('div', { class: 'eqx-head' },
      el('b', {}, `🎚 ${n.name}`), el('span', { class: 'muted' }, 'Expert EQ'),
      el('div', { class: 'grow' }),
      el('label', { class: 'eqx-out' }, 'Output', outIn, outVal),
      range,
      el('button', { class: 'btn small', title: 'Back to the starting bands', onclick: () => {
        if (!confirm('Reset this EQ to its starting bands?')) return;
        n.fx.eq.bands = defaultBands().map(bandDefaults); n.fx.eq.outputDb = 0; outIn.value = 0; outVal.textContent = fmtDb(0);
        eqx.sel = 0; save(); renderEqPanel(); drawEqx();
      } }, 'Reset'),
      el('button', { class: 'btn small accent', onclick: closeEqEditor }, 'Done')),
    el('div', { class: 'eqx-body' }, canvas, readout, panel,
      el('div', { class: 'eqx-hint' }, 'Double-click to add a band · drag a point to move it · scroll on a point to change its width (Q) · double-click a point for 0 dB · Delete removes the selected band · hold Shift for fine moves')));
  document.body.append(box);
  eqx = { n, sel: Math.min(selIndex, n.fx.eq.bands.length - 1), range: 18, before: null, after: null, gains: null, hover: null, drag: null, canvas, readout, panel, box };
  const resize = () => {
    const r = canvas.getBoundingClientRect(), dpr = window.devicePixelRatio || 1;
    canvas.width = Math.round(r.width * dpr); canvas.height = Math.round(r.height * dpr);
    drawEqx();
  };
  eqx.resize = resize;
  window.addEventListener('resize', resize);
  canvas.addEventListener('mousedown', eqxDown);
  canvas.addEventListener('mousemove', eqxHover);
  canvas.addEventListener('mouseleave', () => { if (eqx) { eqx.hover = null; readout.textContent = ''; drawEqx(); } });
  canvas.addEventListener('dblclick', eqxDouble);
  canvas.addEventListener('wheel', eqxWheel, { passive: false });
  save();
  renderEqPanel();
  requestAnimationFrame(resize);
  pollEqView();
}

function closeEqEditor() {
  if (!eqx) return;
  window.removeEventListener('resize', eqx.resize);
  eqx.box.remove();
  const id = eqx.n.id;
  eqx = null;
  refreshNode(id);
  if (side && side.kind === 'fx' && side.id === id) renderSide();
}

async function pollEqView() {
  if (!eqx) return;
  if (document.hidden) { setTimeout(pollEqView, 1000); return; }
  const id = eqx.n.id;
  try {
    const v = await api(`/pedal/${id}/eq?bands=160`);
    if (eqx && eqx.n.id === id && v.before) {
      const smooth = (old, now) => !old ? now : now.map((d, i) => d > old[i] ? d : old[i] * 0.8 + d * 0.2);
      eqx.before = smooth(eqx.before, v.before);
      eqx.after = smooth(eqx.after, v.after);
      eqx.gains = v.gains;
      drawEqx();
    }
  } catch { /* engine not running: just the curve */ }
  if (eqx) setTimeout(pollEqView, 70);
}

// coordinates
const LO = Math.log(20), HI = Math.log(20000);
const eqxDims = () => { const c = eqx.canvas, dpr = window.devicePixelRatio || 1; return { W: c.width / dpr, H: c.height / dpr, dpr }; };
const fToX = (f, W) => (Math.log(f) - LO) / (HI - LO) * W;
const xToF = (x, W) => Math.exp(LO + x / W * (HI - LO));
const dbToY = (db, H) => H / 2 - db / eqx.range * (H / 2 - 24);
const yToDb = (y, H) => (H / 2 - y) / (H / 2 - 24) * eqx.range;
const NOTES = ['C', 'C#', 'D', 'D#', 'E', 'F', 'F#', 'G', 'G#', 'A', 'A#', 'B'];
function noteName(f) { const n = Math.round(12 * Math.log2(f / 440) + 69); return NOTES[((n % 12) + 12) % 12] + (Math.floor(n / 12) - 1); }

function pointOf(b, W, H) {
  const y = hasGainType(b.type) ? dbToY(b.gainDb, H) : dbToY(0, H);
  return { x: fToX(b.freq, W), y };
}
function hitBand(mx, my) {
  const { W, H } = eqxDims(), bands = eqx.n.fx.eq.bands;
  let best = -1, bd = 14 * 14;
  bands.forEach((b, i) => { const p = pointOf(b, W, H), d = (p.x - mx) ** 2 + (p.y - my) ** 2; if (d < bd) { bd = d; best = i; } });
  return best;
}
const mousePos = e => { const r = eqx.canvas.getBoundingClientRect(); return { x: e.clientX - r.left, y: e.clientY - r.top }; };

function eqxDown(e) {
  if (e.button !== 0) return;
  const { x, y } = mousePos(e), i = hitBand(x, y), eq = eqx.n.fx.eq;
  if (i < 0) { return; }
  if (e.altKey) { removeEqBand(i); return; }
  eqx.sel = i; renderEqPanel();
  const b = eq.bands[i], { W, H } = eqxDims();
  const start = { x, y, f: b.freq, g: b.gainDb };
  const move = ev => {
    const p = mousePos(ev), fine = ev.shiftKey ? 0.15 : 1;
    const nx = fToX(start.f, W) + (p.x - start.x) * fine;
    b.freq = Math.round(Math.min(20000, Math.max(20, xToF(nx, W))) * 10) / 10;
    if (hasGainType(b.type)) {
      const ny = dbToY(start.g, H) + (p.y - start.y) * fine;
      b.gainDb = Math.round(Math.min(30, Math.max(-30, yToDb(ny, H))) * 10) / 10;
    }
    save(); syncEqPanel(); drawEqx(); showReadout(p.x, p.y);
  };
  const up = () => { document.removeEventListener('mousemove', move); document.removeEventListener('mouseup', up); };
  document.addEventListener('mousemove', move);
  document.addEventListener('mouseup', up);
}
function eqxHover(e) { const p = mousePos(e); eqx.hover = p; showReadout(p.x, p.y); drawEqx(); }
function showReadout(x, y) {
  const { W, H } = eqxDims(), f = xToF(x, W);
  eqx.readout.textContent = `${f >= 1000 ? (f / 1000).toFixed(2) + ' kHz' : Math.round(f) + ' Hz'}   ${fmtDb(yToDb(y, H))}   ${noteName(f)}`;
}
function eqxDouble(e) {
  const { x, y } = mousePos(e), i = hitBand(x, y), eq = eqx.n.fx.eq;
  if (i >= 0) { if (hasGainType(eq.bands[i].type)) { eq.bands[i].gainDb = 0; save(); syncEqPanel(); drawEqx(); } return; }
  if (eq.bands.length >= 24) { toast('24 bands is the most an EQ can have.'); return; }
  const { W, H } = eqxDims();
  const g = Math.round(Math.min(eqx.range, Math.max(-eqx.range, yToDb(y, H))) * 10) / 10;
  eq.bands.push(bandDefaults({ type: 'peak', freq: Math.round(xToF(x, W)), gainDb: g, q: 1, enabled: true }));
  eqx.sel = eq.bands.length - 1;
  save(); renderEqPanel(); drawEqx();
}
function eqxWheel(e) {
  const { x, y } = mousePos(e);
  let i = hitBand(x, y);
  if (i < 0) i = eqx.sel;
  const b = eqx.n.fx.eq.bands[i];
  if (!b) return;
  e.preventDefault();
  eqx.sel = i;
  b.q = Math.round(Math.min(30, Math.max(0.1, b.q * Math.exp(-e.deltaY * (e.shiftKey ? 0.0004 : 0.002)))) * 100) / 100;
  save(); renderEqPanel(); drawEqx();
}
function removeEqBand(i) {
  const eq = eqx.n.fx.eq;
  eq.bands.splice(i, 1);
  eqx.sel = Math.min(eqx.sel, eq.bands.length - 1);
  save(); renderEqPanel(); drawEqx();
}

function drawEqx() {
  if (!eqx || !eqx.canvas.width) return;
  const { W, H, dpr } = eqxDims(), g = eqx.canvas.getContext('2d'), eq = eqx.n.fx.eq;
  g.setTransform(dpr, 0, 0, dpr, 0, 0);
  g.clearRect(0, 0, W, H);
  // grid
  g.font = '11px system-ui, sans-serif'; g.textBaseline = 'top';
  for (const f of [20, 30, 40, 50, 60, 70, 80, 90, 100, 200, 300, 400, 500, 600, 700, 800, 900, 1000, 2000, 3000, 4000, 5000, 6000, 7000, 8000, 9000, 10000, 20000]) {
    const x = Math.round(fToX(f, W)) + 0.5, major = [20, 50, 100, 200, 500, 1000, 2000, 5000, 10000, 20000].includes(f);
    g.strokeStyle = major ? 'rgba(255,255,255,.10)' : 'rgba(255,255,255,.04)';
    g.beginPath(); g.moveTo(x, 0); g.lineTo(x, H); g.stroke();
    if (major && f < 20000) { g.fillStyle = 'rgba(255,255,255,.35)'; g.fillText(f >= 1000 ? f / 1000 + 'k' : f, x + 3, H - 16); }
  }
  const step = eqx.range <= 6 ? 2 : eqx.range <= 12 ? 3 : 6;
  for (let d = -eqx.range; d <= eqx.range; d += step) {
    const y = Math.round(dbToY(d, H)) + 0.5;
    g.strokeStyle = d === 0 ? 'rgba(255,255,255,.22)' : 'rgba(255,255,255,.06)';
    g.beginPath(); g.moveTo(0, y); g.lineTo(W, y); g.stroke();
    g.fillStyle = 'rgba(255,255,255,.35)'; g.fillText((d > 0 ? '+' : '') + d + (d === 0 ? ' dB' : ''), 4, y + 2);
  }
  // spectrum: before (faint) and after (filled)
  const spec = (arr, fill, stroke) => {
    if (!arr) return;
    const n = arr.length, sy = d => H - Math.max(0, Math.min(1, (d + 96) / 96)) * (H - 10);
    g.beginPath(); g.moveTo(0, H);
    arr.forEach((d, i) => { const f = Math.exp(Math.log(20) + (Math.log(20000) - Math.log(20)) * (i + 0.5) / n); g.lineTo(fToX(f, W), sy(d)); });
    g.lineTo(W, H); g.closePath();
    g.fillStyle = fill; g.fill();
    if (stroke) { g.strokeStyle = stroke; g.lineWidth = 1; g.stroke(); }
  };
  spec(eqx.before, 'rgba(129,230,217,.10)', null);
  spec(eqx.after, 'rgba(56,178,172,.28)', 'rgba(129,230,217,.45)');

  // band curves
  const pts = Math.ceil(W / 2);
  const freqs = Array.from({ length: pts + 1 }, (_, i) => xToF(i * 2, W));
  const live = eqx.gains;
  const curves = eq.bands.map((b, i) => {
    if (!b.enabled) return null;
    const gain = b.dynamic && live && live[i] !== undefined ? live[i] : b.gainDb;
    const secs = bandSections(b, true, hasGainType(b.type) ? (b.dynamic ? gain : b.gainDb) : 0);
    return freqs.map(f => bandDbAt(secs, f));
  });
  const sel = eqx.sel;
  curves.forEach((c, i) => {
    if (!c) return;
    const col = EQ_COLORS[i % EQ_COLORS.length];
    g.beginPath(); g.moveTo(0, dbToY(0, H));
    c.forEach((d, k) => g.lineTo(k * 2, dbToY(Math.max(-60, d), H)));
    g.lineTo(W, dbToY(0, H)); g.closePath();
    g.fillStyle = col + (i === sel ? '40' : '14'); g.fill();
    if (i === sel) { g.strokeStyle = col + 'aa'; g.lineWidth = 1; g.stroke(); }
  });
  // total
  const out = eq.outputDb || 0;
  g.beginPath();
  freqs.forEach((f, k) => {
    let d = out;
    curves.forEach(c => { if (c) d += c[k]; });
    const y = dbToY(Math.max(-eqx.range * 1.5, Math.min(eqx.range * 1.5, d)), H);
    k ? g.lineTo(k * 2, y) : g.moveTo(0, y);
  });
  g.strokeStyle = '#f6e05e'; g.lineWidth = 2.2; g.stroke();
  // points
  eq.bands.forEach((b, i) => {
    const p = pointOf(b, W, H), col = EQ_COLORS[i % EQ_COLORS.length];
    if (b.dynamic && hasGainType(b.type)) { // dynamic: where it goes when loud, and where it is now
      const ty = dbToY(b.gainDb, H), y0 = dbToY(0, H);
      g.setLineDash([3, 3]); g.strokeStyle = col; g.beginPath(); g.moveTo(p.x, y0); g.lineTo(p.x, ty); g.stroke(); g.setLineDash([]);
      if (live && live[i] !== undefined) { g.fillStyle = col; g.beginPath(); g.arc(p.x, dbToY(live[i], H), 3, 0, 7); g.fill(); }
    }
    g.beginPath(); g.arc(p.x, p.y, i === sel ? 8 : 6.5, 0, Math.PI * 2);
    if (b.enabled) { g.fillStyle = col; g.fill(); } else { g.fillStyle = '#1a202c'; g.fill(); }
    g.lineWidth = 2; g.strokeStyle = i === sel ? '#fff' : col; g.stroke();
    g.fillStyle = b.enabled ? '#111' : col; g.font = 'bold 9px system-ui'; g.textAlign = 'center'; g.textBaseline = 'middle';
    g.fillText(i + 1, p.x, p.y + 0.5);
    g.textAlign = 'left'; g.textBaseline = 'top';
    if (b.solo) { g.fillStyle = col; g.font = '11px system-ui'; g.fillText('🎧', p.x - 6, p.y - 24); }
  });
  // hover cross
  if (eqx.hover && !eqx.drag) {
    g.strokeStyle = 'rgba(255,255,255,.18)'; g.setLineDash([2, 4]);
    g.beginPath(); g.moveTo(eqx.hover.x + 0.5, 0); g.lineTo(eqx.hover.x + 0.5, H); g.stroke(); g.setLineDash([]);
  }
}

/** The settings box for the selected band. */
function renderEqPanel() {
  if (!eqx) return;
  const p = eqx.panel, eq = eqx.n.fx.eq;
  p.innerHTML = '';
  const b = eq.bands[eqx.sel];
  if (!b) { p.append(el('div', { class: 'muted' }, 'No bands. Double-click the graph to add one.')); return; }
  bandDefaults(b);
  const col = EQ_COLORS[eqx.sel % EQ_COLORS.length];
  const redraw = () => { save(); drawEqx(); };
  const num = (key, min, max, step, fmtv, enabled = true) => {
    const inp = el('input', { type: 'number', min, max, step, value: +(+b[key]).toFixed(2), disabled: !enabled, 'data-key': key,
      onchange: e => { b[key] = Math.min(max, Math.max(min, +e.target.value || 0)); e.target.value = b[key]; redraw(); } });
    return inp;
  };
  const seg = (items, cur, set, disabled) => el('div', { class: `seg ${disabled ? 'disabled' : ''}` }, ...items.map(([v, label]) =>
    el('button', { class: v === cur ? 'on' : '', disabled: !!disabled, onclick: () => { set(v); redraw(); renderEqPanel(); } }, label)));
  p.append(
    el('div', { class: 'eqx-prow top' },
      el('span', { class: 'dot', style: `background:${col}` }, eqx.sel + 1),
      el('div', { class: 'types' }, ...EQ_TYPES.map(([t, name]) => {
        const btn = el('button', { class: b.type === t ? 'on' : '', title: name, onclick: () => {
          b.type = t; if (t === 'notch') b.q = Math.max(b.q, 4); redraw(); renderEqPanel(); } });
        btn.append(typeIcon(t));
        return btn;
      })),
      el('div', { class: 'grow' }),
      el('button', { class: `icon-btn ${b.enabled ? 'on' : ''}`, title: b.enabled ? 'Band on (click to turn off)' : 'Band off', onclick: () => { b.enabled = !b.enabled; redraw(); renderEqPanel(); } }, '⏻'),
      el('button', { class: `icon-btn ${b.solo ? 'on' : ''}`, title: 'Solo: hear only this band\'s frequencies', onclick: () => {
        const was = b.solo; eq.bands.forEach(x => x.solo = false); b.solo = !was; redraw(); renderEqPanel(); } }, '🎧'),
      el('button', { class: 'icon-btn', title: 'Remove this band', onclick: () => removeEqBand(eqx.sel) }, '🗑')),
    el('div', { class: 'eqx-grid' },
      el('label', {}, 'Gain'), el('span', {}, num('gainDb', -30, 30, 0.1, fmtDb, hasGainType(b.type)), ' dB'),
      el('label', {}, 'Frequency'), el('span', {}, num('freq', 20, 20000, 1), ' Hz ', el('span', { class: 'muted note-name' }, noteName(b.freq))),
      el('label', {}, 'Q (width)'), el('span', {}, num('q', 0.1, 30, 0.05)),
      el('label', {}, 'Slope'), seg(EQ_SLOPES.map(s => [s, String(s)]), b.slope, v => b.slope = v, !isCutType(b.type)),
      el('label', {}, 'Dynamic'), seg([[false, 'Off'], [true, 'On']], b.dynamic, v => b.dynamic = v, !hasGainType(b.type)),
      ...(b.dynamic && hasGainType(b.type) ? [
        el('label', {}, 'Threshold'), el('span', {}, num('thresholdDb', -80, 0, 1), ' dB'),
        el('label', {}, 'Attack / Release'), el('span', {}, num('attackMs', 0.5, 500, 0.5), ' ', num('releaseMs', 5, 3000, 5), ' ms'),
      ] : []),
      el('label', {}, 'Channel'), seg(EQ_CHANNELS, b.channel, v => b.channel = v)),
    el('div', { class: 'eqx-note muted' }, b.dynamic && hasGainType(b.type)
      ? 'Dynamic: this band stays flat until this range gets louder than the threshold, then moves toward its gain (all the way once 10 dB over).'
      : b.channel === 'mid' ? 'Mid: changes only what\'s the same in both ears (voice, centered sounds).'
      : b.channel === 'side' ? 'Side: changes only what\'s different between the ears (stereo width).'
      : isCutType(b.type) ? `Removes ${b.type === 'highpass' ? 'everything below' : 'everything above'} ${fmtHz(b.freq)}. Steeper slope = sharper cut.`
      : b.type === 'notch' ? 'Notch: cuts out a narrow frequency completely (hum, whistle, ringing).'
      : b.type === 'bandpass' ? 'Band pass: keeps only the frequencies around this point.' : ''));
}
/** Update the number boxes while dragging, without rebuilding the panel. */
function syncEqPanel() {
  if (!eqx) return;
  const b = eqx.n.fx.eq.bands[eqx.sel];
  if (!b) return;
  for (const inp of eqx.panel.querySelectorAll('input[data-key]')) if (document.activeElement !== inp) inp.value = +(+b[inp.dataset.key]).toFixed(2);
  const nn = eqx.panel.querySelector('.note-name');
  if (nn) nn.textContent = noteName(b.freq);
}

document.addEventListener('keydown', e => {
  if (!eqx) return;
  if (e.key === 'Escape') { e.stopImmediatePropagation(); closeEqEditor(); return; }
  if (isTyping()) return;
  if ((e.key === 'Delete' || e.key === 'Backspace') && eqx.n.fx.eq.bands[eqx.sel]) { e.preventDefault(); e.stopImmediatePropagation(); removeEqBand(eqx.sel); }
}, true);

// --- Side panel pieces ---

/** Expert parts of the EQ section in the side panel. */
function eqExpertSide(n) {
  const eq = n.fx.eq;
  const mini = el('canvas', { class: 'eq-mini-canvas', width: 300, height: 90, title: 'Open the EQ editor', onclick: () => openEqEditor(n) });
  requestAnimationFrame(() => drawEqMini(mini, eq));
  const list = el('div', { class: 'eqx-list' });
  eq.bands.forEach((b, i) => {
    bandDefaults(b);
    list.append(el('button', { class: `eqx-li ${b.enabled ? '' : 'off'}`, onclick: () => openEqEditor(n, i) },
      el('span', { class: 'dot', style: `background:${EQ_COLORS[i % EQ_COLORS.length]}` }, i + 1),
      el('span', { class: 'grow' }, (EQ_TYPES.find(t => t[0] === b.type) || [, b.type])[1] + (isCutType(b.type) ? ` ${b.slope} dB/oct` : '')),
      el('span', {}, fmtHz(b.freq)),
      el('span', { class: 'val' }, hasGainType(b.type) ? fmtDb(b.gainDb) : ''),
      b.dynamic ? el('span', { class: 'tag' }, 'dyn') : '', b.channel !== 'stereo' ? el('span', { class: 'tag' }, b.channel) : ''));
  });
  return [
    el('button', { class: 'btn accent', style: 'width:100%', onclick: () => openEqEditor(n) }, '⤢ Open EQ editor'),
    mini,
    slider('Output', eq, 'outputDb', -24, 24, 0.5, fmtDb, () => drawEqMini(mini, eq)),
    list,
  ];
}

function compExpertSide(n) {
  const c = n.fx.compressor;
  const cv = el('canvas', { class: 'xgraph', width: 300, height: 220, 'data-xgraph': n.id });
  requestAnimationFrame(() => drawCompGraph(cv, c, null));
  return [
    cv,
    slider('Knee', c, 'kneeDb', 0, 24, 0.5, v => v <= 0 ? 'hard' : fmtDb(v)),
    el('div', { class: 'field' }, el('label', {}, 'Detection'),
      el('select', { onchange: e => { c.detection = e.target.value; save(); } },
        el('option', { value: 'peak', selected: c.detection !== 'rms', title: 'Reacts to every spike' }, 'Peak (fast)'),
        el('option', { value: 'rms', selected: c.detection === 'rms', title: 'Follows average loudness' }, 'RMS (smooth)')), el('span')),
    slider('Ignore bass below', c, 'sidechainLowCutHz', 0, 500, 5, v => v <= 0 ? 'off' : fmtHz(v)),
    slider('Lookahead', c, 'lookaheadMs', 0, 10, 0.1, v => v <= 0 ? 'off' : fmtMs(v)),
    slider('Mix (parallel)', c, 'mix', 0, 1, 0.01, fmtPct),
    check('Auto makeup (brings the level back up for you)', c, 'autoMakeup'),
    el('div', { class: 'note' }, 'Graph: input level (left→right) against output level. The dot is your sound right now; the red bar is how much it\'s being turned down.'),
  ];
}

function gateExpertSide(n) {
  const g = n.fx.gate;
  const cv = el('canvas', { class: 'xgraph', width: 300, height: 120, 'data-xgraph': n.id });
  requestAnimationFrame(() => drawGateGraph(cv, g, null));
  return [
    cv,
    slider('Hysteresis', g, 'hysteresisDb', 0, 20, 0.5, fmtDb),
    slider('Listen above', g, 'sidechainLowCutHz', 0, 1000, 10, v => v <= 0 ? 'off' : fmtHz(v)),
    slider('Listen below', g, 'sidechainHighCutHz', 0, 16000, 100, v => v <= 0 ? 'off' : fmtHz(v)),
    slider('Lookahead', g, 'lookaheadMs', 0, 10, 0.1, v => v <= 0 ? 'off' : fmtMs(v)),
    el('div', { class: 'note' }, 'Opens at the threshold, closes once it drops below the second line (threshold minus hysteresis). "Listen above/below" stop rumble or hiss from opening it. Lookahead opens a few ms early so the start of words isn\'t cut.'),
  ];
}

function drawCompGraph(cv, c, m) {
  const g = cv.getContext('2d'), W = cv.width, H = cv.height, pad = 26, gw = W - pad - 30, gh = H - pad - 8;
  const x = db => pad + (db + 60) / 60 * gw, y = db => 8 + gh - (Math.max(-60, Math.min(12, db)) + 60) / 72 * gh;
  const makeup = (c.makeupDb || 0) + (c.autoMakeup ? -c.thresholdDb * (1 - 1 / Math.max(1, c.ratio)) / 2 : 0);
  const gr = d => { const s = 1 - 1 / Math.max(1, c.ratio), o = d - c.thresholdDb, k = c.kneeDb || 0;
    if (k <= 0) return o > 0 ? o * s : 0; if (2 * o < -k) return 0; if (2 * o > k) return o * s; const t = o + k / 2; return s * t * t / (2 * k); };
  g.clearRect(0, 0, W, H);
  g.font = '10px system-ui'; g.fillStyle = 'rgba(255,255,255,.35)';
  for (let d = -60; d <= 0; d += 12) {
    g.strokeStyle = 'rgba(255,255,255,.06)';
    g.beginPath(); g.moveTo(x(d), 8); g.lineTo(x(d), 8 + gh); g.stroke();
    g.beginPath(); g.moveTo(pad, y(d)); g.lineTo(pad + gw, y(d)); g.stroke();
    g.fillText(d, x(d) - 6, H - 12); g.fillText(d, 2, y(d) - 5);
  }
  g.strokeStyle = 'rgba(255,255,255,.18)'; g.setLineDash([3, 3]);
  g.beginPath(); g.moveTo(x(-60), y(-60)); g.lineTo(x(0), y(0)); g.stroke(); g.setLineDash([]);
  g.strokeStyle = 'rgba(246,173,85,.5)'; g.beginPath(); g.moveTo(x(c.thresholdDb), 8); g.lineTo(x(c.thresholdDb), 8 + gh); g.stroke();
  g.strokeStyle = '#f6e05e'; g.lineWidth = 2; g.beginPath();
  for (let d = -60; d <= 0; d += 0.5) { const o = d - gr(d) + makeup; d === -60 ? g.moveTo(x(d), y(o)) : g.lineTo(x(d), y(o)); }
  g.stroke(); g.lineWidth = 1;
  // gain reduction bar
  const bx = W - 22, grDb = m ? Math.min(30, Math.max(0, m.grDb)) : 0;
  g.fillStyle = 'rgba(255,255,255,.06)'; g.fillRect(bx, 8, 12, gh);
  g.fillStyle = '#fc8181'; g.fillRect(bx, 8, 12, grDb / 30 * gh);
  g.fillStyle = 'rgba(255,255,255,.6)'; g.fillText('GR', bx - 1, H - 12);
  if (m && m.inDb > -60) {
    const d = Math.min(0, m.inDb), o = d - gr(d) + makeup;
    g.fillStyle = '#fff'; g.beginPath(); g.arc(x(d), y(o), 4, 0, 7); g.fill();
    g.fillStyle = 'rgba(255,255,255,.75)'; g.fillText(`−${grDb.toFixed(1)} dB`, pad + 6, 12);
  }
}

function drawGateGraph(cv, gc, m) {
  const g = cv.getContext('2d'), W = cv.width, H = cv.height, pad = 10, bw = W - 2 * pad;
  const x = db => pad + (Math.max(-80, Math.min(0, db)) + 80) / 80 * bw;
  g.clearRect(0, 0, W, H);
  const open = m ? m.open : false;
  g.fillStyle = 'rgba(255,255,255,.06)'; g.fillRect(pad, 40, bw, 26);
  if (m) { g.fillStyle = open ? '#68d391' : '#718096'; g.fillRect(pad, 40, x(m.inDb) - pad, 26); }
  const thr = gc.thresholdDb, close = thr - (gc.hysteresisDb ?? 4);
  g.strokeStyle = '#f6e05e'; g.lineWidth = 2; g.beginPath(); g.moveTo(x(thr), 30); g.lineTo(x(thr), 76); g.stroke();
  g.strokeStyle = 'rgba(246,224,94,.5)'; g.setLineDash([3, 3]); g.beginPath(); g.moveTo(x(close), 34); g.lineTo(x(close), 72); g.stroke(); g.setLineDash([]); g.lineWidth = 1;
  g.font = '10px system-ui'; g.fillStyle = 'rgba(255,255,255,.4)';
  for (let d = -80; d <= 0; d += 20) g.fillText(d, x(d) - 6, 84);
  g.fillStyle = '#f6e05e'; g.fillText('open', x(thr) - 10, 18);
  g.fillStyle = 'rgba(246,224,94,.6)'; g.fillText('close', x(close) - 12, 100);
  g.font = 'bold 12px system-ui'; g.fillStyle = open ? '#68d391' : '#a0aec0';
  g.fillText(m ? (open ? 'OPEN' : 'CLOSED') : '', W - 62, 18);
}

/** Echo canceller pedals on the board: how much echo they're removing right now. */
async function pollEchoMeters() {
  if (document.hidden) { setTimeout(pollEchoMeters, 1000); return; }
  try {
    for (const box of document.querySelectorAll('.echo-live[data-echo]')) {
      const m = await api(`/pedal/${box.dataset.echo}/meter`);
      if (m.erleDb === undefined) continue;
      box.classList.toggle('good', m.hearing && m.erleDb >= 15);
      box.textContent = !m.hearing ? 'Waiting for sound from the speakers…'
        : m.erleDb < 6 ? 'Learning your room…'
        : `Echo removed: ${Math.round(m.erleDb)} dB · delay ≈ ${Math.round(m.delayMs)} ms`;
    }
    for (const box of document.querySelectorAll('.denoise-live[data-denoise]')) {
      const m = await api(`/pedal/${box.dataset.denoise}/meter`);
      if (m.engine === undefined) continue;
      const ai = !!AI_ENGINES[m.running];
      box.classList.toggle('good', ai);
      box.classList.toggle('warn', !!m.problem);
      box.textContent = m.problem ? m.problem
        : m.loading ? 'Loading the AI model… (Basic runs meanwhile)'
        : ai ? (m.reductionDb == null ? 'AI ready · waiting for sound' : `AI running · removing ${Math.max(0, -Math.round(m.reductionDb))} dB right now`)
        : 'Waiting for sound…';
    }
  } catch { }
  setTimeout(pollEchoMeters, 400);
}

/** Live graphs in the side panel for the expert compressor/gate. */
async function pollExpertMeters() {
  if (document.hidden) { setTimeout(pollExpertMeters, 1000); return; }
  try {
    const cv = side && side.kind === 'fx' ? document.querySelector(`canvas[data-xgraph="${side.id}"]`) : null;
    const n = cv && nodeById(side.id);
    if (n) {
      const m = await api(`/pedal/${n.id}/meter`);
      const has = m && m.inDb !== undefined ? m : null;
      if (n.type === 'compressor') drawCompGraph(cv, n.fx.compressor, has);
      else if (n.type === 'gate') drawGateGraph(cv, n.fx.gate, has);
    }
  } catch { }
  setTimeout(pollExpertMeters, 80);
}

/** Turning expert mode off keeps the expert settings but ignores them; say which. */
function expertToggle(n, cfg, label) {
  return el('label', { class: 'check expert-toggle' },
    el('input', { type: 'checkbox', checked: !!cfg.expert, onchange: e => {
      cfg.expert = e.target.checked;
      if (cfg.expert && cfg.bands) cfg.bands.forEach(bandDefaults);
      save(); renderSide(); refreshNode(n.id);
      if (!cfg.expert) toast(`${label}: expert settings are kept but not used until you switch expert mode back on.`);
    } }),
    el('b', {}, 'Expert mode'), el('span', { class: 'muted' }, ' — more control'));
}

// ---------- Start ----------

async function init() {
  [S, P] = await Promise.all([api('/settings'), api('/paths')]);
  await loadDevices();
  await pollState();
  let renamed = false;
  for (const n of S.graph.nodes)
    if (n.type === 'micsend' && DEFAULT_MICSEND_NAMES.has(n.name) && n.name !== micsendName(n)) { n.name = micsendName(n); renamed = true; }
  if (renamed) save();
  renderNodes();

  buildDock();
  setupPalette();
  $('#btn-restart').onclick = async () => { toast((await api('/engine/restart', 'POST')).message); setTimeout(pollState, 500); };
  $('#btn-record').onclick = async () => { toast((await api('/action', 'POST', { action: 'record' })).message); pollState(); };
  $('#btn-settings').onclick = () => side && side.kind === 'settings' ? closeSide() : openSide('settings');
  $('#btn-update').onclick = applyUpdate;
  $('#side-close').onclick = closeSide;
  $('#side-backdrop').onclick = closeSide;
  $('#side-body').addEventListener('change', () => { if (side && side.kind === 'fx') refreshNode(side.id); });
  setupCanvas();

  document.addEventListener('keydown', async e => {
    if (isTyping()) return;
    if ((e.ctrlKey || e.metaKey) && !e.altKey) {
      const k = e.key.toLowerCase();
      if (k === 'z' && !e.shiftKey) { e.preventDefault(); undo(); return; }
      if (k === 'y' || (k === 'z' && e.shiftKey)) { e.preventDefault(); redo(); return; }
    }
    if (e.key === 'Escape' && paint.on) { setPaint(false); return; }
    if (e.key === 'Escape' && side && S.panelsInMiddle) { closeSide(); return; }
    if ((e.key === 'Delete' || e.key === 'Backspace') && sel) {
      e.preventDefault();
      if (sel.kind === 'node') removeNode(sel.id); else removeLink(sel.id);
      return;
    }
    // In-window hotkeys (when the system can't do global ones).
    if (ST && !ST.hotkeysGlobal) {
      const c = comboFromEvent(e);
      if (!c) return;
      const b = S.hotkeys.find(h => normCombo(h.keys) === normCombo(c));
      if (b && (b.action === 'ptt' || b.action === 'ptm')) {
        e.preventDefault();
        if (e.repeat || heldKeys.has(e.code)) return;
        heldKeys.set(e.code, b);
        api('/hold', 'POST', { action: b.action, target: b.target, down: true }).then(pollState).catch(() => { });
        return;
      }
      if (b) {
        e.preventDefault();
        const r = await api('/action', 'POST', { action: b.action, target: b.target });
        toast(r.message);
        pollState();
      }
    }
  });

  const release = code => {
    const b = heldKeys.get(code);
    if (!b) return;
    heldKeys.delete(code);
    api('/hold', 'POST', { action: b.action, target: b.target, down: false }).then(pollState).catch(() => { });
  };
  document.addEventListener('keyup', e => release(e.code));
  window.addEventListener('blur', () => [...heldKeys.keys()].forEach(release)); // don't get stuck "held"

  $('#btn-undo').onclick = undo;
  $('#btn-redo').onclick = redo;
  $('#btn-muteall').onclick = () => { S.muteAll = !S.muteAll; save(); renderTopbar(); toast(S.muteAll ? 'Everything muted (recorders keep going).' : 'Unmuted.'); };
  historyReset();
  maybeShowWizard();

  setInterval(pollState, 1000);
  setInterval(async () => { if (await loadDevices()) renderNodes(); }, 8000);
  // Coming back from minimized: a hidden window's timers are slowed right down (to once a minute after
  // a while), so catch up at once instead of showing old state until the next tick.
  document.addEventListener('visibilitychange', () => {
    if (document.hidden) return;
    pollState();
    drawWires();
    if (eqx && eqx.resize) eqx.resize();
    if (rpx && rpx.resize) rpx.resize();
  });
  pollMeters();
  pollSpectrum();
  pollExpertMeters();
  pollEchoMeters();
}

init().catch(e => {
  document.body.innerHTML = `<p style="padding:40px">Couldn't load SoundSocket: ${e.message}</p>`;
});

// ---------- Instant replay editor: grab, trim, play out ----------

let rpx = null; // { n, take, edit, canvas, ... }

const fmtSec = s => s < 60 ? `${s.toFixed(1)} s` : `${Math.floor(s / 60)}:${(s % 60).toFixed(1).padStart(4, '0')}`;

async function openReplayEditor(n) {
  closeReplayEditor();
  let take;
  try { take = await api(`/replay/${n.id}`); } catch (e) { toast(e.message); return; }
  if (!take.seconds) {
    try { take = await api(`/replay/${n.id}/grab`, 'POST'); }
    catch (e) { toast((e.message || '').replace(/^"|"$/g, '') || 'Nothing to grab yet.'); return; }
  }
  const box = el('div', { class: 'eqx rpx' });
  const canvas = el('canvas', { class: 'eqx-canvas rpx-canvas' });
  const info = el('span', { class: 'muted rpx-info' });
  const times = el('div', { class: 'rpx-times' });
  const status = el('div', { class: 'rpx-status' });
  const playBtn = el('button', { class: 'btn accent rpx-play', title: 'Play the trimmed part out of this node\'s socket (Space)', onclick: () => rpxPlay() }, '▶ Play out');
  const stopBtn = el('button', { class: 'btn', title: 'Stop (Space)', onclick: () => rpxStop() }, '■ Stop');
  const mk = (label, min, max, step, key, fmt, title) => {
    const val = el('span', { class: 'val' });
    const input = el('input', { type: 'range', min, max, step, title,
      oninput: e => { rpx.edit[key] = +e.target.value; val.textContent = fmt(rpx.edit[key]); rpxChanged(); },
      ondblclick: e => { rpx.edit[key] = 0; e.target.value = 0; val.textContent = fmt(0); rpxChanged(); } });
    rpxSliders.push(() => { input.value = rpx.edit[key]; val.textContent = fmt(rpx.edit[key]); });
    return el('label', { class: 'rpx-slider' }, el('span', {}, label), input, val);
  };
  rpxSliders = [];
  const boards = () => S.graph.nodes.filter(x => x.type === 'soundboard');
  const boardSel = el('select', { class: 'small', title: 'Which soundboard gets the new sound button' });
  const fillBoards = () => {
    boardSel.innerHTML = '';
    for (const b of boards()) boardSel.append(el('option', { value: b.id }, b.name));
    boardSel.append(el('option', { value: '__new' }, '+ New soundboard'));
  };
  fillBoards();

  box.append(
    el('div', { class: 'eqx-head' },
      el('b', {}, `⏪ ${n.name}`), el('span', { class: 'muted' }, 'Replay editor'), info,
      el('div', { class: 'grow' }),
      el('button', { class: 'btn small', title: 'Throw this copy away and take what the replay has now', onclick: rpxGrab }, '⟳ Grab newest'),
      el('button', { class: 'btn small accent', onclick: closeReplayEditor }, 'Done')),
    el('div', { class: 'eqx-body' }, canvas, times,
      el('div', { class: 'eqx-hint' }, 'Drag the yellow edges to trim · drag across the wave to pick a part · double-click for all of it · Space plays/stops')),
    el('div', { class: 'rpx-bar' },
      el('div', { class: 'rpx-group' }, playBtn, stopBtn),
      el('div', { class: 'rpx-group col' },
        mk('Volume', -24, 24, 0.5, 'gainDb', fmtDb, 'Volume of the clip (double-click for 0 dB)'),
        el('button', { class: 'btn small', title: 'Make the loudest bit of the trimmed part just below the maximum', onclick: rpxLoudest }, '⇡ As loud as it can go')),
      el('div', { class: 'rpx-group col' },
        mk('Fade in', 0, 3000, 10, 'fadeInMs', v => `${(v / 1000).toFixed(2)} s`, 'Fades in from silence at the start (double-click for none)'),
        mk('Fade out', 0, 3000, 10, 'fadeOutMs', v => `${(v / 1000).toFixed(2)} s`, 'Fades out to silence at the end (double-click for none)')),
      el('div', { class: 'rpx-group col' },
        el('button', { class: 'btn', title: 'Save the trimmed part as a .wav in your recordings folder', onclick: rpxSave }, '💾 Save as file'),
        el('div', { class: 'rpx-row' },
          el('button', { class: 'btn', title: 'Make the trimmed part a button on a soundboard', onclick: () => rpxToBoard(boardSel.value) }, '➕ Add to soundboard'), boardSel)),
      status));
  document.body.append(box);
  rpx = { n, take, edit: { ...take.edit }, canvas, info, times, status, playBtn, box, drag: null, pos: null, version: take.version, saveTimer: 0, fillBoards };
  const resize = () => {
    const r = canvas.getBoundingClientRect(), dpr = window.devicePixelRatio || 1;
    canvas.width = Math.round(r.width * dpr); canvas.height = Math.round(r.height * dpr);
    drawRpx();
  };
  rpx.resize = resize;
  window.addEventListener('resize', resize);
  canvas.addEventListener('mousedown', rpxDown);
  canvas.addEventListener('mousemove', rpxHover);
  canvas.addEventListener('dblclick', () => { rpx.edit.start = 0; rpx.edit.end = rpx.take.seconds; rpxChanged(); });
  rpxSliders.forEach(f => f());
  rpxInfo();
  requestAnimationFrame(resize);
  rpxCheckWires();
  rpxPoll();
}
let rpxSliders = [];

function closeReplayEditor() {
  if (!rpx) return;
  window.removeEventListener('resize', rpx.resize);
  if (rpx.saveTimer) { clearTimeout(rpx.saveTimer); rpxSendEdit(); }
  rpx.box.remove();
  rpx = null;
}

function rpxInfo() {
  const t = rpx.take, ago = Math.max(0, (Date.now() - new Date(t.grabbedAt)) / 1000);
  rpx.info.textContent = `· ${fmtSec(t.seconds)} grabbed ${ago < 60 ? Math.round(ago) + ' s' : Math.round(ago / 60) + ' min'} ago`;
}

function rpxCheckWires() {
  const out = S.graph.links.filter(l => l.from === rpx.n.id);
  rpx.status.textContent = out.length ? `Plays into: ${out.map(l => (nodeById(l.to) || {}).name).filter(Boolean).join(', ')}`
    : '⚠ Nothing is wired to this node\'s right socket yet, so playing won\'t be heard. Wire it to your headphones or Discord.';
  rpx.status.classList.toggle('warn', !out.length);
}

async function rpxGrab() {
  try {
    const t = await api(`/replay/${rpx.n.id}/grab`, 'POST');
    rpx.take = t; rpx.edit = { ...t.edit }; rpx.version = t.version; rpx.pos = null;
    rpxSliders.forEach(f => f()); rpxInfo(); drawRpx();
    toast(`Grabbed the last ${fmtSec(t.seconds)}.`);
  } catch (e) { toast((e.message || '').replace(/^"|"$/g, '')); }
}

/** Trimmed range, kept tidy (start before end, inside the take). */
function rpxRange() {
  const len = rpx.take.seconds, e = rpx.edit;
  let a = Math.max(0, Math.min(e.start || 0, len)), b = e.end > 0 ? Math.min(e.end, len) : len;
  if (b < a) [a, b] = [b, a];
  return { a, b };
}

function rpxChanged() {
  drawRpx();
  // Tell SoundSocket soon, so the Play replay hotkey plays the same trim.
  clearTimeout(rpx.saveTimer);
  rpx.saveTimer = setTimeout(rpxSendEdit, 250);
}

function rpxEditBody() {
  const { a, b } = rpxRange();
  return { ...rpx.edit, start: a, end: b };
}

async function rpxSendEdit() {
  if (!rpx) return;
  rpx.saveTimer = 0;
  try { await api(`/replay/${rpx.n.id}/edit`, 'POST', rpxEditBody()); } catch { }
}

async function rpxPlay() {
  try {
    const r = await api(`/replay/${rpx.n.id}/play`, 'POST', rpxEditBody());
    toast(r.message);
    rpxPoll();
  } catch (e) { toast(e.message); }
}

async function rpxStop() {
  try { await api(`/replay/${rpx.n.id}/stop`, 'POST'); } catch { }
  if (rpx) { rpx.pos = null; drawRpx(); }
}

async function rpxLoudest() {
  const { a, b } = rpxRange();
  try {
    const { peak } = await api(`/replay/${rpx.n.id}/peak?start=${a}&end=${b}`);
    if (!(peak > 0.0001)) { toast('That part is silent.'); return; }
    rpx.edit.gainDb = Math.max(-24, Math.min(24, Math.round(20 * Math.log10(0.89 / peak) * 2) / 2)); // about -1 dB below the top
    rpxSliders.forEach(f => f()); rpxChanged();
  } catch (e) { toast(e.message); }
}

async function rpxSave() {
  try {
    const r = await api(`/replay/${rpx.n.id}/save`, 'POST', rpxEditBody());
    notify('Clip saved', r.message.replace(/^💾\s*/, ''), [{ label: 'OK' }, { label: 'Open folder', primary: true, onClick: () => api('/recordings/open', 'POST') }], 'ok');
  } catch (e) { toast((e.message || '').replace(/^"|"$/g, '')); }
}

async function rpxToBoard(boardId) {
  let file;
  try { ({ file } = await api(`/replay/${rpx.n.id}/sound`, 'POST', rpxEditBody())); }
  catch (e) { toast((e.message || '').replace(/^"|"$/g, '')); return; }
  let b = nodeById(boardId);
  if (!b || b.type !== 'soundboard') {
    addNode2('soundboard', {});
    b = S.graph.nodes[S.graph.nodes.length - 1];
  }
  const now = new Date();
  (b.clips || (b.clips = [])).push({ id: uid(), name: `Replay ${now.getHours()}:${String(now.getMinutes()).padStart(2, '0')}`, file, volumeDb: 0 });
  save();
  refreshNode(b.id);
  rpx.fillBoards();
  toast(`Added to "${b.name}". Rename it or give it a hotkey there.`);
}

async function rpxPoll() {
  if (!rpx || rpx.polling) return;
  const me = rpx; // this editor; a reopened editor gets its own loop
  me.polling = true;
  for (let i = 0; rpx === me; i++) { // runs for as long as this editor is open
    let position = null;
    try { ({ position } = await api(`/replay/${me.n.id}/position`)); }
    catch { await new Promise(r => setTimeout(r, 1000)); continue; } // SoundSocket busy or restarting: try again
    if (rpx !== me) break;
    me.pos = position;
    me.playBtn.classList.toggle('playing', position != null);
    drawRpx();
    if (i % 20 === 0) { rpxInfo(); rpxCheckWires(); }
    await new Promise(r => setTimeout(r, position != null ? 40 : 300));
  }
  me.polling = false;
}

const rpxX = s => s / rpx.take.seconds * rpx.canvas.clientWidth;
const rpxT = x => Math.max(0, Math.min(rpx.take.seconds, x / rpx.canvas.clientWidth * rpx.take.seconds));

function rpxHit(x) {
  const { a, b } = rpxRange();
  if (Math.abs(x - rpxX(a)) < 9) return 'start';
  if (Math.abs(x - rpxX(b)) < 9) return 'end';
  return null;
}

function rpxHover(e) {
  if (!rpx || rpx.drag) return;
  const x = e.clientX - rpx.canvas.getBoundingClientRect().left;
  rpx.canvas.style.cursor = rpxHit(x) ? 'ew-resize' : 'crosshair';
}

function rpxDown(e) {
  const r = rpx.canvas.getBoundingClientRect();
  const x0 = e.clientX - r.left;
  const hit = rpxHit(x0);
  const t0 = rpxT(x0);
  const move = ev => {
    if (!rpx) return;
    const t = rpxT(ev.clientX - r.left);
    if (hit === 'start') rpx.edit.start = Math.min(t, rpxRange().b - 0.05);
    else if (hit === 'end') rpx.edit.end = Math.max(t, rpxRange().a + 0.05);
    else if (Math.abs(t - t0) > 0.02) { rpx.edit.start = Math.min(t0, t); rpx.edit.end = Math.max(t0, t); }
    rpxChanged();
  };
  const up = () => { document.removeEventListener('mousemove', move); document.removeEventListener('mouseup', up); if (rpx) rpx.drag = null; };
  rpx.drag = hit || 'pick';
  document.addEventListener('mousemove', move);
  document.addEventListener('mouseup', up);
}

function drawRpx() {
  if (!rpx) return;
  const c = rpx.canvas, ctx = c.getContext('2d'), dpr = window.devicePixelRatio || 1;
  const W = c.clientWidth, H = c.clientHeight;
  if (!W || !H) return;
  ctx.setTransform(dpr, 0, 0, dpr, 0, 0);
  ctx.clearRect(0, 0, W, H);
  const peaks = rpx.take.peaks, len = rpx.take.seconds, mid = H / 2, amp = H * 0.42;
  const { a, b } = rpxRange(), xa = rpxX(a), xb = rpxX(b);
  const e = rpx.edit, gain = Math.pow(10, (e.gainDb || 0) / 20);

  // time grid
  ctx.fillStyle = 'rgba(255,255,255,.35)'; ctx.font = '11px system-ui'; ctx.strokeStyle = 'rgba(255,255,255,.06)';
  const step = [0.5, 1, 2, 5, 10, 15, 30, 60].find(s => W / (len / s) > 70) || 120;
  for (let t = 0; t <= len; t += step) { const x = rpxX(t); ctx.beginPath(); ctx.moveTo(x, 0); ctx.lineTo(x, H); ctx.stroke(); ctx.fillText(fmtSec(t), x + 3, H - 8); }

  // trimmed area
  ctx.fillStyle = 'rgba(246,224,94,.06)'; ctx.fillRect(xa, 0, xb - xa, H);

  // gain envelope (volume and fades) as a multiplier for each slice
  const fin = (e.fadeInMs || 0) / 1000, fout = (e.fadeOutMs || 0) / 1000;
  const env = t => {
    if (t < a || t > b) return 1;
    let g = gain;
    if (fin > 0 && t - a < fin) g *= Math.sin((t - a) / fin * Math.PI / 2);
    if (fout > 0 && b - t < fout) g *= Math.sin((b - t) / fout * Math.PI / 2);
    return g;
  };
  const n = peaks.length;
  for (let i = 0; i < n; i++) {
    const t = (i + 0.5) / n * len, x = i / n * W, w = Math.max(1, W / n);
    const inside = t >= a && t <= b;
    const p = Math.min(1, peaks[i] * (inside ? env(t) : 1));
    const clip = inside && peaks[i] * env(t) > 1;
    ctx.fillStyle = clip ? '#fc8181' : inside ? '#63b3ed' : 'rgba(99,179,237,.22)';
    ctx.fillRect(x, mid - p * amp, w, Math.max(1, p * amp * 2));
  }

  // fade curves
  ctx.strokeStyle = 'rgba(246,224,94,.8)'; ctx.lineWidth = 1.5; ctx.beginPath();
  for (let x = xa; x <= xb; x += 2) { const g = Math.min(1.2, env(rpxT(x)) / Math.max(gain, 1e-6)); const y = mid - amp - 6 + (1 - g) * amp; x === xa ? ctx.moveTo(x, y) : ctx.lineTo(x, y); }
  if (fin > 0 || fout > 0) ctx.stroke();

  // dim outside the trim, then handles
  ctx.fillStyle = 'rgba(0,0,0,.45)'; ctx.fillRect(0, 0, xa, H); ctx.fillRect(xb, 0, W - xb, H);
  for (const x of [xa, xb]) {
    ctx.fillStyle = '#f6e05e'; ctx.fillRect(x - 1.5, 0, 3, H);
    ctx.beginPath(); ctx.moveTo(x - 7, 0); ctx.lineTo(x + 7, 0); ctx.lineTo(x, 10); ctx.closePath(); ctx.fill();
  }

  // playhead
  if (rpx.pos != null) { const x = rpxX(rpx.pos); ctx.fillStyle = '#fff'; ctx.fillRect(x - 1, 0, 2, H); }

  rpx.times.textContent = `Start ${fmtSec(a)}   ·   End ${fmtSec(b)}   ·   Length ${fmtSec(b - a)}`;
}

document.addEventListener('keydown', e => {
  if (!rpx) return;
  if (e.key === 'Escape') { e.stopImmediatePropagation(); closeReplayEditor(); return; }
  if (isTyping()) return;
  if (e.key === ' ' || e.code === 'Space') { e.preventDefault(); e.stopImmediatePropagation(); rpx.pos != null ? rpxStop() : rpxPlay(); }
}, true);
