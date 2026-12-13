'use strict';
const { test } = require('node:test');
const assert = require('node:assert/strict');
const fs = require('node:fs');
const path = require('node:path');
const vm = require('node:vm');

// Execute the actual embedded dashboard script with a small DOM/API boundary.
// Deferred promises control completion order; no elapsed-time sleeps are used.
const html = fs.readFileSync(path.join(__dirname, '../../src/Jellyfin.Plugin.Wgslirp/Configuration/dashboard.html'), 'utf8');
// Replace only the browser module-loader boundary; Node VM fixtures supply its result.
const source = html.match(/<script>([\s\S]*?)<\/script>/)[1].replace('import(ApiClient.getUrl(', 'loadQrModule(ApiClient.getUrl(');
const fallback = 'The request failed. Refresh status before retrying; an interrupted operation may already be saved.';
const uuidPattern = /^[0-9a-f]{8}-[0-9a-f]{4}-4[0-9a-f]{3}-[89ab][0-9a-f]{3}-[0-9a-f]{12}$/;
const endpoints = { publicHost: 'vpn.example.test', publicPort: 51830, listenPort: 51820, virtualAddress: '10.77.0.1',
 virtualPort: 8096, hostAddress: '127.0.0.1', hostPort: 8096, clientSubnet: '10.77.0.0/24', mtu: 1380, keepaliveSeconds: 25, useHttps: false };
const state = (generation = 1) => ({ savedGeneration: generation, enabled: true, policyState: 'applied', appliedGeneration: generation,
 helperState: 'running', listenerPort: 51820, serverPublicKey: 'server', savedEndpoints: { ...endpoints }, hasServerIdentity: true,
 error: null, peers: [{ publicKey: 'client-key', address: '10.77.0.2', revoked: false, endpoint: null, lastHandshakeUnixSec: null,
 receivedBytes: null, sentBytes: null }], intents: [] });
const template = { template: 'PrivateKey = {{CLIENT_PRIVATE_KEY}}', serviceUrl: 'http://10.77.0.1:8096/' };
const deferred = () => {
 let resolve, reject;
 const promise = new Promise((yes, no) => { resolve = yes; reject = no; });
 return { promise, resolve, reject };
};
const flush = async () => { await new Promise(setImmediate); await new Promise(setImmediate); };
class Element {
 constructor() { this.listeners = {}; this.children = []; this.style = {}; this.dataset = {}; this.value = ''; this.checked = false; this.disabled = false; this.textContent = ''; }
 setAttribute(name, value) { this[name] = value; }
 removeAttribute(name) { delete this[name]; }
 showModal() { this.open = true; }
 close() { this.open = false; this.listeners.close?.(); }
 addEventListener(event, listener) { this.listeners[event] = listener; }
 append(...children) { children.forEach(child => { child.parentNode = this; }); this.children.push(...children); }
 remove() { if (this.parentNode) this.parentNode.children = this.parentNode.children.filter(child => child !== this); }
 replaceChildren(...children) { this.children = children; }
 click() {
  // Anchors ignore disabled, including disabled ancestor fieldsets.
  if (this.tagName === 'A' || !this.disabled) {
   const event = { defaultPrevented: false, preventDefault() { this.defaultPrevented = true; } };
   this.listeners.click?.(event); if (!event.defaultPrevented) this.onClick?.(this);
  }
 }
 set innerHTML(_) { throw new Error('Unsafe HTML rendering'); }
}
function harness({ crypto, handler, qrTools } = {}) {
 const elements = Object.fromEntries([...html.matchAll(/id="([^"]+)"/g)].map(match => [match[1], new Element()]));
 const page = elements.wgslirpPage;
 page.querySelector = selector => elements[selector.slice(1)];
 const calls = [], intervals = new Map(), blobs = new Map(), downloads = []; let nextTimer = 0, randomCalls = 0, nextBlob = 0;
 const body = new Element(), browserWindow = new EventTarget();
 elements.wgDownload.tagName = 'A';
 elements.wgDownload.download = 'jellyguard-client.conf';
 elements.wgDownload.onClick = link => { if (link.href) downloads.push({href:link.href,filename:link.download,blob:blobs.get(link.href)}); };
 const defaultCrypto = { getRandomValues(bytes) { randomCalls++; bytes.forEach((_, index) => { bytes[index] = (randomCalls + index * 17) & 255; }); return bytes; } };
 const context = { window: browserWindow,
  document: { body, getElementById: id => elements[id], createElement: tag => {
   const element = new Element();
   if (tag === 'a') element.onClick = link => { assert.equal(link.parentNode, body); downloads.push({ href: link.href, filename: link.download, blob: blobs.get(link.href) }); };
   return element;
  } }, crypto: crypto ?? defaultCrypto,
  btoa: text => Buffer.from(text, 'binary').toString('base64'),
  loadQrModule: async () => ({default:qrTools}),
  Map, Set, Symbol, Uint8Array, Blob, URL: { createObjectURL(blob) { const url = 'blob:fixture-' + ++nextBlob; blobs.set(url, blob); return url; }, revokeObjectURL(url) { blobs.delete(url); } },
  setInterval(callback, milliseconds) { assert.equal(milliseconds, 10000); intervals.set(++nextTimer, callback); return nextTimer; },
  clearInterval(id) { intervals.delete(id); },
  ApiClient: { getUrl: (route, query) => route + (query ? '?' + new URLSearchParams(query) : ''), ajax(request) {
   const call = { ...request, body: request.data === undefined ? undefined : JSON.parse(request.data) }; calls.push(call);
   return Promise.resolve().then(() => handler ? handler(call) : state());
  } },
 };
 vm.runInNewContext(source, context, { filename: 'dashboard.html' });
 return {
  browserWindow, elements, calls, intervals, blobs, downloads, body, get randomCalls() { return randomCalls; },
  async show() { page.listeners.pageshow(); await flush(); },
  hide() { page.listeners.pagehide(); },
  async click(id) { elements['wg' + id].click(); await flush(); },
  async submit(id) { elements['wg' + id].listeners.submit({ preventDefault() {} }); await flush(); },
  peerButton(index) { return elements.wgPeers.children[0].children[2].children[index]; },
 };
}

test('the IPv4 link requests the server address and fills only the unsaved Public host', async () => {
 const view = harness({ handler(call) {
  if (call.url.endsWith('/Status')) return state();
  assert.equal(call.url, 'Wgslirp/Diagnostics/PublicIpv4');
  assert.equal(call.type, 'GET');
  assert.equal(call.body, undefined);
  return '203.0.113.42';
 } });
 await view.show();
 assert.equal(view.calls.length, 1);
 await view.click('DetectPublicIpv4');
 assert.equal(view.elements.wgPublicHost.value, '203.0.113.42');
 assert.equal(view.elements.wgPublicPort.value, endpoints.publicPort);
 assert.match(view.elements.wgPublicLookupStatus.textContent, /Apply settings to save/);
 assert.equal(view.calls.length, 2, 'lookup does not apply settings');
});

test('failed and abandoned IPv4 lookups preserve Public host', async () => {
 const pending = deferred();
 let attempts = 0;
 const view = harness({ handler(call) {
  if (call.url.endsWith('/Status')) return state();
  if (++attempts === 1) throw new TypeError('provider unreachable');
  return pending.promise;
 } });
 await view.show();
 await view.click('DetectPublicIpv4');
 assert.equal(view.elements.wgPublicHost.value, endpoints.publicHost);
 assert.match(view.elements.wgPublicLookupStatus.textContent, /Enter the address manually/);
 await view.click('DetectPublicIpv4');
 view.hide(); await view.show();
 view.elements.wgPublicHost.value = 'edited.example.test';
 pending.resolve('203.0.113.42'); await flush();
 assert.equal(view.elements.wgPublicHost.value, 'edited.example.test');
 assert.equal(view.elements.wgPublicLookupStatus.textContent, '');
});

test('first apply sends no server key and later applies offer to retain the saved identity', async () => {
 let saved = false;
 const view = harness({ handler(call) {
  if (call.url.endsWith('/Status')) return { ...state(), hasServerIdentity: saved };
  assert.equal(call.url, 'Wgslirp/Settings/Apply');
  assert.equal(call.body.serverPrivateKey, null);
  assert.equal(call.body.confirmRestart, true);
  saved = true;
  return state();
 } });
 await view.show();
 assert.equal(view.elements.wgServerKey.placeholder, 'Leave blank to generate a key');
 view.elements.wgConfirm.checked = true;
 await view.submit('Settings');
 assert.equal(view.elements.wgServerKey.placeholder, 'Leave blank to keep the saved key');
 assert.equal(view.elements.wgServerKey.value, '');
 assert.equal(view.randomCalls, 0, 'server identity generation stays on the server');
 assert.equal(Boolean(view.elements.wgStartHelper.open), false, 'applying while enabled needs no start prompt');
});

test('applying while disabled asks before enabling and starts only after confirmation', async () => {
 let enabled = false;
 let saved = false;
 const snapshot = () => ({ ...state(saved ? 2 : 1), enabled, policyState: enabled ? 'applied' : 'disabled',
  helperState: enabled ? 'running' : 'stopped' });
 const view = harness({ handler(call) {
  if (call.url.endsWith('/Status')) return snapshot();
  if (call.url.endsWith('/Settings/Apply')) {
   saved = true;
   return snapshot();
  }
  assert.equal(call.url, 'Wgslirp/Enabled');
  assert.deepEqual(call.body, { enabled: true, confirmRestart: true });
  enabled = true;
  return snapshot();
 } });
 await view.show();
 view.elements.wgConfirm.checked = true;
 await view.submit('Settings');
 assert.equal(view.elements.wgStartHelper.open, true);
 assert.match(view.elements.wgRuntime.textContent, /Saved generation 2/);
 assert.equal(view.calls.length, 2, 'the apply result drives the prompt without a second status request');
 assert.equal(enabled, false);
 [...view.intervals.values()][0](); await flush();
 assert.equal(view.calls.length, 2, 'the status poll does not compete with the open prompt');
 await view.click('StartHelperNow');
 await view.click('StartHelperNow');
 assert.equal(view.elements.wgStartHelper.open, false);
 assert.equal(view.calls.filter(call => call.url.endsWith('/Enabled')).length, 1);
 assert.equal(view.elements.wgHelper.textContent, 'running');
});

test('keeping the helper disabled or leaving the page never sends an enable request', async () => {
 const disabled = { ...state(2), enabled: false, policyState: 'disabled', helperState: 'stopped' };
 const view = harness({ handler: () => disabled });
 await view.show();
 view.elements.wgConfirm.checked = true;
 await view.submit('Settings');
 await view.click('KeepHelperDisabled');
 assert.equal(view.elements.wgStartHelper.open, false);
 assert.equal(view.elements.wgApplied.textContent, 'Disabled');
 await view.submit('Settings');
 assert.equal(view.elements.wgStartHelper.open, true);
 view.hide(); await view.show();
 await view.click('StartHelperNow');
 assert.equal(view.elements.wgStartHelper.open, false);
 assert.equal(view.calls.some(call => call.url.endsWith('/Enabled')), false);
});

test('a successful apply from an old view cannot open a start prompt after navigation', async () => {
 const pending = deferred();
 const disabled = { ...state(2), enabled: false, policyState: 'disabled', helperState: 'stopped' };
 const view = harness({ handler: call => call.url.endsWith('/Status') ? disabled : pending.promise });
 await view.show();
 view.elements.wgConfirm.checked = true;
 await view.submit('Settings');
 view.hide(); await view.show();
 pending.resolve(disabled); await flush();
 assert.equal(Boolean(view.elements.wgStartHelper.open), false);
 assert.equal(view.calls.some(call => call.url.endsWith('/Enabled')), false);
});

test('LAN HTTP fallback generates v4 IDs for import/revoke and retains IDs across lost replies', async () => {
 const failures = new Set(['Wgslirp/Peers/Import', 'Wgslirp/Peers/Revoke']);
 const view = harness({ handler(call) {
  if (call.url.endsWith('/Status')) return state();
  if (failures.delete(call.url)) throw new TypeError('network unavailable');
  return { address: '10.77.0.2', outcome: 'applied' };
 } });
 await view.show();
 view.elements.wgPeerKey.value = 'client-key';
 await view.submit('Import'); await view.submit('Import');
 const imports = view.calls.filter(call => call.url.endsWith('/Peers/Import'));
 assert.equal(imports.length, 2); assert.match(imports[0].body.operationId, uuidPattern);
 assert.equal(imports[0].body.operationId, imports[1].body.operationId);
 view.peerButton(1).click(); await flush(); view.peerButton(1).click(); await flush();
 const revokes = view.calls.filter(call => call.url.endsWith('/Peers/Revoke'));
 assert.equal(revokes.length, 2); assert.match(revokes[0].body.operationId, uuidPattern);
 assert.equal(revokes[0].body.operationId, revokes[1].body.operationId);
 assert.notEqual(imports[0].body.operationId, revokes[0].body.operationId);
 assert.equal(view.randomCalls, 2);
});

test('secure-context UUID method remains supported', async () => {
 const nativeId = '12345678-1234-4234-9234-123456789abc'; let generated = 0;
 const view = harness({ crypto: { randomUUID() { generated++; return nativeId; } }, handler: call => call.url.endsWith('/Status') ? state() : { outcome: 'pending', address: '10.77.0.2' } });
 await view.show(); view.elements.wgPeerKey.value = 'client-key'; await view.submit('Import');
 assert.equal(view.calls.find(call => call.url.endsWith('/Peers/Import')).body.operationId, nativeId);
 assert.equal(generated, 1);
});

test('Fetch Response guidance is read asynchronously and rendered as text', async () => {
 const view = harness({ handler: call => call.url.endsWith('/Status') ? state() : Promise.reject(new Response(JSON.stringify({ code: 'restart_confirmation_required', message: 'Confirm interruption <before> applying.' }), { status: 409 })) });
 await view.show(); await view.click('Enabled');
 assert.equal(view.elements.wgMessage.textContent, 'Confirm interruption <before> applying.');
});

test('empty, malformed and unexpected error bodies use safe fallback; legacy errors still work', async () => {
 const failures = [new Response('', { status: 500 }), new Response('<html>private details</html>', { status: 502 }),
  new Response(JSON.stringify({ code: 'unexpected', message: { raw: 'private details' } }), { status: 400 }),
  new TypeError('private details'), { responseText: JSON.stringify({ code: 'invalid_endpoint_settings', message: 'Check the fixed listener port.' }) }];
 const view = harness({ handler: call => call.url.endsWith('/Status') ? state() : Promise.reject(failures.shift()) });
 await view.show();
 for (let index = 0; index < 4; index++) { await view.click('Enabled'); assert.equal(view.elements.wgMessage.textContent, fallback); }
 await view.click('Enabled'); assert.equal(view.elements.wgMessage.textContent, 'Check the fixed listener port.');
});

test('an export finishing after pagehide cannot restore template, URL, message or download', async () => {
 const pending = deferred();
 const view = harness({ handler: call => call.url.endsWith('/Status') ? state() : pending.promise });
 await view.show(); view.peerButton(0).click(); await flush();
 view.elements.wgServerKey.value = 'transient server secret';
 view.hide(); const message = view.elements.wgMessage.textContent;
 assert.equal(view.intervals.size, 0); assert.equal(view.elements.wgServerKey.value, '');
 pending.resolve(template); await flush();
 assert.equal(view.elements.wgTemplate.value, ''); assert.equal(view.elements.wgServiceUrl.textContent, '');
 assert.equal(view.elements.wgDownload.disabled, true); assert.equal(view.elements.wgMessage.textContent, message);
});

test('returning while old export is pending starts fresh status; stale completion cannot unlock its busy state', async () => {
 const oldExport = deferred(), freshStatus = deferred(); let statusCalls = 0;
 const view = harness({ handler(call) {
  if (call.url.endsWith('/Status')) return ++statusCalls === 1 ? state() : freshStatus.promise;
  return oldExport.promise;
 } });
 await view.show(); view.peerButton(0).click(); await flush(); view.hide(); await view.show();
 assert.equal(statusCalls, 2); assert.equal(view.intervals.size, 1);
 oldExport.resolve(template); await flush();
 await view.click('Enabled');
 assert.equal(view.calls.filter(call => call.url.endsWith('/Enabled')).length, 0);
 assert.equal(view.elements.wgTemplate.value, '');
 freshStatus.resolve(state(2)); await flush();
 assert.match(view.elements.wgRuntime.textContent, /Saved generation 2/);
 assert.equal(view.elements.wgDownload.disabled, true);
});

test('late status cannot overwrite the new view or its form edits', async () => {
 const oldStatus = deferred(); let statusCalls = 0;
 const view = harness({ handler: () => ++statusCalls === 1 ? oldStatus.promise : state(2) });
 await view.show(); view.hide(); await view.show();
 view.elements.wgPublicHost.value = 'unsaved.example.test';
 oldStatus.resolve(state(1)); await flush();
 assert.match(view.elements.wgRuntime.textContent, /Saved generation 2/);
 assert.equal(view.elements.wgPublicHost.value, 'unsaved.example.test');
});

test('late mutation completion does not issue a stale refresh; next view reads durable outcome', async () => {
 const mutation = deferred(); let generation = 1;
 const view = harness({ handler: call => call.url.endsWith('/Status') ? state(generation) : mutation.promise });
 await view.show(); view.elements.wgPeerKey.value = 'client-key'; await view.submit('Import');
 view.hide(); generation = 2; mutation.resolve({ outcome: 'applied', address: '10.77.0.2' }); await flush();
 assert.equal(view.calls.filter(call => call.url.endsWith('/Status')).length, 1);
 await view.show(); assert.match(view.elements.wgRuntime.textContent, /Saved generation 2/);
});

test('deferred error parsing cannot overwrite a newer view', async () => {
 const errorBody = deferred(); let statusCalls = 0;
 const view = harness({ handler: call => call.url.endsWith('/Status') ? state(++statusCalls) : Promise.reject({ json: () => errorBody.promise }) });
 await view.show(); await view.click('Enabled'); view.hide(); await view.show();
 const message = view.elements.wgMessage.textContent;
 errorBody.resolve({ code: 'invalid_config', message: 'Old view error' }); await flush();
 assert.equal(view.elements.wgMessage.textContent, message);
 assert.match(view.elements.wgRuntime.textContent, /Saved generation 2/);
});

// Jellyfin 12.4's emby-checkbox attachedCallback reads the label's text span
// before decorating it. Test the external component contract, not just IDs.
test('all native Jellyfin checkboxes provide the required nonempty label span', () => {
 const labels = [...html.matchAll(/<label\b[^>]*>([\s\S]*?)<\/label>/g)]
  .filter(match => /<input\b[^>]*\bis="emby-checkbox"/.test(match[1]));
 assert.equal(labels.length, 2);
 for (const label of labels) {
  assert.match(label[0], /class="emby-checkbox-label"/);
  assert.match(label[1], /<span\b[^>]*>[^<\s][\s\S]*?<\/span>/);
 }
});

test('template download keeps the exact bytes and object URL alive until replacement or page exit', async () => {
 const view = harness({ handler: call => call.url.endsWith('/Status') ? state() : template });
 await view.show(); view.peerButton(0).click(); await flush();
 assert.equal(view.blobs.size, 1);
 await view.click('Download'); await view.click('Download');
 assert.equal(view.downloads.length, 2);
 for (const download of view.downloads) {
  assert.equal(download.filename, 'jellyguard-client.conf');
  assert.equal(await download.blob.text(), template.template);
  assert.ok(view.blobs.has(download.href));
 }
 assert.equal(view.elements.wgDownload.href, view.downloads[0].href, 'native link points to the current Blob');
 const oldUrl = view.downloads[0].href;
 view.peerButton(0).click(); await flush();
 assert.equal(view.blobs.has(oldUrl), false, 'replaced export releases old URL');
 assert.equal(view.blobs.size, 1);
 view.hide(); assert.equal(view.blobs.size, 0, 'page exit releases current URL');
 assert.equal(view.elements.wgDownload.disabled, true);
});

test('background polling preserves action feedback and never overwrites unsaved endpoint edits', async () => {
 const view = harness({ handler: call => call.url.endsWith('/Status') ? state() : Promise.reject(new Response(
  JSON.stringify({ code: 'restart_confirmation_required', message: 'Confirm the interruption.' }), { status: 409 })) });
 await view.show(); await view.click('Enabled');
 view.elements.wgPublicHost.value = 'unsaved.example.test';
 [...view.intervals.values()][0](); await flush();
 assert.equal(view.elements.wgMessage.textContent, 'Confirm the interruption.');
 assert.equal(view.elements.wgPublicHost.value, 'unsaved.example.test');
 assert.equal(view.elements.wgPolicy.textContent, 'applied');
 assert.equal(view.elements.wgApplied.textContent, 'Up to date');
});
test('pending polling disables native form controls visibly and restores them on success or failure', async () => {
 assert.match(html, /<fieldset id="wgControls"[\s\S]*<form id="wgSettings"[\s\S]*<form id="wgImport"[\s\S]*id="wgDownload"[\s\S]*<\/fieldset>/);
 for (const reject of [false, true]) {
  const pending = deferred(); let reads = 0;
  const view = harness({handler: call => call.url.endsWith('/Status') ? (++reads === 2 ? pending.promise : state()) : {}});
  await view.show();
  assert.equal(view.elements.wgControls.disabled, false);
  [...view.intervals.values()][0](); await flush();
  assert.equal(view.elements.wgControls.disabled, true, 'fieldset prevents clicks and implicit form submission');
  assert.equal(view.elements.wgBusy.textContent, 'Refreshing status…');
  if (reject) pending.reject(new TypeError('network unavailable')); else pending.resolve(state());
  await flush();
  assert.equal(view.elements.wgControls.disabled, false);
  assert.equal(view.elements.wgBusy.textContent, '');
  await view.click('Enabled');
  assert.equal(view.calls.filter(call => call.url.endsWith('/Enabled')).length, 1);
 }
});

test('page exit unlocks controls and a stale poll cannot unlock the new page action', async () => {
 const oldPoll = deferred(), freshStatus = deferred(); let reads = 0;
 const view = harness({handler: () => ++reads === 1 ? state() : reads === 2 ? oldPoll.promise : freshStatus.promise});
 await view.show(); [...view.intervals.values()][0](); await flush();
 assert.equal(view.elements.wgControls.disabled, true);
 view.hide(); assert.equal(view.elements.wgControls.disabled, false);
 await view.show(); assert.equal(view.elements.wgControls.disabled, true);
 oldPoll.resolve(state()); await flush();
 assert.equal(view.elements.wgControls.disabled, true);
 freshStatus.resolve(state(2)); await flush();
 assert.equal(view.elements.wgControls.disabled, false);
});


test('one-time QR sends only public data, clears private bytes and discards the image on close', async () => {
 const secret = new Uint8Array(32).fill(77), secretText = Buffer.from(secret).toString('base64');
 const publicKey = new Uint8Array(32).fill(11); let encoded;
 const view = harness({qrTools: {keyPair: () => ({secretKey:secret, publicKey}), qrDataUrl(text) {encoded=text;return 'data:image/gif;base64,private-qr';}},
  handler:call=>call.url.endsWith('/Status') ? state() : call.url.includes('Configuration?') ? {...template,address:'10.77.0.2'} : {outcome:'applied'}});
 await view.show(); await view.click('GenerateQr');
 assert.equal(view.elements.wgQrSetup.open, true);
 assert.equal(Boolean(view.elements.wgQr.open), false);
 await view.click('QrCreate');
 assert.equal(view.elements.wgQrSetup.open, false);
 assert.equal(view.elements.wgQr.open, true);
 assert.equal(encoded, template.template.replace('{{CLIENT_PRIVATE_KEY}}', secretText));
 assert.equal(view.elements.wgQrImage.hidden,false);
 assert.equal(JSON.stringify(view.calls).includes(secretText),false, 'private key never crosses API boundary');
 assert.deepEqual([...secret],Array(32).fill(0));
 assert.equal(view.calls.find(c=>c.url.endsWith('/Peers/Import')).body.publicKey,Buffer.from(publicKey).toString('base64'));
 await view.click('QrClose');
 assert.equal(view.elements.wgQr.open,false); assert.equal(view.elements.wgQrImage.src,undefined);
 assert.equal(view.elements.wgQrPeer.textContent,'');
 await view.click('GenerateQr'); assert.equal(view.elements.wgQrImage.hidden,true);
 assert.match(html, /id="wgQrClose"[^>]*><span>Close<\/span>/);
 assert.match(html, /Closing this window clears the QR from this browser/);
 assert.equal(view.calls.some(call => call.url.endsWith('/Peers/Revoke')), false, 'closing keeps the peer authorized');
});

test('closing during QR authorization wipes the key immediately and prevents a late export', async () => {
 const pending=deferred(), secret=new Uint8Array(32).fill(19);
 const view=harness({qrTools:{keyPair:()=>({secretKey:secret,publicKey:new Uint8Array(32).fill(7)}),qrDataUrl(){throw Error('must not encode');}},
  handler:call=>call.url.endsWith('/Status') ? state() : pending.promise});
 await view.show(); await view.click('GenerateQr'); await view.click('QrCreate');
 assert.equal(view.elements.wgQrSetup.open, false);
 assert.equal(view.elements.wgQr.open, true);
 assert.equal(view.elements.wgQrImage.hidden, true);
 assert.notEqual(secret[0],0); await view.click('QrClose');
 assert.deepEqual([...secret],Array(32).fill(0)); pending.resolve({outcome:'applied'}); await flush();
 assert.equal(view.calls.some(c=>c.url.includes('Peers/Configuration')),false);
 assert.equal(view.elements.wgQrImage.src,undefined);
});

test('page exit discards QR and late configuration replies cannot recreate it', async () => {
 const pending=deferred();
 const view=harness({qrTools:{keyPair:()=>({secretKey:new Uint8Array(32).fill(9),publicKey:new Uint8Array(32).fill(7)}),qrDataUrl(){throw Error('must not encode');}},
  handler:call=>call.url.endsWith('/Status') ? state() : call.url.includes('Configuration?') ? pending.promise : {outcome:'applied'}});
 await view.show(); await view.click('GenerateQr'); await view.click('QrCreate'); view.hide();
 pending.resolve({...template,address:'10.77.0.2'}); await flush();
 assert.equal(view.elements.wgQr.open,false); assert.equal(view.elements.wgQrImage.src,undefined);
});

test('failed QR import reports uncertain authorization and offers no private configuration', async () => {
 const view=harness({qrTools:{keyPair:()=>({secretKey:new Uint8Array(32).fill(9),publicKey:new Uint8Array(32).fill(7)})},
  handler:call=>call.url.endsWith('/Status') ? state() : Promise.reject(new TypeError('network lost'))});
 await view.show(); await view.click('GenerateQr'); await view.click('QrCreate');
 assert.match(view.elements.wgQrStatus.textContent,/may already be authorized/);
 assert.equal(view.elements.wgQrImage.src,undefined);
 assert.equal(view.elements.wgQrSetup.open, false);
 await view.click('QrCreate');
 assert.equal(view.calls.filter(call => call.url.endsWith('/Peers/Import')).length, 1);
});

test('vendored key generation matches X25519 RFC 7748 and fails without secure randomness', () => {
 const asset=fs.readFileSync(path.join(__dirname,'../../src/Jellyfin.Plugin.Wgslirp/Configuration/client-qr.js'),'utf8');
 let tools;
 const alice=Buffer.from('77076d0a7318a57d3c16c17251b26645df4c2f87ebc0992ab177fba51db92c2a','hex');
 vm.runInNewContext(asset.replace('export default clientQr;', 'capture(clientQr);'),{Uint8Array,Float64Array,Int32Array,Uint32Array,self:{crypto:{getRandomValues(bytes){bytes.set(alice);}}},capture:value=>{tools=value;}});
 const pair=tools.keyPair();
 assert.equal(Buffer.from(pair.publicKey).toString('hex'),'8520f0098930a754748b7ddcb43ef75a0dbf3a0d26381af4eba4a98eaa9b4e6a');
 assert.equal(pair.secretKey[0]&7,0); assert.equal(pair.secretKey[31]&192,64);
 assert.match(tools.qrDataUrl('WireGuard config'),/^data:image\/gif;base64,/);
 vm.runInNewContext(asset.replace('export default clientQr;', 'capture(clientQr);'),{Uint8Array,Float64Array,Int32Array,Uint32Array,self:{},capture:value=>{tools=value;}});
 assert.throws(()=>tools.keyPair(),/no PRNG/);
});

test('polling pauses while the QR dialog is open and resumes after discard', async () => {
 const view = harness({handler: () => state()});
 await view.show();
 const poll = [...view.intervals.values()][0];
 await view.click('GenerateQr'); poll(); await flush();
 assert.equal(view.calls.length, 1, 'poll cannot silently consume the QR create action');
 assert.equal(view.elements.wgControls.disabled, false);
 await view.click('QrSetupClose'); poll(); await flush();
 assert.equal(view.calls.length, 2, 'the existing timer resumes after closing');
 assert.match(html, /}, 10000\);/);
});

function browserTransition(view, type) {
 const event = new Event(type);
 Object.defineProperty(event, 'persisted', { value: true });
 view.browserWindow.dispatchEvent(event);
}

test('native pagehide discards a displayed QR and cached restoration starts fresh without recreating it', async () => {
 const view = harness({qrTools: {keyPair: () => ({secretKey:new Uint8Array(32).fill(7),publicKey:new Uint8Array(32).fill(9)}),qrDataUrl: () => 'data:image/gif;base64,private-qr'},
  handler: call => call.url.endsWith('/Status') ? state() : call.url.includes('Configuration?') ? template : {outcome:'applied'}});
 await view.show(); await view.click('GenerateQr'); await view.click('QrCreate');
 assert.equal(view.elements.wgQrImage.hidden, false);
 view.elements.wgServerKey.value = 'transient server secret';
 const reads = view.calls.filter(call => call.url.endsWith('/Status')).length;
 browserTransition(view, 'pagehide');
 assert.equal(view.elements.wgQr.open, false); assert.equal(view.elements.wgQrImage.src, undefined);
 assert.equal(view.elements.wgQrPeer.textContent, ''); assert.equal(view.elements.wgServerKey.value, '');
 assert.equal(view.intervals.size, 0);
 browserTransition(view, 'pageshow'); await flush();
 assert.equal(view.calls.filter(call => call.url.endsWith('/Status')).length, reads + 1);
 assert.equal(view.intervals.size, 1); assert.equal(view.elements.wgQrImage.src, undefined);
 await view.click('GenerateQr'); assert.equal(view.elements.wgQrImage.hidden, true);
});

test('native pagehide wipes pending QR bytes and cached restoration rejects both kinds of late reply', async () => {
 for (const stage of ['import', 'configuration']) {
  const pending = deferred(), secret = new Uint8Array(32).fill(17);
  const view = harness({qrTools: {keyPair: () => ({secretKey:secret,publicKey:new Uint8Array(32).fill(9)}),qrDataUrl() { throw Error('stale QR must not render'); }},
   handler: call => call.url.endsWith('/Status') ? state() : call.url.includes('Configuration?') ? pending.promise : stage === 'import' ? pending.promise : {outcome:'applied'}});
  await view.show(); await view.click('GenerateQr'); await view.click('QrCreate');
  assert.equal(secret[0], 17); browserTransition(view, 'pagehide');
  assert.deepEqual([...secret], Array(32).fill(0)); assert.equal(view.intervals.size, 0);
  browserTransition(view, 'pageshow'); await flush();
  const calls = view.calls.length;
  pending.resolve(stage === 'import' ? {outcome:'applied'} : template); await flush();
  assert.equal(view.calls.length, calls, 'old response cannot continue or refresh the new view');
  assert.equal(view.elements.wgQrImage.src, undefined); assert.equal(view.elements.wgQr.open, false);
  assert.equal(view.elements.wgControls.disabled, false); assert.equal(view.intervals.size, 1);
 }
});

test('Jellyfin page exit detaches native lifecycle listeners so hidden pages cannot reactivate', async () => {
 const view = harness(); await view.show(); view.hide();
 const calls = view.calls.length;
 browserTransition(view, 'pageshow'); await flush();
 assert.equal(view.calls.length, calls); assert.equal(view.intervals.size, 0);
 await view.show(); assert.equal(view.intervals.size, 1);
 browserTransition(view, 'pagehide'); assert.equal(view.intervals.size, 0);
 browserTransition(view, 'pageshow'); await flush(); assert.equal(view.intervals.size, 1);
});

test('native pagehide revokes template URLs and rejects an export that completes after cached restoration', async () => {
 const pending = deferred(); let exports = 0;
 const view = harness({handler: call => call.url.endsWith('/Status') ? state() : ++exports === 1 ? template : pending.promise});
 await view.show(); view.peerButton(0).click(); await flush(); assert.equal(view.blobs.size, 1);
 browserTransition(view, 'pagehide'); assert.equal(view.blobs.size, 0); assert.equal(view.elements.wgDownload.href, undefined);
 browserTransition(view, 'pageshow'); await flush(); view.peerButton(0).click(); await flush();
 browserTransition(view, 'pagehide'); browserTransition(view, 'pageshow'); await flush();
 pending.resolve(template); await flush();
 assert.equal(view.blobs.size, 0); assert.equal(view.elements.wgTemplate.value, '');
 assert.equal(view.elements.wgDownload.href, undefined);
});

test('native download anchor is unavailable during polling and restored after success or failure', async () => {
 for (const reject of [false, true]) {
  const pending = deferred(); let reads = 0;
  const view = harness({handler: call => call.url.endsWith('/Status') ? (++reads === 2 ? pending.promise : state()) : template});
  await view.show(); view.peerButton(0).click(); await flush(); const url = view.elements.wgDownload.href;
  [...view.intervals.values()][0](); await flush();
  assert.equal(view.elements.wgDownload.href, undefined); assert.equal(view.elements.wgDownload['aria-disabled'], 'true');
  assert.equal(view.elements.wgDownload.tabIndex, -1);
  // Even a stale/copied href cannot bypass the click guard; anchors ignore disabled.
  view.elements.wgDownload.href = url; await view.click('Download'); assert.equal(view.downloads.length, 0);
  if (reject) pending.reject(new TypeError('status unavailable')); else pending.resolve(state());
  await flush(); assert.equal(view.elements.wgDownload.href, url);
  assert.equal(view.elements.wgDownload['aria-disabled'], 'false'); assert.equal(view.elements.wgDownload.tabIndex, 0);
  await view.click('Download'); assert.equal(view.downloads.length, 1);
 }
});

test('policy mutations discard exports before sending and lost replies never restore them', async () => {
 for (const command of ['apply', 'enable', 'import', 'revoke', 'reconcile']) {
  const pending = deferred(); let view;
  view = harness({handler: call => {
   if (call.url.endsWith('/Status')) return state();
   if (call.url.includes('Configuration?')) return template;
   assert.equal(view.blobs.size, 0, command + ': discard before API dispatch');
   assert.equal(view.elements.wgTemplate.value, ''); assert.equal(view.elements.wgDownload.href, undefined);
   return pending.promise;
  }});
  await view.show(); view.peerButton(0).click(); await flush(); const url = view.elements.wgDownload.href;
  assert.ok(url);
  if (command === 'apply') await view.submit('Settings');
  else if (command === 'enable') await view.click('Enabled');
  else if (command === 'import') { view.elements.wgPeerKey.value = 'new-key'; await view.submit('Import'); }
  else if (command === 'revoke') { view.peerButton(1).click(); await flush(); }
  else await view.click('Retry');
  assert.equal(view.blobs.has(url), false); await view.click('Download'); assert.equal(view.downloads.length, 0);
  pending.reject(new TypeError('reply lost after possible durable mutation')); await flush();
  assert.equal(Boolean(view.elements.wgStartHelper.open), false, 'a failed mutation cannot prompt to start');
  assert.equal(view.elements.wgDownload.href, undefined);
  [...view.intervals.values()][0](); await flush();
  assert.equal(view.elements.wgDownload.href, undefined, 'status refresh cannot recreate an uncertain export');
 }
});

test('clean uninstall requires typed confirmation and stops dashboard polling after success', async () => {
 const h = harness({ handler(call) { return call.url === 'Wgslirp/CleanUninstall' ? true : state(); } });
 await h.show();
 h.elements.wgUninstallConfirmation.value = 'yes';
 await h.submit('CleanUninstall');
 assert.equal(h.calls.some(call => call.url === 'Wgslirp/CleanUninstall'), false);
 h.elements.wgUninstallConfirmation.value = 'JellyGuard';
 await h.submit('CleanUninstall');
 assert.deepEqual(h.calls.find(call => call.url === 'Wgslirp/CleanUninstall').body, { confirmation: 'JellyGuard' });
 assert.match(h.elements.wgMessage.textContent, /Restart Jellyfin/);
 assert.equal(h.elements.wgControls.disabled, true);
 assert.equal(h.intervals.size, 0);
 h.hide();
 await h.show();
 assert.equal(h.intervals.size, 0);
 assert.equal(h.elements.wgControls.disabled, true);
});
