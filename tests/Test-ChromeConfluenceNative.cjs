// Real native-messaging exercise. Test-ChromeConfluence.cjs supplies the same synthetic page as the paint tests.
const assert = require('node:assert/strict');
const {randomUUID} = require('node:crypto');
const {once} = require('node:events');
const published = require('./Test-ChromeConfluence.cjs');
const draft = require('./Test-ChromeConfluenceEditor.cjs');

async function run({page,wire,emit,reload,data}, specimen = published) {
    const {url,sentences,excerpt} = specimen;
    const editing = specimen === draft;
    await page.goto(url);
    await page.bringToFront();
    await page.evaluate(editing => {
        window.fixtureOriginalArticle = document.querySelector('[data-token="4"]').firstChild;
        if (editing) {
            window.fixtureOriginalDraft = document.getElementById('draft');
            window.fixtureOriginalDraft.focus();
            getSelection().collapse(window.fixtureOriginalArticle,2);
        }
    },editing);
    async function verifyDocument() {
        const state = await page.evaluate(editing => {
            const original = window.fixtureOriginalArticle;
            const sameNode = original === document.querySelector('[data-token="4"]')?.firstChild;
            if (!editing) return {sameNode};
            const selection = getSelection();
            return {sameNode, sameEditor:document.getElementById('draft') === window.fixtureOriginalDraft,
                focused:document.activeElement === window.fixtureOriginalDraft, collapsed:selection.isCollapsed,
                sameCaret:selection.anchorNode === original && selection.focusNode === original,
                anchorOffset:selection.anchorOffset, focusOffset:selection.focusOffset};
        },editing);
        assert.deepEqual(state,editing ? {sameNode:true,sameEditor:true,focused:true,collapsed:true,
            sameCaret:true,anchorOffset:2,focusOffset:2} : {sameNode:true});
    }
    let navigations = 0;
    page.on('framenavigated', frame => { if (frame === page.mainFrame()) navigations++; });
    await reload();
    const upgraded = wire.frames.length;
    await page.bringToFront();
    const presence = (message, socket) => message.type === 'presence' && message.source === 'confluence' && !socket.destroyed;
    const ready = await wire.next(upgraded, presence, 'Confluence toolbar readiness on the already-open page');
    const heartbeat = wire.frames.length;
    await wire.next(heartbeat, (m, socket) => presence(m,socket) && socket === ready.socket && m.target === ready.message.target,
        'Confluence idle heartbeat');
    assert.equal(navigations,0,'The Confluence document must remain open across the extension upgrade.');
    await verifyDocument();
    const requests = new Set();
    async function read(target) {
        const requestId = randomUUID(), start = wire.frames.length;
        requests.add(requestId);
        emit(target.socket,{type:'toolbarRead',target:target.message.target,requestId});
        const frame = await wire.next(start,m => m.type === 'read' && m.requestId === requestId,'Confluence native Read');
        assert.notEqual(frame.socket,target.socket);
        assert.equal(frame.message.source,'confluence');
        assert.equal(frame.message.target,target.message.target);
        assert.equal(frame.message.offset,0);
        return frame;
    }
    async function clear(frame) {
        emit(frame.socket,{type:'clear',session:frame.message.session});
        if (!frame.socket.destroyed) await once(frame.socket,'close',{signal:AbortSignal.timeout(5000)});
    }

    const full = await read(ready);
    data.sameText(full.message.text,sentences.join(' '));
    await clear(full);
    await verifyDocument();
    const beforeSelect = wire.frames.length;
    const chosen = await page.evaluate(() => {
        const first = document.querySelector('[data-token="4"]').firstChild;
        const last = document.querySelector('[data-token="7"]').firstChild;
        const range = new Range();
        range.setStart(first,0);
        range.setEnd(last,last.length);
        const selection = getSelection();
        selection.removeAllRanges();
        selection.addRange(range);
        return selection.toString();
    });
    assert.equal(chosen,excerpt);
    const excerptReady = await wire.next(beforeSelect,(m,s) => presence(m,s) && m.target !== ready.message.target,
        'Confluence explicit selection toolbar readiness');
    const selection = await read(excerptReady);
    assert.equal(selection.message.text,excerpt);
    await clear(selection);
    for (const {message} of wire.frames.slice(upgraded)) {
        assert.equal(message.source,'confluence','The upgraded extension must recognize this Confluence page.');
        if (message.type === 'read') {
            assert.ok(requests.delete(message.requestId),'Text may leave the page only for a matching explicit toolbar Read.');
        } else {
            assert.equal(message.type,'presence');
            assert.deepEqual(Object.keys(message).sort(),['source','target','type']);
            assert.match(message.target,/^[a-f0-9-]{36}$/i);
        }
    }
    assert.equal(requests.size,0);
    const label = editing ? 'Confluence editor: upgrade and Read preserved the focused draft caret at character two.' :
        'Confluence: already-open published page and title survived the upgrade.';
    console.log(label + ' The idle connection sent only metadata. Toolbar Read returned the intended document, then exactly the four selected words.');
}

module.exports = {url:published.url,fixture:published.fixture,run,
    editor:{url:draft.url,fixture:draft.fixture,run:options => run(options,draft)}};
