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
try { const v = JSON.parse(localStorage.getItem('soundsocket.view')); if (v && isFinite(v.x) && isFinite(v.y) && isFinite(v.z)) view = v; } catch { }
const clamp = (v, a, b) => Math.min(b, Math.max(a, v));

function applyView() {
  $('#world').style.transform = `translate(${view.x}px, ${view.y}px) scale(${view.z})`;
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
  const isBackground = t => ['canvas', 'world', 'nodes', 'wires'].includes(t.id);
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
  gate:       { label: 'Noise gate',      icon: '🚪', kind: 'fx' },
  eq:         { label: 'Equalizer',       icon: '🎚', kind: 'fx' },
  compressor: { label: 'Compressor',      icon: '🗜', kind: 'fx' },
  limiter:    { label: 'Limiter',         icon: '🧱', kind: 'fx' },
  denoise:    { label: 'Noise suppression', icon: '🧹', kind: 'fx' },
  ducker:     { label: 'Ducker',          icon: '🦆', kind: 'fx' },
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
  micsend:    { label: 'Virtual mic',     icon: '🔌', kind: 'dst' },
  note:       { label: 'Note',            icon: '📝', kind: 'note' },
};
const hasOut = type => !!TYPES[type] && TYPES[type].kind !== 'dst'; // socket on the right
const hasIn = type => !!TYPES[type] && TYPES[type].kind !== 'src';  // socket on the left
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
};
const BAND_TYPES = { highpass: 'Low cut', lowshelf: 'Low shelf', peak: 'Peak', highshelf: 'High shelf', lowpass: 'High cut' };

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
  clearTimeout(saveTimer);
  savePending = true;
  saveTimer = setTimeout(async () => {
    try { knownRevision = (await api('/settings', 'PUT', S)).revision; }
    catch (e) { toast('Couldn\'t save: ' + e.message); }
    finally { savePending = false; }
  }, 200);
}

function defaultFx() {
  return {
    gate: { enabled: false, thresholdDb: -45, attackMs: 2, holdMs: 120, releaseMs: 150, rangeDb: -80 },
    eq: { enabled: false, bands: defaultBands() },
    compressor: { enabled: false, thresholdDb: -18, ratio: 3, attackMs: 10, releaseMs: 150, makeupDb: 0 },
    limiter: { ceilingDb: -1, releaseMs: 80 },
    denoise: { amount: 1, reductionDb: -20 },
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
    switch: { on: true, fadeMs: 15 },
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
  const box = $('#nodes');
  box.innerHTML = '';
  for (const n of S.graph.nodes) box.append(nodeEl(n));
  drawWires();
}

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
        if (n.type === 'micsend' && DEFAULT_MICSEND_NAMES.has(n.name)) { n.name = micsendName(n); renderNodes(); }
        save();
      } });
      s.append(el('option', { value: '' }, n.type === 'app' ? '— pick an app —' : 'System default'));
      let found = !n.deviceId;
      for (const d of list) {
        s.append(el('option', { value: d.id, selected: d.id === n.deviceId }, d.name + (d.isDefault ? ' (default)' : '')));
        if (d.id === n.deviceId) found = true;
      }
      if (!found) s.append(el('option', { value: n.deviceId, selected: true }, n.deviceId + ' (not found)'));
      body.append(s);
    }
    if (n.type === 'recorder') body.append(el('div', { class: 'note' }, 'Press Record to save what\'s wired in here.'));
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
      type: 'range', min: -60, max: 12, step: 0.5, value: n.gainDb, title: 'Volume (double-click for 0 dB)',
      oninput: e => { n.gainDb = +e.target.value; val.textContent = fmtDb(n.gainDb); save(); },
      ondblclick: e => { n.gainDb = 0; e.target.value = 0; val.textContent = fmtDb(0); save(); },
    });
    body.append(el('div', { class: 'node-row' }, gain, val));

    const row = el('div', { class: 'node-row' });
    row.append(toggleBtn('Mute', 'mute', n.muted, v => n.muted = v));
    if (t.kind === 'src' && S.monitorEnabled) row.append(toggleBtn('Monitor', '', n.monitor, v => n.monitor = v));
    body.append(row);
  }
  body.append(el('div', { class: 'meter' }, el('i', { 'data-meter': n.id })));
  if (err) body.append(el('div', { class: 'node-err' }, '⚠ ' + err));

  div.append(head, body);
  if (hasIn(n.type)) div.append(el('div', { class: 'port in', title: n.type === 'ducker' ? 'Main input: the sound to turn down (music, game…)' : 'Drop a wire here' }));
  if (n.type === 'ducker') div.append(el('div', { class: 'port in trig', title: 'Trigger: wire your mic here' }));
  if (hasOut(n.type)) div.append(el('div', { class: `port out ${t.kind === 'fx' ? 'fxport' : ''}`, title: 'Drag to a pedal or destination', onmousedown: e => startWire(e, n) }));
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
  if (n.type === 'eq') kids.push(eqMini(n));
  if (n.type === 'denoise') kids.push(
    knob('Amount', n, f.denoise, 'amount', 0, 2, 0.05, fmtPct),
    knob('Max cut', n, f.denoise, 'reductionDb', -40, -3, 1, fmtDb));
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
    const on = f.switch.on;
    kids.push(
      el('button', { class: `bigswitch ${on ? '' : 'off'}`, title: 'Click or press the hotkey to switch',
        onclick: e => { e.stopPropagation(); f.switch.on = !f.switch.on; save(); refreshNode(n.id); syncSide(n); } },
        on ? 'ON' : 'OFF', el('small', {}, on ? 'audio passes through' : 'silent')),
      hotkeyField('Hotkey', 'switch', n));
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
function hotkeyField(label, action, n) {
  const binding = S.hotkeys.find(h => h.action === action && h.target === n.id);
  const input = el('input', { type: 'text', readonly: true, value: binding ? binding.keys : '',
    placeholder: 'click, then press keys', title: 'Click here, then press the key combo (Esc to cancel)' });
  input.addEventListener('mousedown', e => e.stopPropagation());
  input.addEventListener('keydown', e => {
    e.preventDefault();
    if (e.key === 'Escape') { input.blur(); return; }
    const c = comboFromEvent(e);
    if (!c) return;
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
const nodeSize = type => TYPES[type] && TYPES[type].kind === 'note' ? { w: 200, h: 110 } : { w: NODE_W, h: 190 };

/** True if a node at (x, y) would overlap an existing one. */
function spotTaken(x, y, size) {
  const pad = 16;
  return S.graph.nodes.some(o => {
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
  S.graph.nodes = S.graph.nodes.filter(n => n.id !== id);
  S.graph.links = S.graph.links.filter(l => l.from !== id && l.to !== id);
  if (side && side.id === id) closeSide();
  sel = null;
  save();
  renderNodes();
}

function removeLink(id) {
  S.graph.links = S.graph.links.filter(l => l.id !== id);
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
  const sx = e.clientX, sy = e.clientY, ox = n.x, oy = n.y;
  const move = ev => {
    n.x = snap(Math.max(0, Math.round(ox + (ev.clientX - sx) / view.z)));
    n.y = snap(Math.max(0, Math.round(oy + (ev.clientY - sy) / view.z)));
    div.style.left = n.x + 'px';
    div.style.top = n.y + 'px';
    drawWires();
  };
  const up = () => {
    document.removeEventListener('mousemove', move);
    document.removeEventListener('mouseup', up);
    if (n.x !== ox || n.y !== oy) save();
  };
  document.addEventListener('mousemove', move);
  document.addEventListener('mouseup', up);
}

// ---------- Wires ----------

const portPos = (n, out, port) => ({ x: n.x + (out ? NODE_W + 1 : -1), y: n.y + (port === 'side' ? 53 : 23) });
function pathD(a, b) {
  const dx = Math.max(60, Math.abs(b.x - a.x) / 2);
  return `M${a.x},${a.y} C${a.x + dx},${a.y} ${b.x - dx},${b.y} ${b.x},${b.y}`;
}

function drawWires() {
  const svg = $('#wires');
  svg.innerHTML = '';
  for (const l of S.graph.links) {
    const a = nodeById(l.from), b = nodeById(l.to);
    if (!a || !b) continue;
    const d = pathD(portPos(a, true), portPos(b, false, l.toPort));
    const p = svgEl('path', { d, 'data-link': l.id, class: `${l.toPort === 'side' ? 'side' : ''} ${l.muted ? 'muted' : ''} ${sel && sel.kind === 'link' && sel.id === l.id ? 'selected' : ''}` });
    if (l.color) p.style.stroke = l.color;
    const hit = svgEl('path', { d, class: 'hit', 'data-link': l.id });
    hit.addEventListener('mousedown', e => { e.stopPropagation(); select('link', l.id); openSide('link', l.id); });
    svg.append(p, hit);
  }
}

function startWire(e, n) {
  e.stopPropagation();
  e.preventDefault();
  const svg = $('#wires');
  const temp = svgEl('path', { class: 'temp' });
  svg.append(temp);
  const a = portPos(n, true);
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
    if (!hasIn(to.type)) { toast('That one has no input. Wires go into pedals (🚪 🎚 🗜 🧱) or destinations (🎧 ⏺).'); return; }
    if (reaches(to.id, n.id)) { toast('That would make a loop, so it wasn\'t connected.'); return; }
    // Ducker: dropping on (or next to) the pink socket wires the trigger.
    let toPort = null;
    if (to.type === 'ducker') {
      const localY = toWorld(ev.clientX, ev.clientY).y - to.y;
      if (target.closest('.port.trig') || (!target.closest('.port.in') && localY > 38 && localY < 72)) toPort = 'side';
    }
    if (S.graph.links.some(l => l.from === n.id && l.to === to.id && (l.toPort || null) === toPort)) return;
    const link = { id: uid(), from: n.id, to: to.id, gainDb: 0, muted: false, toPort };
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
function closeSide() { side = null; $('#side').classList.add('hidden'); }

function renderSide() {
  if (!side) return closeSide();
  const body = $('#side-body');
  body.innerHTML = '';
  $('#side').classList.remove('hidden');
  if (side.kind === 'fx') {
    const n = nodeById(side.id);
    if (!n) return closeSide();
    $('#side-title').textContent = `${n.name} · Effects`;
    renderFx(body, n);
  } else if (side.kind === 'link') {
    const l = linkById(side.id);
    if (!l) return closeSide();
    $('#side-title').textContent = 'Wire';
    renderLink(body, l);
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

function renderFx(body, n) {
  const f = n.fx;
  body.append(el('label', { class: 'check' },
    el('input', { type: 'checkbox', checked: !n.bypass, onchange: e => { n.bypass = !e.target.checked; save(); refreshNode(n.id); } }),
    'Pedal on (untick to bypass)'));

  if (n.type === 'gate') {
    const g = f.gate;
    body.append(section('Noise gate', null, null,
      el('div', { class: 'note' }, 'Silences quiet background noise (fans, keyboard) between words. Put it first in the chain.'),
      slider('Threshold', g, 'thresholdDb', -80, 0, 1, fmtDb),
      slider('Attack', g, 'attackMs', 0.1, 50, 0.1, fmtMs),
      slider('Hold', g, 'holdMs', 0, 1000, 10, fmtMs),
      slider('Release', g, 'releaseMs', 5, 2000, 5, fmtMs),
      slider('Closed level', g, 'rangeDb', -80, 0, 1, v => v <= -80 ? 'silent' : fmtDb(v))));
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
      el('div', { class: 'note' }, 'Shape the tone. Low cut at 80 Hz is great for mics.'),
      bands,
      el('button', { class: 'btn small', onclick: () => { eq.bands = defaultBands(); save(); renderSide(); refreshNode(n.id); } }, 'Reset EQ')));
  }

  if (n.type === 'compressor') {
    const c = f.compressor;
    body.append(section('Compressor', null, null,
      el('div', { class: 'note' }, 'Evens out volume: loud parts get turned down. Raise Makeup to bring the level back up.'),
      slider('Threshold', c, 'thresholdDb', -60, 0, 1, fmtDb),
      slider('Ratio', c, 'ratio', 1, 20, 0.5, fmtRatio),
      slider('Attack', c, 'attackMs', 0.1, 100, 0.1, fmtMs),
      slider('Release', c, 'releaseMs', 10, 2000, 10, fmtMs),
      slider('Makeup', c, 'makeupDb', 0, 24, 0.5, fmtDb)));
  }

  if (n.type === 'denoise') {
    const d = f.denoise;
    body.append(section('Noise suppression', null, null,
      el('div', { class: 'note' }, 'Learns what your steady background noise sounds like (fans, hiss, hum) and turns it down. Give it a second or two of quiet to learn. Put it before a gate or compressor. Adds about 5 ms of delay.'),
      slider('Amount', d, 'amount', 0, 2, 0.05, fmtPct),
      slider('Max cut', d, 'reductionDb', -40, -3, 1, fmtDb),
      el('div', { class: 'note' }, 'If your voice sounds watery or robotic, lower Amount or make Max cut smaller (closer to 0).')));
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
      el('div', { class: 'note' }, 'Audio passes through while it\'s ON. One press of the hotkey turns it OFF (silent), the next press turns it back ON. It fades quickly, so there\'s no click.'),
      check('On (audio passes through)', w, 'on'),
      slider('Fade time', w, 'fadeMs', 1, 500, 1, fmtMs),
      hotkeyField('Hotkey', 'switch', n)));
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

function renderSettings(body) {
  body.append(section('Canvas', null, null,
    check('Snap pedals to the grid when dragging', S, 'snapToGrid')));

  body.append(section('General', null, null,
    check('Start SoundSocket when I log in', S, 'autoStart'),
    check('…and keep the window closed (runs in the background)', S, 'startInBackground'),
    check('Check for updates when SoundSocket starts', S, 'checkUpdatesOnStart')));

  const monSel = el('select', { onchange: e => { S.monitorDeviceId = e.target.value || null; save(); } },
    el('option', { value: '' }, 'System default'),
    ...D.outputs.map(d => el('option', { value: d.id, selected: d.id === S.monitorDeviceId }, d.name)));
  body.append(section('Audio monitoring', S, 'monitorEnabled',
    el('div', { class: 'note' }, 'Lets you listen to any source (e.g. your own mic) in your headphones. Turn on "Monitor" on a node.'),
    el('div', { class: 'field wide' }, el('label', {}, 'Listen on'), monSel)));

  body.append(section('Recording', null, null,
    el('div', { class: 'field wide' }, el('label', {}, 'Save to'),
      el('input', { type: 'text', value: S.recordingsFolder || '', placeholder: P ? P.recordings : '',
        onchange: e => { S.recordingsFolder = e.target.value.trim() || null; save(); } })),
    el('button', { class: 'btn small', onclick: () => api('/recordings/open', 'POST') }, 'Open recordings folder')));

  // Hotkeys
  const hk = el('div', {});
  const targets = action => action === 'link'
    ? S.graph.links.map(l => ({ id: l.id, name: `${(nodeById(l.from) || {}).name} → ${(nodeById(l.to) || {}).name}` }))
    : S.graph.nodes.filter(n => action === 'monitor' ? hasOut(n.type) : action === 'bypass' ? TYPES[n.type].kind === 'fx'
        : action === 'switch' ? (n.type === 'switch' || n.type === 'fader')
        : (action === 'faderup' || action === 'faderdown') ? n.type === 'fader' : TYPES[n.type].kind !== 'note')
        .map(n => ({ id: n.id, name: n.name }));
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
    if (['mute', 'monitor', 'link', 'bypass', 'switch', 'faderup', 'faderdown'].includes(b.action)) {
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
    el('button', { class: 'btn small', onclick: () => { S.hotkeys.push({ keys: '', action: 'record', target: null }); save(); renderSide(); } }, '+ Add hotkey')));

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

  body.append(section('About', null, null,
    el('div', { class: 'note' }, ST ? `Audio system: ${ST.platform}` : ''),
    P ? el('div', { class: 'note' }, `Settings: ${P.settings}`) : null,
    P ? el('div', { class: 'note' }, `Log: ${P.log}`) : null,
    el('button', { class: 'btn small danger', onclick: async () => {
      if (!confirm('Quit SoundSocket? All audio routing stops.')) return;
      await api('/quit', 'POST');
      document.body.innerHTML = '<p style="padding:40px">SoundSocket has closed. You can close this window.</p>';
    } }, 'Quit SoundSocket')));
}

async function saveAndReloadDevices() {
  clearTimeout(saveTimer);
  knownRevision = (await api('/settings', 'PUT', S)).revision;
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
  else if (u.available) notify(`Update available: v${u.latest}`, 'A new version of SoundSocket is ready.', [
    { label: 'Later' }, { label: 'Update now', primary: true, onClick: applyUpdate }]);
  else notify('You\'re up to date', `SoundSocket v${u.current} is the newest version.`, [], 'ok');
}

async function applyUpdate() {
  if (!confirm(`Update SoundSocket to ${ST.update.latest}? Audio stops for a few seconds while it restarts.`)) return;
  toast('Downloading update…');
  const r = await api('/update/apply', 'POST').catch(e => ({ ok: false, error: e.message }));
  if (!r.ok) { toast(r.error || 'Update failed.'); return; }
  toast('Installing… SoundSocket will be back in a few seconds.');
  const old = ST.version;
  const started = Date.now();
  const tick = async () => {
    try {
      const p = await api('/ping');
      if (p.version !== old) { location.reload(); return; }
    } catch { /* restarting */ }
    if (Date.now() - started > 90000) { toast('SoundSocket didn\'t come back. Start it again from its folder.'); return; }
    setTimeout(tick, 1000);
  };
  setTimeout(tick, 2000);
}

// ---------- Polling ----------

let lastErrors = '';
async function pollState() {
  try {
    ST = await api('/state');
  } catch {
    $('#engine-pill').textContent = 'Not connected';
    $('#engine-pill').className = 'pill bad';
    return;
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
  if (ST.update.available && !pollState.toldUpdate) {
    pollState.toldUpdate = true;
    notify(`Update available: v${ST.update.latest}`, 'A new version of SoundSocket is ready.', [
      { label: 'Later' }, { label: 'Update now', primary: true, onClick: applyUpdate }]);
  }

  const ub = $('#btn-update');
  ub.classList.toggle('hidden', !ST.update.available);
  ub.textContent = `Update to v${ST.update.latest}`;

  // Settings changed somewhere else (e.g. a hotkey muted something): reload them.
  if (knownRevision < 0) knownRevision = ST.revision;
  else if (ST.revision > knownRevision && !savePending) {
    knownRevision = ST.revision;
    S = await api('/settings');
    renderNodes();
    if (side) renderSide();
  }

  const e = JSON.stringify(ST.engine.errors);
  if (e !== lastErrors) { lastErrors = e; renderNodes(); }
}

async function pollSpectrum() {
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
  const b = $('#add-micsend');
  if (!b) return;
  const title = D.isWindows ? (D.vbCableName || 'Virtual mic') : 'SoundSocket Discord Mic';
  const hint = D.isWindows
    ? (D.vbCableName ? 'VB-Cable: Discord picks "CABLE Output" as its mic' : 'Discord (or any app) hears this as a mic')
    : 'Discord picks "SoundSocket Discord Mic" as its mic';
  b.innerHTML = '';
  b.append(el('b', {}, '🔌 ' + title), el('small', {}, hint));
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
  for (const b of [$('#add-app'), $('#add-discord')]) b.classList.toggle('unsupported', !D.supportsAppCapture);
  refreshMicsendButton();
  const sig = JSON.stringify(D) + JSON.stringify(PLUG.mics);
  const changed = sig !== lastDevices;
  lastDevices = sig;
  return changed;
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

  setupPalette();
  $('#btn-restart').onclick = async () => { toast((await api('/engine/restart', 'POST')).message); setTimeout(pollState, 500); };
  $('#btn-record').onclick = async () => { toast((await api('/action', 'POST', { action: 'record' })).message); pollState(); };
  $('#btn-settings').onclick = () => side && side.kind === 'settings' ? closeSide() : openSide('settings');
  $('#btn-update').onclick = applyUpdate;
  $('#side-close').onclick = closeSide;
  $('#side-body').addEventListener('change', () => { if (side && side.kind === 'fx') refreshNode(side.id); });
  setupCanvas();

  document.addEventListener('keydown', async e => {
    const typing = ['INPUT', 'SELECT', 'TEXTAREA'].includes(document.activeElement.tagName);
    if (typing) return;
    if (e.key === 'Escape' && paint.on) { setPaint(false); return; }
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
      if (b) {
        e.preventDefault();
        const r = await api('/action', 'POST', { action: b.action, target: b.target });
        toast(r.message);
        pollState();
      }
    }
  });

  setInterval(pollState, 1000);
  setInterval(async () => { if (await loadDevices()) renderNodes(); }, 8000);
  pollMeters();
  pollSpectrum();
}

init().catch(e => {
  document.body.innerHTML = `<p style="padding:40px">Couldn't load SoundSocket: ${e.message}</p>`;
});
