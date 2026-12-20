// Run with node tests/Test-ChromeRead.cjs with Playwright on NODE_PATH or installed locally.
// Uses Playwright's headless Chromium (npx playwright install chromium) and synthetic pages only.
const assert = require('node:assert/strict');
const fs = require('node:fs/promises');
const os = require('node:os');
const path = require('node:path');
const {performance} = require('node:perf_hooks');
const {setTimeout: delay} = require('node:timers/promises');
const {chromium} = require('playwright');
const {copyChromePackage} = require('./chrome-package.cjs');

const gmail = 'https://mail.google.com/mail/u/0/';
const jira = 'https://reader-fixture.atlassian.net/browse/RR-1';
const chromeDir = path.resolve(process.env.RR_TEST_EXTENSION_DIR || path.join(__dirname, '../chrome'));
const groups = [
    'Anchor the initial review.',
    'Compare monthly service totals.',
    'The repeated word matters.',
    'Verify each account balance.',
    'The repeated word matters.',
    'Record finished work today.',
    'Check several linked figures.',
    'Then estimate future demand.',
    'Confirm planned funding levels.',
    'Send the final summary.'
];
const words = groups.flatMap(line => line.split(' '));
const normalized = text => text.trim().replace(/\s+/g, ' ');
const sameText = (actual, expected) => assert.equal(normalized(actual), normalized(expected));

function fixture(surface) {
    let index = 0;
    const sentences = groups.map(group => {
        const spans = group.split(' ').map(word => {
            const tag = index === 26 ? 'a' : 'span';
            const attrs = tag === 'a' ? ' href="#reference"' : '';
            return '<' + tag + attrs + ' data-token="' + index++ + '">' + word + '</' + tag + '>';
        });
        return spans.join(' ');
    });
    const paragraphs = [[0], [1, 2], [3], [4], [5], [6, 7], [8], [9]]
        .map(indices => '<p>' + indices.map(index => sentences[index]).join(' ') + '</p>').join('');
    const content = paragraphs + '<button>Body control</button><span hidden>Hidden metadata</span>';
    const mail = '<div role="main"><h2>Administrative subject</h2>' +
        '<div class="adn" data-message-id="old" style="display:none"><div class="a3s">Prior message</div></div>' +
        '<div class="adn ads" data-message-id="open"><div>From Example · Reply all</div><div class="a3s aiL">' +
        content + '<div class="gmail_signature" data-smartmail="gmail_signature">Office signature</div>' +
        '<div class="gmail_quote">Earlier quoted text</div></div></div></div>';
    const issue = '<div data-scroller style="height:calc(100vh - 65px);overflow:auto"><main><h1>RR-1 Fixture issue</h1>' +
        '<section data-testid="issue.views.field.rich-text.description"><h2>Description</h2>' +
        '<div class="ak-renderer-document" id="description-val">' + content + '</div></section>' +
        '<section aria-label="Activity"><h2>Activity</h2><div class="ak-renderer-document" id="comment">' +
        'A separately selected comment.</div></section></main></div>';
    return '<!doctype html><meta charset="utf-8"><style>html{scroll-behavior:auto}body{margin:16px;font:20px/1.4 Arial;background:white;color:#111}' +
        'main,[role=main]{max-width:650px}p{margin:0;padding:16px 0}nav{font-size:14px}</style>' +
        '<nav>Inbox Filters Projects Settings</nav>' + (surface === 'gmail' ? mail : issue);
}

async function selectNode(page, selector) {
    await page.locator(selector).evaluate(node => {
        const range = document.createRange();
        range.selectNodeContents(node);
        const selection = window.getSelection();
        selection.removeAllRanges();
        selection.addRange(range);
    });
}

// The browser's actual Highlight registry contains the exact Ranges the compositor paints.
// The fixture's independent data-token IDs disambiguate repeated words and sentences.
function installHighlightObserver() {
    if (window.fixtureHighlights) return;
    const observed = new Map();
    let frame = 0;
    let previous = null;
    function inspect(index) {
        const range = [...(CSS.highlights.get('rr-spoken-word') || [])][0];
        if (!range) return null;
        const expected = document.querySelector('[data-token="' + index + '"]');
        if (!expected) return null;
        const independent = document.createRange();
        independent.selectNodeContents(expected);
        if (expected.dataset.wordStart) independent.setStart(expected.firstChild,Number(expected.dataset.wordStart));
        if (expected.dataset.wordEnd) independent.setEnd(expected.firstChild,Number(expected.dataset.wordEnd));
        const bounds = range.getBoundingClientRect();
        const expectedRect = independent.getClientRects()[0];
        const container = expected.closest('[data-scroller]');
        const clip = container ? container.getBoundingClientRect() : {top:0, bottom:innerHeight};
        const tie = expectedRect && Math.abs(bounds.x - expectedRect.x) < 1 && Math.abs(bounds.y - expectedRect.y) < 1 &&
            Math.abs(bounds.width - expectedRect.width) < 1 && Math.abs(bounds.height - expectedRect.height) < 1;
        const sentence = [...(CSS.highlights.get('rr-spoken-sentence') || [])];
        return {
            correct:expected.contains(range.startContainer) && expected.contains(range.endContainer) &&
                range.toString() === independent.toString() && tie,
            visible:bounds.top >= Math.max(0, clip.top) - 1 && bounds.bottom <= Math.min(clip.bottom, innerHeight) + 1 &&
                bounds.right > 0 && bounds.left < innerWidth,
            sentenceTokens:[...document.querySelectorAll('[data-token]')].filter(node =>
                sentence.some(r => r.intersectsNode(node.firstChild))).map(node => Number(node.dataset.token)),
            scroll:container ? container.scrollTop : window.scrollY
        };
    }
    function sample() {
        // The preceding animation frame has now had a paint opportunity. Inspect only new words.
        if (previous) {
            observed.set(previous.index, {...previous, time:performance.now()});
            previous = null;
        }
        const word = [...(CSS.highlights.get('rr-spoken-word') || [])][0]?.startContainer;
        const token = word?.parentElement?.closest('[data-token]');
        if (token && !observed.has(Number(token.dataset.token))) {
            const index = Number(token.dataset.token);
            const value = inspect(index);
            if (value?.correct && value.visible) previous = {index, ...value};
        }
        frame = requestAnimationFrame(sample);
    }
    window.fixtureHighlights = {
        inspect,
        start() { cancelAnimationFrame(frame); previous = null; observed.clear(); frame = requestAnimationFrame(sample); },
        finish() { cancelAnimationFrame(frame); return [...observed.values()]; }
    };
}

async function inspectCue(page, index) {
    await page.evaluate(installHighlightObserver);
    return page.evaluate(async index => {
        await new Promise(resolve => requestAnimationFrame(() => requestAnimationFrame(resolve)));
        return window.fixtureHighlights.inspect(index);
    }, index);
}

async function verifyPaint(page, index, name) {
    const png = await page.locator('[data-token="' + index + '"]').screenshot({scale:'css', caret:'initial'});
    const counts = await page.evaluate(async ([data, name]) => {
        const image = new Image();
        image.src = 'data:image/png;base64,' + data;
        await image.decode();
        const canvas = document.createElement('canvas');
        canvas.width = image.width;
        canvas.height = image.height;
        const brush = canvas.getContext('2d', {willReadFrequently: true});
        const css = getComputedStyle(document.documentElement);
        const fill = css.getPropertyValue(name === 'rr-spoken-word' ? '--rr-word-fill' : '--rr-sentence-fill').trim();
        // Old installed versions use native CSS fills. New versions can paint
        // rounded boxes at the same ranges while leaving the native fill clear.
        brush.fillStyle = fill || getComputedStyle(document.body, '::highlight(' + name + ')').backgroundColor;
        brush.fillRect(0, 0, 1, 1);
        const target = brush.getImageData(0, 0, 1, 1).data;
        if (!target[3]) return 0;
        brush.drawImage(image, 0, 0);
        const pixels = brush.getImageData(0, 0, canvas.width, canvas.height).data;
        let matching = 0;
        for (let i = 0; i < pixels.length; i += 4)
            if (pixels[i] === target[0] && pixels[i + 1] === target[1] && pixels[i + 2] === target[2]) matching++;
        return matching;
    }, [png.toString('base64'), name]);
    assert.ok(counts >= 10, name + ' must paint its own background on the expected word.');
}

function percentile(data, fraction) {
    return [...data].sort((a, b) => a - b)[Math.ceil(data.length * fraction) - 1];
}

async function play(surface, page, capture, sendCue, sentences = groups, firstToken = 0) {
    const cuePeriod = 160; // 150 words/min at normal speed, replayed at 2.5x
    const matches = [...capture.text.matchAll(/\S+/g)];
    assert.deepEqual(matches.map(match => match[0]),sentences.flatMap(line => line.split(' ')));
    const offsets = [];
    for (const sentence of sentences) {
        const length = sentence.split(' ').length;
        const first = offsets.length;
        const last = matches[first + length - 1];
        const sentenceTokens = Array.from({length}, (_, i) => firstToken + first + i);
        for (let i = 0; i < length; i++) offsets.push({sentenceStart:matches[first].index,
            sentenceEnd:last.index + last[0].length, sentenceTokens});
    }

    await page.setViewportSize({width:535, height:240});
    await page.evaluate(installHighlightObserver);
    // Compare monotonic timestamps across processes using the smallest round-trip measurement.
    let clock = {roundTrip:Infinity, offset:0};
    for (let i = 0; i < 7; i++) {
        const from = performance.now();
        const browserTime = await page.evaluate(() => performance.now());
        const to = performance.now();
        if (to - from < clock.roundTrip) clock = {roundTrip:to - from, offset:(from + to) / 2 - browserTime};
    }
    await page.evaluate(() => window.fixtureHighlights.start());
    const start = performance.now() + 75;
    const sent = [];
    const due = index => start + index * cuePeriod;
    const waitUntil = deadline => delay(Math.max(0, Math.ceil(deadline - performance.now())));
    let observations;
    try {
        // Each deadline belongs to the producer; browser readback and viewport changes never gate it.
        const publish = matches.map(async (match, index) => {
            await waitUntil(due(index));
            sent[index] = performance.now();
            await sendCue({type:'cue', session:capture.session, start:match.index, end:match.index + match[0].length,
                sentenceStart:offsets[index].sentenceStart, sentenceEnd:offsets[index].sentenceEnd});
        });
        const resize = waitUntil(due(17)).then(() => page.setViewportSize({width:365, height:215}));
        await Promise.all([...publish, resize, waitUntil(due(matches.length) + cuePeriod)]);
    } finally {
        observations = await page.evaluate(() => window.fixtureHighlights.finish());
    }

    const observed = new Map(observations.map(frame => [frame.index, frame]));
    const timing = matches.map((_, index) => {
        const frame = observed.get(firstToken + index);
        const painted = frame ? frame.time + clock.offset : null;
        return {index, producer:sent[index] - due(index),
            render:painted === null ? null : painted - sent[index], total:painted === null ? null : painted - due(index)};
    });
    const missed = timing.filter(row => row.total === null || row.total >= cuePeriod);
    const producer = timing.map(row => row.producer);
    const render = timing.filter(row => row.render !== null).map(row => row.render);
    const scrolls = new Set(observations.map(frame => frame.scroll));
    const stats = values => values.length ? Math.round(percentile(values, .95)) + '/' + Math.round(Math.max(...values)) + ' ms' : 'unobserved';
    console.log(surface + ': ' + observed.size + '/' + matches.length + ' visible word ranges, ' + scrolls.size +
        ' scroll positions, one resize, ' + missed.length + ' missed 160 ms deadlines. Producer delay p95/max ' + stats(producer) +
        ', send-to-painted-frame p95/max ' + stats(render) + ', clock uncertainty ±' + (clock.roundTrip / 2).toFixed(1) + ' ms.');
    if (missed.length) console.error(surface + ' missed words (index, producer, render, total in ms): ' + JSON.stringify(
        missed.map(row => [row.index, Math.round(row.producer), row.render === null ? null : Math.round(row.render),
            row.total === null ? null : Math.round(row.total)])));
    assert.equal(missed.length, 0, surface + ' missed a 2.5x cue deadline.');
    for (let i = 0; i < matches.length; i++) {
        assert.deepEqual(observed.get(firstToken + i).sentenceTokens, offsets[i].sentenceTokens, 'The highlighted sentence must cover its actual words at ' + i);
        assert.ok(timing[i].render >= -clock.roundTrip / 2 - 2, 'A newly published word must precede its observed paint.');
    }
    assert.ok(scrolls.size >= 3, surface + ' did not exercise multiple scroll positions.');
    await verifyPaint(page, firstToken + matches.length - 1, 'rr-spoken-word');
    await verifyPaint(page, firstToken + matches.length - 2, 'rr-spoken-sentence');
}

// Inside the temporary extension's service worker, replace only the outgoing native port.
// Its manifest also omits nativeMessaging and the production ID. No real speech host can run.
function nativeFixture() {
    const ports = [];
    const bridge = globalThis.fixtureBridge = {
        messages: [],
        current(source) {
            return ports.findLast(port => !port.closed && port.lastPresence?.source === source)?.lastPresence || null;
        },
        emit(message, source) {
            const port = source
                ? ports.findLast(p => !p.closed && p.lastPresence?.source === source)
                : ports.findLast(p => !p.closed && p.session === message.session);
            if (!port) throw new Error('No live test port for ' + message.type);
            port.listener(message);
        }
    };
    Object.defineProperty(chrome.runtime, 'connectNative', {value: () => {
        const port = {closed: false};
        ports.push(port);
        return {
            onMessage: {addListener(listener) { port.listener = listener; }},
            onDisconnect: {addListener() {}},
            postMessage(message) {
                if (port.closed) throw new Error('Disconnected test port');
                if (message.type === 'presence') port.lastPresence = message;
                if (message.type === 'read') port.session = message.session;
                bridge.messages.push(message);
            },
            disconnect() { port.closed = true; }
        };
    }});
    // Suspend exactly one real sendMessage before its delivery to reproduce a changed
    // tab or message in the gap between a toolbar click and the page receiving it.
    const send = chrome.tabs.sendMessage.bind(chrome.tabs);
    Object.defineProperty(chrome.tabs, 'sendMessage', {value: async (...args) => {
        if (bridge.holdCapture && args[1]?.type === 'rr.toolbarCapture') {
            bridge.holdCapture = false;
            await new Promise(resolve => { bridge.releaseCapture = resolve; });
            bridge.releaseCapture = null;
        }
        return send(...args);
    }});
}

async function pollWorker(worker, probe, argument, description) {
    const deadline = performance.now() + 7000;
    do {
        const state = await worker.evaluate(probe, argument);
        if (state) return state;
        await delay(35);
    } while (performance.now() < deadline);
    throw new Error('Timed out waiting for ' + description);
}

async function waitTarget(worker, source, previous) {
    return pollWorker(worker, ([source, previous]) => {
        const current = globalThis.fixtureBridge.current(source);
        return current && current.target !== previous ? current : null;
    }, [source, previous], source + ' toolbar target');
}

async function pressToolbar(worker, target, hold = false) {
    return worker.evaluate(({target, hold}) => {
        const requestId = crypto.randomUUID();
        if (hold) globalThis.fixtureBridge.holdCapture = true;
        globalThis.fixtureBridge.emit({type: 'toolbarRead', target: target.target, requestId}, target.source);
        return requestId;
    }, {target, hold});
}

async function readFromToolbar(worker, surface) {
    const target = await waitTarget(worker, surface);
    const requestId = await pressToolbar(worker, target);
    const message = await pollWorker(worker, id => globalThis.fixtureBridge.messages.find(
        m => m.type === 'read' && m.requestId === id), requestId, 'correlated ' + surface + ' read');
    assert.equal(message.target, target.target, 'The read must identify the advertised passage.');
    assert.equal(message.source, surface);
    return message;
}

function checkPresencePrivacy(messages) {
    assert.ok(messages.some(m => m.type === 'presence'), 'An eligible page must announce itself.');
    for (const message of messages.filter(m => m.type === 'presence')) {
        assert.deepEqual(Object.keys(message).sort(), ['source', 'target', 'type']);
        assert.match(message.source, /^(gmail|jira)$/);
        assert.match(message.target, /^[a-zA-Z0-9_-]{12,96}$/);
    }
}

async function testToolbarRouting(context, page, worker, surface, url) {
    let first = await waitTarget(worker, surface);
    await selectNode(page, '[data-token="8"]');
    const selection = await waitTarget(worker, surface, first.target);
    await selectNode(page, '[data-token="16"]');
    const sameWordsElsewhere = await waitTarget(worker, surface, selection.target);
    const excerpt = await readFromToolbar(worker, surface);
    assert.equal(excerpt.text, words[16]);
    assert.equal(excerpt.target, sameWordsElsewhere.target,
        'Equal words selected from a different paragraph must have their own target.');
    await worker.evaluate(session => globalThis.fixtureBridge.emit({type:'clear', session}), excerpt.session);
    await page.evaluate(() => getSelection().removeAllRanges());
    first = await waitTarget(worker, surface, sameWordsElsewhere.target);
    if (surface === 'gmail') {
        const pending = await pressToolbar(worker, first, true);
        await pollWorker(worker, () => Boolean(globalThis.fixtureBridge.releaseCapture), undefined, 'reused message capture');
        await page.locator('[data-message-id="open"]').evaluate(node => node.setAttribute('data-message-id', 'same-body'));
        await worker.evaluate(() => globalThis.fixtureBridge.releaseCapture());
        await waitTarget(worker, surface, first.target);
        const sameBody = await readFromToolbar(worker, surface);
        sameText(sameBody.text, groups.join(' '));
        assert.equal(await worker.evaluate(id => globalThis.fixtureBridge.messages.some(
            m => m.type === 'read' && m.requestId === id), pending), false,
            'A reused DOM container with a different Gmail message ID must invalidate the previous request.');
        await worker.evaluate(session => globalThis.fixtureBridge.emit({type:'clear', session}), sameBody.session);
        await page.locator('[data-message-id="same-body"]').evaluate(node => node.setAttribute('data-message-id', 'open'));
        first = await waitTarget(worker, surface, sameBody.target);
    }
    await worker.evaluate(() => { globalThis.fixtureBridge.messages.length = 0; });
    const requestId = await pressToolbar(worker, first, true);
    await pollWorker(worker, () => Boolean(globalThis.fixtureBridge.releaseCapture),
        undefined, 'an in-flight page capture');

    // Change the current document's message or issue without replacing the tab.
    const replacement = 'A different ' + surface + ' passage for the toolbar.';
    await page.evaluate(([surface, text]) => {
        if (surface === 'gmail') {
            const current = document.querySelector('[data-message-id="open"]');
            const next = current.cloneNode(true);
            next.setAttribute('data-message-id', 'replacement');
            next.querySelector('.a3s').textContent = text;
            current.replaceWith(next);
        } else {
            history.pushState(null, '', '/browse/RR-2');
            document.querySelector('h1').textContent = 'RR-2 Next fixture';
            const old = document.querySelector('#description-val');
            const next = old.cloneNode(false);
            next.textContent = text;
            old.replaceWith(next);
        }
    }, [surface, replacement]);
    await worker.evaluate(() => globalThis.fixtureBridge.releaseCapture());
    const second = await waitTarget(worker, surface, first.target);
    assert.notEqual(second.target, first.target);
    const nextRead = await readFromToolbar(worker, surface);
    sameText(nextRead.text, replacement);
    const messages = await worker.evaluate(() => globalThis.fixtureBridge.messages);
    checkPresencePrivacy(messages);
    assert.ok(!messages.some(m => m.type === 'read' && m.requestId === requestId),
        'A toolbar press queued for the previous message must not start audio for the replacement.');
    assert.deepEqual(messages.filter(m => m.type === 'read').map(m => m.requestId), [nextRead.requestId],
        'Body text may cross the native port only on the independently requested read.');
    await worker.evaluate(session => globalThis.fixtureBridge.emit({type:'clear', session}), nextRead.session);

    const focused = await waitTarget(worker, surface);
    const tabSwitch = await pressToolbar(worker, focused, true);
    await pollWorker(worker, () => Boolean(globalThis.fixtureBridge.releaseCapture), undefined, 'tab-switch capture');
    const other = await context.newPage();
    await other.goto('about:blank');
    await other.bringToFront();
    await worker.evaluate(() => globalThis.fixtureBridge.releaseCapture());
    await pollWorker(worker, source => !globalThis.fixtureBridge.current(source), surface, 'old tab to withdraw');
    await other.close();
    await page.bringToFront();
    const afterFocus = await readFromToolbar(worker, surface);
    sameText(afterFocus.text, replacement);
    assert.equal(await worker.evaluate(id => globalThis.fixtureBridge.messages.some(
        m => m.type === 'read' && m.requestId === id), tabSwitch), false);
    await worker.evaluate(session => globalThis.fixtureBridge.emit({type:'clear', session}), afterFocus.session);

    const targetWindow = await worker.evaluate(async () => (await chrome.windows.getLastFocused()).id);
    const alternateWindow = await worker.evaluate(async () => (await chrome.windows.create({url:'about:blank', focused:true})).id);
    try {
        await pollWorker(worker, id => chrome.windows.get(id).then(win => win.focused),
            alternateWindow, 'second Chrome window to gain actual browser focus');
        await pollWorker(worker, source => !globalThis.fixtureBridge.current(source), surface, 'unfocused window to withdraw');
    } finally {
        await worker.evaluate(id => chrome.windows.remove(id), alternateWindow);
    }
    await worker.evaluate(id => chrome.windows.update(id, {focused:true}), targetWindow);
    await page.bringToFront();
    await waitTarget(worker, surface);
    await page.evaluate(() => {
        const editor = document.createElement('textarea');
        editor.id = 'toolbar-editor';
        document.body.append(editor);
        editor.focus();
    });
    await pollWorker(worker, source => !globalThis.fixtureBridge.current(source), surface, 'editing state to withdraw');
    await page.locator('#toolbar-editor').evaluate(node => node.remove());
    await waitTarget(worker, surface);
    await page.locator(surface === 'gmail' ? '.a3s' : '[data-testid="issue.views.field.rich-text.description"]')
        .evaluateAll(nodes => nodes.forEach(node => node.remove()));
    await pollWorker(worker, source => !globalThis.fixtureBridge.current(source), surface, 'empty page to withdraw');
    console.log(surface + ': scoped presence, repeated selections, same-tab replacement, in-flight tab switch, second-window focus, editor and missing passage passed.');
    await page.goto(url);
}

async function waitMessage(worker, type, count) {
    const deadline = performance.now() + 4000;
    do {
        const message = await worker.evaluate(([type, count]) => globalThis.fixtureBridge.messages
            .filter(message => message.type === type)[count - 1], [type, count]);
        if (message) return message;
        await delay(30);
    } while (performance.now() < deadline);
    throw new Error('No ' + type + ' message after the user gesture.');
}

async function testControls(page, worker, surface) {
    await worker.evaluate(() => { globalThis.fixtureBridge.messages.length = 0; });
    await page.reload();
    await page.bringToFront();
    if (surface === 'jira') {
        const description = page.locator('#description-val');
        await description.evaluate(node => {
            node.addEventListener('click', event => {
                if (event.target.closest('button')) node.dataset.buttonClicks = '1';
                if (!event.target.closest('[data-token]') || event.target.closest('a') || !getSelection().isCollapsed) return;
                // Jira's description listens in the bubble phase and opens its inline editor.
                const editor = document.createElement('textarea');
                editor.dataset.fixtureEditor = '';
                node.after(editor);
                editor.focus();
            });
        });
        await page.locator('[data-token="9"]').click();
        await page.locator('[data-fixture-editor]').waitFor({state: 'visible'});
        await page.locator('[data-fixture-editor]').evaluate(editor => editor.remove());
    }
    const player = page.getByRole('button', {name: 'Read from this paragraph'});
    await page.locator('nav').hover();
    await player.waitFor({state: 'hidden'});
    await page.locator('[data-token="16"]').hover();
    await player.click({timeout: 3500});
    const read = await waitMessage(worker, 'read', 1);
    sameText(read.text, groups.join(' '));
    const matches = [...read.text.matchAll(/\S+/g)];
    assert.equal(read.offset, matches[16].index, 'Play starts on this occurrence of the paragraph.');
    await worker.evaluate(cue => globalThis.fixtureBridge.emit(cue), {
        type: 'cue', session: read.session, start: read.offset, end: read.offset + matches[16][0].length,
        sentenceStart: read.offset, sentenceEnd: matches[19].index + matches[19][0].length
    });
    await page.waitForFunction(() => CSS.highlights.has('rr-spoken-word'));
    for (const [i, word] of [9, 30].entries()) {
        await page.locator('[data-token="' + word + '"]').click();
        const seek = await waitMessage(worker, 'seek', i + 1);
        assert.equal(seek.session, read.session);
        assert.equal(seek.offset, matches[word - word % 4].index, 'Seek to clicked sentence start.');
        if (surface === 'jira') assert.equal(await page.locator('[data-fixture-editor]').count(), 0,
            'Jira cannot open its editor from a sentence click during playback.');
    }
    if (surface === 'jira') {
        await page.getByRole('button', {name: 'Body control'}).click();
        assert.equal(await page.locator('#description-val').getAttribute('data-button-clicks'), '1',
            'The app must still receive its own button clicks.');
    }

    const from = page.locator('[data-token="20"]');
    const to = page.locator('[data-token="21"]');
    await from.scrollIntoViewIfNeeded();
    const first = await from.boundingBox(), last = await to.boundingBox();
    await page.mouse.move(first.x + 1, first.y + first.height / 2);
    await page.mouse.down();
    await page.mouse.move(last.x + last.width - 1, last.y + last.height / 2, {steps: 8});
    await page.mouse.up();
    assert.ok((await page.evaluate(() => String(getSelection()))).includes(words[20].slice(2)), 'Native drag selection is preserved.');
    await page.locator('a[href="#reference"]').click();
    await page.waitForURL(/#reference$/);
    const seeks = await worker.evaluate(() => globalThis.fixtureBridge.messages.filter(m => m.type === 'seek').length);
    assert.equal(seeks, 2, 'A link click and drag must not seek.');
    console.log(surface + ': trusted hover Play started at the chosen paragraph; clicks sought to sentences 3 and 8 within paragraphs. Link and drag selection passed.');
}

async function testMailLines(page, worker) {
    await worker.evaluate(() => { globalThis.fixtureBridge.messages.length = 0; });
    await page.locator('[data-message-id="open"] .a3s').evaluate(node => {
        node.innerHTML = '<div>First line of the note.<br><br><b id="br-start">Another</b> line begins here.</div>';
    });
    await page.locator('#br-start').hover();
    await page.getByRole('button', {name: 'Read from this paragraph'}).click({timeout: 3500});
    const read = await waitMessage(worker, 'read', 1);
    sameText(read.text, 'First line of the note. Another line begins here.');
    assert.equal(read.offset, read.text.indexOf('Another'), 'A BR-separated visual paragraph starts at its own word.');
    await worker.evaluate(session => globalThis.fixtureBridge.emit({type: 'clear', session}), read.session);
}

async function testOpenGmail(page, worker, send) {
    await page.reload();
    await page.bringToFront();
    const first = await waitTarget(worker, 'gmail');
    await worker.evaluate(() => { fixtureBridge.messages.length = 0; });
    await page.locator('[role="main"]').evaluate(main => {
        main.innerHTML = '<h2>Thread subject</h2><div class="adn"><div id="header">Sender and date</div>' +
            '<div data-message-id="a"><div class="a3s"><div>From: Alex<br>To: Team<br>Subject: Plan</div>' +
            '<p><b>Hi team, </b><span id="one">Confirm the change.</span></p>' +
            '<p><span id="two">Call tomorrow.</span></p><div class="gmail_quote">Previous</div></div></div></div>' +
            '<div class="adn" data-message-id="b"><div data-message-body><span id="other">Different message.</span></div></div>' +
            '<div role="dialog"><div data-message-id="draft"><div contenteditable="true" class="a3s" id="draft">Draft.</div></div></div>';
    });
    const capture = () => send({type:'rr.capture'});
    const clear = session => worker.evaluate(session => fixtureBridge.emit({type:'clear',session,completed:true}), session);
    const cancelled = session => pollWorker(worker, id => fixtureBridge.messages.some(m =>
        m.type === 'cancel' && m.session === id), session, 'cancellation of the old Gmail session');
    await pollWorker(worker, () => !fixtureBridge.current('gmail'), null, 'ambiguous thread to withdraw');
    assert.equal((await capture()).ok, false, 'Multiple expanded bodies require an explicit choice.');
    assert.equal((await send({type:'rr.toolbarCapture',target:first.target})).ok,false);
    await page.locator('#one').hover();
    assert.equal((await capture()).ok,false,'Hover alone cannot choose an email.');
    await page.evaluate(() => {
        const selection = getSelection();
        selection.setBaseAndExtent(document.querySelector('#two').firstChild,0,document.querySelector('#other').firstChild,5);
    });
    assert.equal((await capture()).ok,false,'A selection across messages must not be read.');
    await selectNode(page,'#two');
    const excerpt = await capture();
    assert.equal(excerpt.text,'Call tomorrow.');
    await send({type:'rr.clear',session:excerpt.session});
    await page.evaluate(() => getSelection().removeAllRanges());

    await page.locator('#header').click();
    const read = await readFromToolbar(worker,'gmail');
    sameText(read.text,'Confirm the change. Call tomorrow.');
    await page.locator('#other').click();
    await cancelled(read.session);
    await waitTarget(worker,'gmail',read.target);
    const second = await readFromToolbar(worker,'gmail');
    assert.equal(second.text,'Different message.');
    await page.locator('[data-message-id="b"]').evaluate(el => el.dataset.messageId = 'reused');
    await cancelled(second.session);
    assert.equal((await capture()).ok,false,'A recycled message cannot inherit the clicked identity.');

    for (const [i,selector] of ['#one','#two'].entries()) {
        await page.locator(selector).hover();
        await page.getByRole('button',{name:'Read from this paragraph'}).click({timeout:3500});
        const part = await waitMessage(worker,'read',3 + i);
        sameText(part.text,read.text);
        assert.equal(part.offset,part.text.indexOf(i ? 'Call' : 'Confirm'));
        await clear(part.session);
        await page.waitForFunction(() => !CSS.highlights.has('rr-spoken-word'));
    }
    const chosen = await readFromToolbar(worker,'gmail');
    sameText(chosen.text, read.text);
    await page.locator('[data-message-id="a"]').evaluate(el => el.style.display = 'none');
    await cancelled(chosen.session);
    await page.locator('#draft').focus();
    await selectNode(page,'#draft');
    assert.equal((await capture()).ok,false,'Draft text cannot be read.');
    assert.equal(await worker.evaluate(() => fixtureBridge.messages.filter(m => m.type === 'read').length),5,
        'Only the five deliberate Play/Read requests can start speech.');
    console.log('Gmail: explicit thread choice, single-body selection, cancellation, paragraph starts, draft and end boundaries passed.');
}

async function run() {
    const confluence = require('./Test-ChromeConfluence.cjs');
    const editor = require('./Test-ChromeConfluenceEditor.cjs');
    const focused = process.argv.includes('--confluence');
    const playerOnly = process.argv.includes('--player');
    const pagesOnly = process.argv.includes('--pages');
    const tmp = await fs.mkdtemp(path.join(os.tmpdir(), 'rr-chrome-fixture-'));
    let context;
    try {
        const extension = path.join(tmp, 'extension');
        const manifest = await copyChromePackage(chromeDir, extension);
        const manifestFile = path.join(extension, 'manifest.json');
        assert.ok(!manifest.host_permissions?.includes('<all_urls>'), 'The extension does not request the <all_urls> match pattern.');
        // A synthetic driver has no toolbar gesture. Grant only these intercepted in-memory fixture origins.
        manifest.host_permissions = ['https://mail.google.com/*', 'https://reader-fixture.atlassian.net/*', 'https://wiki-fixture.atlassian.net/*',
            'https://guide.example.test/*', 'http://guide.example.test/*'];
        delete manifest.key;
        manifest.permissions = manifest.permissions.filter(permission => permission !== 'nativeMessaging');
        await fs.writeFile(manifestFile, JSON.stringify(manifest));
        const background = path.join(extension, manifest.background.service_worker);
        await fs.writeFile(background, '(' + nativeFixture.toString() + ')();\n' + await fs.readFile(background, 'utf8'));
        context = await chromium.launchPersistentContext(path.join(tmp, 'profile'), {
            channel: 'chromium', headless: true, viewport: {width: 535, height: 240},
            ...(process.env.RR_TEST_CHROMIUM ? {executablePath: process.env.RR_TEST_CHROMIUM} : {}),
            args: ['--disable-extensions-except=' + extension, '--load-extension=' + extension, '--disable-background-networking']
        });
        await context.route('**/*', route => {
            const url = new URL(route.request().url());
            if (url.origin === new URL(editor.url).origin)
                return route.fulfill({status:200,contentType:'text/html',body:editor.fixture(url.href)});
            if (url.origin === new URL(confluence.url).origin && url.pathname.startsWith('/wiki/'))
                return route.fulfill({status:200,contentType:'text/html',body:confluence.fixture(url.href)});
            if (url.origin === new URL(gmail).origin || url.origin === new URL(jira).origin)
                return route.fulfill({status: 200, contentType: 'text/html', body: fixture(url.hostname === 'mail.google.com' ? 'gmail' : 'jira')});
            return route.abort();
        });
        const worker = context.serviceWorkers()[0] || await context.waitForEvent('serviceworker');
        if (!focused && !playerOnly) {
            await require('./Test-ChromePages.cjs')({context,worker,readFromToolbar,waitMessage,waitTarget,sameText});
            if (pagesOnly) return;
        }
        if (playerOnly) {
            await require('./Test-ChromePagePlayer.cjs').run({context,worker,pollWorker,selectNode,sameText,gmail,groups});
            return;
        }
        for (const [surface, url] of (focused ? [] : [['gmail', gmail + '#inbox/fixture'], ['jira', jira]])) {
            await worker.evaluate(() => { globalThis.fixtureBridge.messages.length = 0; });
            const page = await context.newPage();
            await page.goto(url);
            const tab = await worker.evaluate(async url => {
                const tab = (await chrome.tabs.query({})).find(t => t.url === url);
                if (!tab) throw new Error('Fixture tab missing');
                const target = {tabId: tab.id};
                const scripts = chrome.runtime.getManifest().content_scripts[0];
                await chrome.scripting.insertCSS({target, files: scripts.css, origin: 'USER'});
                await chrome.scripting.executeScript({target, files: scripts.js});
                return tab.id;
            }, url);
            const send = message => worker.evaluate(([tabId, message]) => chrome.tabs.sendMessage(tabId, message), [tab, message]);
            const capture = await send({type: 'rr.capture'});
            assert.ok(capture?.ok, surface + ' automatic read failed: ' + capture?.reason);
            sameText(capture.text, groups.join(' '));
            assert.equal(capture.source, surface);
            await page.bringToFront();
            await waitTarget(worker, surface);
            const idle = await worker.evaluate(() => globalThis.fixtureBridge.messages);
            checkPresencePrivacy(idle);
            assert.ok(idle.every(m => m.type === 'presence'), 'Opening a page can announce only an opaque toolbar target.');
            // Start via the desktop toolbar's native control port and run its actual page renderer.
            const read = await readFromToolbar(worker, surface);
            assert.equal(read.offset, 0);
            sameText(read.text, capture.text);
            await play(surface, page, read, cue => worker.evaluate(value => globalThis.fixtureBridge.emit(value), cue));
            await worker.evaluate(session => globalThis.fixtureBridge.emit({type: 'clear', session}), read.session);
            await page.waitForFunction(() => !CSS.highlights.has('rr-spoken-word'));
            assert.equal(await page.evaluate(() => CSS.highlights.has('rr-spoken-word')), false);

            const explicit = surface === 'gmail' ? '.gmail_quote' : '#comment';
            await selectNode(page, explicit);
            const override = await send({type: 'rr.capture'});
            assert.ok(override.ok, 'Deliberate excerpt should be available.');
            sameText(override.text, surface === 'gmail' ? 'Earlier quoted text' : 'A separately selected comment.');
            await page.locator(explicit).evaluate(node => node.replaceChildren(document.createTextNode('Different text in the same location.')));
            const stale = await send({type: 'rr.cue', session: override.session, start: 0, end: 1});
            assert.equal(stale?.ok, false, 'A replaced text node cannot supply a word position.');
            assert.equal(await page.evaluate(() => CSS.highlights.has('rr-spoken-word')), false);

            await page.evaluate(() => getSelection().removeAllRanges());
            const recaptured = await send({type: 'rr.capture'});
            assert.ok(recaptured.ok);
            await page.evaluate(() => history.pushState(null, '', location.pathname + '?other-resource=1'));
            const navigated = await send({type: 'rr.cue', session: recaptured.session, start: 0, end: 6});
            assert.equal(navigated?.ok, false, 'A navigated tab must reject a cue for the old passage.');
            assert.equal(await page.evaluate(() => CSS.highlights.has('rr-spoken-word')), false);
            await page.goto(url);
            await testToolbarRouting(context, page, worker, surface, url);
            await testControls(page, worker, surface);
            if (surface === 'gmail') {
                await testMailLines(page, worker);
                await testOpenGmail(page, worker, send);
            }
            await require('./Test-ChromeNarration.cjs')({surface, page, worker, send, sameText,
                selectNode, waitTarget, readFromToolbar, waitMessage, pollWorker});
            await page.locator(surface === 'gmail' ? '.a3s' : '[data-testid="issue.views.field.rich-text.description"]')
                .evaluateAll(nodes => nodes.forEach(node => node.remove()));
            await page.evaluate(() => getSelection().removeAllRanges());
            const empty = await send({type: 'rr.capture'});
            assert.equal(empty?.ok, false, 'An empty body or description cannot fall through to the surrounding page.');
            await page.close();
        }
        const errors = [];
        for (const scenario of [confluence,editor]) {
            const page = await context.newPage();
            try {
                await page.goto(scenario.url);
                await page.bringToFront();
                const tabId = await worker.evaluate(async () => (await chrome.tabs.query({active:true,lastFocusedWindow:true}))[0].id);
                const send = async message => {
                    // Declarative document_idle scripts may arrive after navigation's load event.
                    const deadline = Date.now() + 2500;
                    while (true) {
                        try { return await worker.evaluate(([id,m]) => chrome.tabs.sendMessage(id,m),[tabId,message]); }
                        catch (error) {
                            if (!String(error).includes('Receiving end does not exist') || Date.now() >= deadline) throw error;
                            await delay(30);
                        }
                    }
                };
                await scenario.run({page,worker,send,play,verifyPaint,sameText,pollWorker,waitTarget,readFromToolbar});
            } catch (error) {
                console.error('Confluence fixture failure for ' + scenario.url, error);
                errors.push(error);
            } finally { await page.close(); }
        }
        if (focused) {
            const page = await context.newPage();
            try {
                await page.goto(jira);
                await page.bringToFront();
                const read = await readFromToolbar(worker,'jira');
                sameText(read.text,groups.join(' '));
                await worker.evaluate(session => globalThis.fixtureBridge.emit({type:'clear',session}),read.session);
                console.log('Jira issue regression: exact description was read with Jira source on the same tenant.');
            } finally { await page.close(); }
        }
        if (errors.length) throw new AggregateError(errors,'Confluence browser regressions: ' + errors.length);
        if (!focused) await require('./Test-ChromePagePlayer.cjs').run({context,worker,pollWorker,selectNode,sameText,gmail,groups});
    } finally {
        if (context) await context.close();
        await fs.rm(tmp, {recursive: true, force: true, maxRetries: 4, retryDelay: 200});
    }
}

module.exports = {fixture, gmail, jira, groups, inspectCue, play, sameText};
if (require.main === module) run().catch(error => { console.error(error); process.exitCode = 1; });
