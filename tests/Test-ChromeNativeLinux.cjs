// Linux: xvfb-run -a node tests/Test-ChromeNativeLinux.cjs
// Uses Playwright's full Chromium and the real unpacked ../chrome directory.
// The temporary user-data directory, registered host and web responses belong to this test.
const assert = require('node:assert/strict');
const {randomUUID} = require('node:crypto');
const fs = require('node:fs/promises');
const net = require('node:net');
const os = require('node:os');
const path = require('node:path');
const {setTimeout: delay} = require('node:timers/promises');
const {copyChromePackage} = require('./chrome-package.cjs');

const hostName = 'com.replyreader.chrome';
const extensionOrigin = 'chrome-extension://ajkdkageimbgbfbcfpjpajlebbejdcek/';
const extensionId = new URL(extensionOrigin).hostname;
const lengthRead = os.endianness() === 'LE' ? 'readUInt32LE' : 'readUInt32BE';
const lengthWrite = os.endianness() === 'LE' ? 'writeUInt32LE' : 'writeUInt32BE';

function emit(socket, message) {
    const bytes = Buffer.from(JSON.stringify(message));
    const header = Buffer.alloc(4);
    header[lengthWrite](bytes.length, 0);
    socket.write(Buffer.concat([header, bytes]));
}

// Chromium launches this branch as one OS process for each real connectNative() port.
// Forward Chromium's bytes unchanged. Node's test driver owns the synthetic reader protocol.
function runHost() {
    assert.equal(process.argv[3], extensionOrigin, 'Unexpected native messaging origin');
    const socket = net.createConnection(process.env.RR_TEST_NATIVE_SOCKET);
    socket.on('error', error => { console.error(error.message); process.exit(1); });
    process.stdout.on('error', () => socket.destroy());
    process.stdin.pipe(socket);
    socket.pipe(process.stdout);
}

async function listen(socketPath) {
    const frames = [];
    const connections = new Set();
    let connectionCount = 0;
    let transportError;
    const server = net.createServer(socket => {
        connections.add(socket);
        connectionCount++;
        socket.on('close', () => connections.delete(socket));
        socket.on('error', error => { if (error.code !== 'ECONNRESET') transportError = error; });
        let buffer = Buffer.alloc(0);
        socket.on('data', chunk => {
            buffer = Buffer.concat([buffer, chunk]);
            while (buffer.length >= 4) {
                const length = buffer[lengthRead](0);
                if (!length || length > 1024 * 1024) {
                    transportError = new Error('Invalid native message length: ' + length);
                    socket.destroy();
                    return;
                }
                if (buffer.length < length + 4) return;
                try { frames.push({socket, message:JSON.parse(buffer.subarray(4, length + 4).toString('utf8'))}); }
                catch (error) { transportError = error; socket.destroy(); return; }
                buffer = buffer.subarray(length + 4);
            }
        });
    });
    await new Promise((resolve, reject) => server.once('error', reject).listen(socketPath, resolve));
    return {
        frames,
        get connectionCount() { return connectionCount; },
        async next(from, match, description, timeoutMs = 15000) {
            const until = Date.now() + timeoutMs;
            while (Date.now() < until) {
                if (transportError) throw transportError;
                const result = frames.slice(from).find(({message, socket}) => match(message, socket));
                if (result) return result;
                await delay(20);
            }
            const types = frames.slice(from).map(({message}) => message.type).join(', ') || 'none';
            throw new Error('Timed out waiting for ' + description + '. Native message types observed: ' + types);
        },
        async close() {
            for (const socket of connections) socket.destroy();
            await new Promise(resolve => server.close(resolve));
        }
    };
}

async function register(root, profile) {
    const host = path.join(root, 'reply-reader-fixture-host');
    const quote = value => "'" + value.replace(/'/g, "'\\''") + "'";
    const command = '#!/bin/sh\nexec ' + quote(process.execPath) + ' ' + quote(__filename) + ' --native-host "$@"\n';
    await fs.writeFile(host, command, {mode:0o700});
    const dir = path.join(profile, 'NativeMessagingHosts');
    await fs.mkdir(dir, {recursive:true});
    await fs.writeFile(path.join(dir, hostName + '.json'), JSON.stringify({
        name:hostName, description:'Read Reply synthetic fixture', path:host, type:'stdio',
        allowed_origins:[extensionOrigin]
    }));
}

async function testSurface(surface, url, page, wire, data, reload) {
    const {groups, sameText, play} = data;
    const before = wire.frames.length;
    await page.goto(url);
    await page.bringToFront();
    await page.evaluate(() => { document.body.dataset.fixtureDocument = 'original'; });
    const isPresence = m => m.type === 'presence' && m.source === surface;
    const ready = await wire.next(before, isPresence, surface + ' initial toolbar readiness');
    const heartbeat = wire.frames.length;
    await wire.next(heartbeat, (m, socket) => socket === ready.socket && m.type === 'presence' &&
        m.target === ready.message.target, surface + ' idle heartbeat');
    for (const {message} of wire.frames.slice(before)) {
        assert.deepEqual(Object.keys(message).sort(), ['source','target','type'], 'Only readiness metadata may leave the page before Read.');
        assert.equal(message.type, 'presence');
        assert.equal(message.source, surface);
        assert.match(message.target, /^[a-f0-9-]{36}$/i);
    }
    const requestId = randomUUID();
    const start = wire.frames.length;
    emit(ready.socket, {type:'toolbarRead', target:ready.message.target, requestId});
    const read = await wire.next(start, m => m.type === 'read', surface + ' separate reading port');
    assert.notEqual(read.socket, ready.socket);
    assert.equal(read.message.requestId, requestId);
    assert.equal(read.message.target, ready.message.target);
    assert.equal(read.message.source, surface);
    assert.equal(read.message.offset, 0);
    sameText(read.message.text, groups.join(' '));
    const timingFailures = [];
    async function measure(read, stage) {
        try { await play(surface + ' ' + stage, page, read.message, cue => emit(read.socket, cue)); }
        catch (error) { console.error(surface + ' ' + stage + ' timing failed:', error.message); timingFailures.push(error); }
    }
    await measure(read, 'before reload');
    emit(read.socket, {type:'clear', session:read.message.session});
    await page.waitForFunction(() => !CSS.highlights.has('rr-spoken-word'));

    await testHover(surface, page, wire, data);
    console.log(surface + ': idle heartbeat carried only metadata; native Read, paragraph Play and backward/forward sentence seek passed.');

    // Reload only the extension. The same tab/document must recover and accept another toolbar Read.
    const live = await wire.next(wire.frames.length, isPresence, surface + ' readiness immediately before reload');
    const cut = wire.frames.length;
    const measurePage = () => {
        const token = document.querySelector('[data-token="0"]');
        return {same:window.fixtureOriginalTextNode === token.firstChild, firstWord:token.textContent,
            scroll:document.querySelector('[data-scroller]')?.scrollTop ?? scrollY};
    };
    await page.evaluate(() => { window.fixtureOriginalTextNode = document.querySelector('[data-token="0"]').firstChild; });
    const original = await page.evaluate(measurePage);
    let navigations = 0;
    page.on('framenavigated', frame => { if (frame === page.mainFrame()) navigations++; });
    await reload();
    await page.bringToFront();
    const restored = await wire.next(cut, (m, socket) => isPresence(m) && socket !== live.socket &&
        m.target !== live.message.target, surface + ' toolbar recovery after extension reload');
    assert.equal(navigations, 0);
    assert.equal(await page.locator('body').getAttribute('data-fixture-document'), 'original');
    assert.deepEqual(await page.evaluate(measurePage), original, 'Reload must preserve the same text node, contents, and page scroll.');
    const newRequest = randomUUID();
    const afterReload = wire.frames.length;
    emit(restored.socket, {type:'toolbarRead', target:restored.message.target, requestId:newRequest});
    const reread = await wire.next(afterReload, m => m.type === 'read' && m.requestId === newRequest, surface + ' Read after extension reload');
    assert.equal(reread.message.target, restored.message.target);
    sameText(reread.message.text, groups.join(' '));
    await measure(reread, 'after reload');
    emit(reread.socket, {type:'clear', session:reread.message.session});
    await testHover(surface, page, wire, data);
    console.log(surface + ': the already-open page recovered after extension reload; a second native toolbar Read, paragraph Play and backward/forward sentence seek passed.');
    if (timingFailures.length) throw new AggregateError(timingFailures, surface + ' timing failures: ' + timingFailures.length);
}

async function testHover(surface, page, wire, {groups, sameText, inspectCue}) {
    const hoverStart = wire.frames.length;
    await page.locator('[data-token="16"]').hover();
    await page.getByRole('button', {name:'Read from this paragraph'}).click();
    const hover = await wire.next(hoverStart, m => m.type === 'read', surface + ' paragraph Play');
    sameText(hover.message.text, groups.join(' '));
    assert.equal(hover.message.requestId, undefined);
    const matches = [...hover.message.text.matchAll(/\S+/g)];
    assert.equal(hover.message.offset, matches[16].index);
    const session = hover.message.session;
    emit(hover.socket, {type:'cue', session, start:matches[16].index, end:matches[16].index + matches[16][0].length,
        sentenceStart:matches[16].index, sentenceEnd:matches[19].index + matches[19][0].length});
    await page.waitForFunction(() => CSS.highlights.has('rr-spoken-word'));
    assert.ok((await inspectCue(page, 16))?.correct);
    for (const [clicked, first] of [[9,8], [30,28]]) {
        const from = wire.frames.length;
        await page.locator('[data-token="' + clicked + '"]').click();
        const seek = await wire.next(from, (m, socket) => m.type === 'seek' && socket === hover.socket, surface + ' click seek');
        assert.equal(seek.message.session, session);
        assert.equal(seek.message.offset, matches[first].index);
    }
    emit(hover.socket, {type:'clear', session});
    await page.waitForFunction(() => !CSS.highlights.has('rr-spoken-word'));
}

async function diagnose(context, cdp, manager, page, wire, surface) {
    const {extensions} = await cdp.send('Extensions.getExtensions');
    const extension = extensions.find(info => info.id === extensionId);
    const {targetInfos} = await cdp.send('Target.getTargets');
    const targets = targetInfos.filter(target => target.url.startsWith(extensionOrigin)).map(target => target.type);
    const documentState = await page.evaluate(() => ({focused:document.hasFocus(), visibility:document.visibilityState,
        original:document.body.dataset.fixtureDocument === 'original'}));
    const workers = context.serviceWorkers().filter(w => w.url().startsWith(extensionOrigin));
    const card = manager.locator('extensions-item').filter({hasText:'Reply Reader'});
    const cardStatus = await card.count() ? await card.evaluate(el => ({
        state:el.data.state, warnings:el.data.runtimeWarnings || [],
        disableReasons:Object.entries(el.data.disableReasons || {}).filter(([, on]) => on).map(([reason]) => reason),
        errors:[...(el.data.manifestErrors || []), ...(el.data.runtimeErrors || [])].slice(-3).map(issue => issue.message)
    })) : null;
    const prompts = (await manager.locator('cr-dialog[open], dialog[open]').allTextContents())
        .map(value => value.trim().replace(/\s+/g, ' ').slice(0, 300)).filter(Boolean);
    const states = [];
    for (const worker of workers) {
        const state = await Promise.race([worker.evaluate(async () => {
            const [tab] = await chrome.tabs.query({active:true, lastFocusedWindow:true});
            if (!tab) return {activeTab:false};
            const win = await chrome.windows.get(tab.windowId);
            const reply = await chrome.tabs.sendMessage(tab.id, {type:'rr.toolbarTarget'})
                .then(r => r ? {ok:r.ok, source:r.source, target:Boolean(r.target)} : 'empty reply',
                    error => error.message);
            return {version:chrome.runtime.getManifest().version, focused:win.focused, status:tab.status,
                activeTab:tab.active, reply};
        }).catch(error => error.message), delay(2000, 'worker diagnostic timeout', {ref:false})]);
        states.push(state);
    }
    const counts = {};
    for (const {message} of wire.frames) counts[message.type] = (counts[message.type] || 0) + 1;
    console.error(surface + ' diagnostics: ' + JSON.stringify({registered:extension ? {enabled:extension.enabled,
        version:extension.version} : null, card:cardStatus, prompts, targets, workers:states, document:documentState, nativeFrameCounts:counts}));
    // Optional recovery evidence. The test has already failed; a refocus cannot turn it green.
    if (extension?.enabled && page.url().startsWith('https://')) {
        const cut = wire.frames.length;
        const scratch = await context.newPage();
        await scratch.bringToFront();
        await page.bringToFront();
        await delay(3500);
        console.error(surface + ' native presence after a tab switch: ' +
            wire.frames.slice(cut).some(({message}) => message.type === 'presence' && message.source === surface));
        await scratch.close();
    }
}

async function runSurface(surface, url, extension, data, customSurface) {
    const {chromium} = require('playwright');
    const root = await fs.mkdtemp(path.join(os.tmpdir(), 'rr-' + surface + '-'));
    const profile = path.join(root, 'profile');
    const socketPath = path.join(root, 'bridge.sock');
    let context, wire;
    try {
        wire = await listen(socketPath);
        await register(root, profile);
        const installedPath = path.join(root, 'extension');
        const confluenceBaseline = surface.startsWith('confluence') && process.env.RR_TEST_PREVIOUS_CONFLUENCE_DIR;
        const baseline = surface === 'article' ? process.env.RR_TEST_PREVIOUS_ARTICLE_DIR || extension :
            surface === 'auto-update' ? extension : confluenceBaseline || process.env.RR_TEST_PREVIOUS_EXTENSION_DIR || extension;
        await copyChromePackage(baseline, installedPath);
        context = await chromium.launchPersistentContext(profile, {
            channel:'chromium', headless:process.env.RR_TEST_HEADLESS === '1', viewport:{width:535,height:240},
            ...(process.env.RR_TEST_CHROMIUM ? {executablePath:process.env.RR_TEST_CHROMIUM} : {}),
            ignoreDefaultArgs:['--disable-extensions'],
            args:['--enable-unsafe-extension-debugging','--disable-background-networking','--mute-audio'],
            env:{...process.env, RR_TEST_NATIVE_SOCKET:socketPath}
        });
        const manager = context.pages()[0];
        await manager.goto('chrome://extensions/');
        const developer = manager.locator('cr-toggle#devMode');
        if (!(await developer.evaluate(el => el.checked))) await developer.click();
        await manager.locator('#loadUnpacked').waitFor({state:'visible'});
        const cdp = await context.browser().newBrowserCDPSession();
        const {id} = await cdp.send('Extensions.loadUnpacked', {path:installedPath});
        assert.equal(id, extensionId, 'Installed the production extension ID.');
        const info = (await cdp.send('Extensions.getExtensions')).extensions.find(entry => entry.id === id);
        assert.equal(info?.enabled, true, 'The unpacked extension must be enabled in the test profile.');
        console.log(surface + ': ' + (await cdp.send('Browser.getVersion')).product + ', installed unpacked Reply Reader ' + info.version);
        const expectedVersion = JSON.parse(await fs.readFile(path.join(extension, 'manifest.json'), 'utf8')).version;
        async function reload() {
            await manager.bringToFront();
            await copyChromePackage(extension, installedPath);
            await manager.evaluate(id => {
                window.fixtureLifecycle = [];
                chrome.developerPrivate.onItemStateChanged.addListener(event => {
                    if (event.item_id === id) window.fixtureLifecycle.push(event.event_type);
                });
            }, id);
            const card = manager.locator('extensions-item').filter({hasText:'Reply Reader'});
            await card.locator('#dev-reload-button').click();
            try {
                await manager.waitForFunction(() => window.fixtureLifecycle.includes('LOADED'), null, {timeout:10000});
            } finally {
                console.log(surface + ' manager reload events: ' + (await manager.evaluate(() => window.fixtureLifecycle)).join(', '));
            }
            const current = (await cdp.send('Extensions.getExtensions')).extensions.find(entry => entry.id === id);
            assert.equal(current?.enabled, true, 'Reloaded extension must stay enabled.');
            assert.equal(current.version, expectedVersion, 'Chrome must load the replacement manifest.');
            console.log(surface + ': manager Reload verified ' + info.version + ' → ' + current.version);
        }
        await context.route('**/*', route => {
            const address = new URL(route.request().url());
            return address.origin === new URL(url).origin ?
                route.fulfill({status:200, contentType:'text/html', body:customSurface ? customSurface.fixture(address) : data.fixture(surface)}) : route.abort();
        });
        const page = await context.newPage();
        try {
            if (surface === 'auto-update' || surface === 'article') await customSurface.run({page,context,wire,emit,data,installedPath,extension,cdp,id});
            else if (customSurface) await customSurface.run({page,context,wire,emit,reload,data});
            else await testSurface(surface, url, page, wire, data, reload);
        }
        catch (error) {
            await diagnose(context, cdp, manager, page, wire, surface).catch(reason => console.error('Diagnostic failed:', reason.message));
            throw error;
        }
    } finally {
        try { if (context) await context.close(); }
        finally {
            if (wire) await wire.close();
            await fs.rm(root, {recursive:true, force:true});
        }
    }
}

async function run() {
    assert.equal(process.platform, 'linux', 'Run this test in a Linux cloud environment.');
    const extension = process.env.RR_TEST_EXTENSION_DIR ? path.resolve(process.env.RR_TEST_EXTENSION_DIR) : path.resolve(__dirname, '../chrome');
    const data = require('./Test-ChromeRead.cjs');
    if (process.argv.includes('--auto-update')) {
        const autoUpdate = require('./Test-ChromeAutoUpdate.cjs');
        await runSurface('auto-update', autoUpdate.url, extension, data, autoUpdate);
        return;
    }
    const failures = [];
    const web = require('./Test-ChromeWebSelection.cjs');
    const article = require('./Test-ChromeArticle.cjs');
    const confluence = require('./Test-ChromeConfluenceNative.cjs');
    const cases = [['gmail', data.gmail + '#inbox/fixture'],['jira','https://jira-fixture.atlassian.net/browse/RR-1'],
        ['web',web.url,web],['article',article.url,article],['confluence',confluence.url,confluence],['confluence-editor',confluence.editor.url,confluence.editor]];
    for (const [surface,url,customSurface] of cases) {
        if (process.argv.includes('--confluence') && !surface.startsWith('confluence')) continue;
        if (process.argv.includes('--article') && surface !== 'article') continue;
        try { await runSurface(surface, url, extension, data, customSurface); }
        catch (error) { console.error(surface, error); failures.push(error); }
    }
    if (failures.length) throw new AggregateError(failures, 'Chrome native fixture failures: ' + failures.length);
}

if (process.argv[2] === '--native-host') runHost();
else run().catch(error => { console.error(error); process.exitCode = 1; });
