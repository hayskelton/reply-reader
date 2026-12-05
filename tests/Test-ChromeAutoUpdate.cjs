// Invoked by Test-ChromeNativeLinux.cjs --auto-update in a temporary browser profile.
const assert = require('node:assert/strict');
const {randomUUID} = require('node:crypto');
const fs = require('node:fs/promises');
const path = require('node:path');
const {setTimeout: delay} = require('node:timers/promises');
const {copyChromePackage} = require('./chrome-package.cjs');
const {fixture:mail, gmail} = require('./Test-ChromeRead.cjs');

const url = gmail + '#inbox/fixture';
const fixture = () => mail('gmail') + '<textarea aria-label="Unsent draft"></textarea>';
const alarmName = 'rr.checkStagedUpdate';

// Build a later release in a separate directory, then stage its assets before its manifest, like the installer.
async function stage(extension, installedPath, version) {
    const release = path.join(path.dirname(installedPath), 'release-' + version);
    const manifest = await copyChromePackage(extension, release);
    manifest.version = version;
    await fs.writeFile(path.join(release, 'manifest.json'), JSON.stringify(manifest));
    await copyChromePackage(release, installedPath);
}

async function until(check, description, timeout = 15000) {
    const limit = Date.now() + timeout;
    do {
        const result = await check();
        if (result) return result;
        await delay(100);
    } while (Date.now() < limit);
    throw Error('Timed out waiting for ' + description);
}

async function nextAlarm(worker) {
    await worker.evaluate(name => new Promise((resolve, reject) => {
        const timeout = setTimeout(() => reject(Error('The production update alarm did not fire')), 80000);
        const observe = alarm => {
            if (alarm.name !== name) return;
            clearTimeout(timeout);
            chrome.alarms.onAlarm.removeListener(observe);
            resolve();
        };
        chrome.alarms.onAlarm.addListener(observe);
    }), alarmName);
}

async function run({page, context, wire, emit, data, installedPath, extension, cdp, id}) {
    const workerURL = 'chrome-extension://' + id + '/background.js';
    const currentWorker = () => context.serviceWorkers().find(w => w.url() === workerURL);
    const registeredVersion = async () => (await cdp.send('Extensions.getExtensions')).extensions.find(item => item.id === id && item.enabled)?.version;
    const installed = await registeredVersion();
    const version = patch => {
        const parts = installed.split('.').map(Number);
        return [...parts.slice(0,2), (parts[2] || 0) + patch].join('.');
    };
    const expected = version(1);
    const worker = await until(currentWorker, 'initial worker');
    async function verifyPage(worker, expected) {
        const actual = await worker.evaluate(async pageURL => {
            const [tab] = (await chrome.tabs.query({})).filter(tab => tab.url === pageURL);
            return {
                worker:chrome.runtime.getManifest().version,
                page:await chrome.tabs.sendMessage(tab.id, {type:'rr.bindings'})
            };
        }, url);
        assert.deepEqual(actual, {worker:expected, page:{version:expected, ready:true}});
    }

    await page.goto(url);
    await page.bringToFront();
    const isReady = m => m.type === 'presence' && m.source === 'gmail';
    await wire.next(0, isReady, 'initial native toolbar readiness');
    await verifyPage(worker, installed);
    const draft = page.getByRole('textbox', {name:'Unsent draft'});
    const unsent = 'Remember to include the updated date.';
    await draft.fill(unsent);
    const draftCut = wire.frames.length;
    await draft.evaluate(node => { window.fixtureDraft = node; node.setSelectionRange(8,8); node.blur(); });
    const ready = await wire.next(draftCut, isReady, 'message readiness after leaving the draft editor');
    let navigations = 0;
    page.on('framenavigated', frame => { if (frame === page.mainFrame()) navigations++; });
    const requestId = randomUUID();
    emit(ready.socket, {type:'toolbarRead', target:ready.message.target, requestId});
    const read = await wire.next(0, m => m.type === 'read' && m.requestId === requestId, 'playing session');
    data.sameText(read.message.text, data.groups.join(' '));
    const {session} = read.message;
    await stage(extension, installedPath, expected);
    for (const state of ['reading','paused']) {
        emit(read.socket, {type:'status', session, state, speed:2.5});
        const badge = state === 'reading' ? '▶' : 'Ⅱ';
        await until(() => worker.evaluate(async ({url, badge}) => {
            const [tab] = (await chrome.tabs.query({})).filter(tab => tab.url === url);
            return await chrome.action.getBadgeText({tabId:tab.id}) === badge;
        }, {url, badge}), state + ' acknowledgment');
        await nextAlarm(worker);
        // Confirm the same session still handles a native cue after the alarm had time to finish.
        const start = state === 'reading' ? 0 : 7;
        const word = state === 'reading' ? 'Anchor' : 'the';
        emit(read.socket, {type:'cue', session, start, end:start+word.length, sentenceStart:0, sentenceEnd:26});
        await page.waitForFunction(word => [...(CSS.highlights.get('rr-spoken-word') || [])].some(range => range.toString() === word), word);
        assert.equal(await registeredVersion(), installed, state + ' must retain its worker after an update check');
    }
    console.log('Automatic update deferred through real alarms while reading and paused at 2.5×.');

    const cut = wire.frames.length;
    emit(read.socket, {type:'clear', session, completed:true});
    await until(async () => await registeredVersion() === expected, 'automatic update after completion', 80000);
    const restored = await wire.next(cut, (m,socket) => isReady(m) && socket !== ready.socket && m.target !== ready.message.target,
        'open tab to rebind to the upgraded extension');
    const upgraded = await until(currentWorker, 'upgraded worker');
    await verifyPage(upgraded, expected);
    assert.equal(navigations, 0);
    assert.deepEqual(await draft.evaluate(node => [node === window.fixtureDraft, node.value, node.selectionStart, node.selectionEnd]),
        [true, unsent, 8, 8], 'The same unsent draft and caret must survive the update.');
    const replayId = randomUUID();
    emit(restored.socket, {type:'toolbarRead', target:restored.message.target, requestId:replayId});
    const replay = await wire.next(cut, m => m.type === 'read' && m.requestId === replayId, 'reading with the upgraded content script');
    data.sameText(replay.message.text, data.groups.join(' '));
    emit(replay.socket, {type:'clear', session:replay.message.session});
    console.log('Automatic update ' + installed + ' → ' + expected + ' reattached the live page and preserved its unsent draft and caret.');

    // Only the restricted Chrome manager page remains. End the worker explicitly to exercise a cold alarm wake.
    await page.close();
    await until(() => upgraded.evaluate(name => chrome.alarms.get(name), alarmName), 'recurring alarm after upgrade');
    const targets = async () => (await cdp.send('Target.getTargets')).targetInfos.filter(t => t.url === workerURL);
    const [target] = await targets();
    assert.ok(target, 'Expected the upgraded worker to be running before suspension');
    await cdp.send('Target.closeTarget', {targetId:target.targetId});
    await until(async () => !(await targets()).length, 'idle worker to stop');
    const idleVersion = version(2);
    await stage(extension, installedPath, idleVersion);
    await until(async () => await registeredVersion() === idleVersion, 'cold worker to activate the staged release', 90000);
    console.log('With no readable tab and the worker stopped, Chrome activated ' + expected + ' → ' + idleVersion + '.');
}

module.exports = {url, fixture, run};
