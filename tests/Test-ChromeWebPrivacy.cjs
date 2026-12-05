// Exercises the production extension through its native host on an ordinary, synthetic webpage.
const assert = require('node:assert/strict');
const {randomUUID} = require('node:crypto');
const {setTimeout: delay} = require('node:timers/promises');

module.exports = async function testWebPrivacy({page, context, wire, emit, url}) {
    assert.equal(page.url(), url);
    const excerpt = 'Copper delivery schedules.';
    const from = wire.frames.length;
    const reads = new Map();
    const rejectedIds = new Set();
    const isReady = m => m.type === 'presence' && m.source === 'web';
    const previous = wire.frames.filter(frame => isReady(frame.message)).at(-1);
    assert.ok(previous, 'The timed selection had to reach the native toolbar first.');

    function expectReadyAfter(cut, old) {
        return wire.next(cut, (m, socket) => isReady(m) && m.target !== old.message.target &&
            !socket.destroyed, 'new native target for the current webpage selection');
    }
    async function select(id, start = 0, end = null, replace = false) {
        await page.locator('#' + id).evaluate((el, {start, end, replace}) => {
            if (replace) el.firstChild.replaceWith(document.createTextNode(el.firstChild.data));
            const node = el.firstChild;
            const range = new Range();
            range.setStart(node, start);
            range.setEnd(node, end ?? node.length);
            const selection = getSelection();
            selection.removeAllRanges();
            selection.addRange(range);
        }, {start,end,replace});
    }
    async function waitClosed(frame, reason) {
        const deadline = Date.now() + 6000;
        while (!frame.socket.destroyed && Date.now() < deadline) await delay(25);
        assert.ok(frame.socket.destroyed, reason + ' must withdraw the native toolbar target.');
    }
    function tryStale(socket, target) {
        if (socket.destroyed) return;
        const requestId = randomUUID();
        rejectedIds.add(requestId);
        emit(socket, {type:'toolbarRead',target,requestId});
    }
    async function tryReplacement(old, id, start, end, replace = false) {
        const cut = wire.frames.length;
        await select(id,start,end,replace);
        // It is valid for the previous port to close before the request makes the round trip.
        tryStale(old.socket, old.message.target);
        const current = await expectReadyAfter(cut,old);
        await waitClosed(old,'A changed selection');
        // Deliver the stale token to a known-live port as well, before exercising a valid request.
        tryStale(current.socket, old.message.target);
        return current;
    }

    let cut = wire.frames.length;
    await select('alternate');
    const original = await expectReadyAfter(cut,previous);
    const shorter = await tryReplacement(original,'alternate',7,15);
    const duplicate = await tryReplacement(shorter,'duplicate',7,15);
    const replacement = await tryReplacement(duplicate,'duplicate',7,15,true);
    const requestId = randomUUID();
    reads.set(requestId,'delivery');
    cut = wire.frames.length;
    emit(replacement.socket,{type:'toolbarRead',target:replacement.message.target,requestId});
    const accepted = await wire.next(cut, m => m.type === 'read' && m.requestId === requestId, 'explicit native Read of new text node');
    assert.equal(accepted.message.text,'delivery');
    assert.equal(accepted.message.target,replacement.message.target);
    assert.notEqual(accepted.socket,replacement.socket);
    emit(accepted.socket,{type:'clear',session:accepted.message.session});
    await waitClosed(accepted,'A finished native read');

    cut = wire.frames.length;
    await select('alternate');
    const beforeSwitch = await expectReadyAfter(cut,replacement);
    const blank = await context.newPage();
    try {
        await blank.bringToFront();
        await waitClosed(beforeSwitch,'A switch to another tab');
        const blurred = wire.frames.length;
        await delay(400);
        assert.ok(!wire.frames.slice(blurred).some(f => isReady(f.message)), 'An inactive tab must not publish its selection.');
        cut = wire.frames.length;
        await page.bringToFront();
        const restored = await wire.next(cut,(m,socket) => isReady(m) && socket !== beforeSwitch.socket && !socket.destroyed,
            'a new native control connection for the unchanged selection after returning to its tab');
        assert.ok(beforeSwitch.socket.destroyed);
        assert.equal(await page.evaluate(() => getSelection().toString()),excerpt);
        const returnedId = randomUUID(), returnedCut = wire.frames.length;
        reads.set(returnedId,excerpt);
        emit(restored.socket,{type:'toolbarRead',target:restored.message.target,requestId:returnedId});
        const returned = await wire.next(returnedCut,m => m.type === 'read' && m.requestId === returnedId,
            'a correlated Read for the selected passage after tab return');
        assert.equal(returned.message.text,excerpt);
        assert.equal(returned.message.target,restored.message.target);
        assert.notEqual(returned.socket,restored.socket);
        emit(returned.socket,{type:'clear',session:returned.message.session});
        await waitClosed(returned,'Completing the explicit read after tab return');
        await page.evaluate(() => getSelection().removeAllRanges());
        await waitClosed(restored,'Clearing a selection');
    } finally {
        await blank.close();
    }

    // Confirm that ordinary pages do not mount the Gmail/Jira hover control when idle.
    await page.locator('#alternate').hover();
    await delay(200);
    assert.equal(await page.getByRole('button',{name:'Read from this paragraph'}).count(),0);

    const privateCut = wire.frames.length;
    await page.locator('#editor').focus();
    await select('editor');
    await delay(350);
    for (const id of ['password','notes']) {
        const field = page.locator('#' + id);
        await field.fill('Private synthetic input');
        await field.evaluate(el => { el.focus(); el.select(); });
        await delay(350);
    }
    assert.ok(!wire.frames.slice(privateCut).some(f => isReady(f.message)), 'Editor and form selections cannot enable native Read.');
    await page.evaluate(() => {
        const field = document.activeElement;
        if (field instanceof HTMLTextAreaElement || field instanceof HTMLInputElement) field.setSelectionRange(0,0);
        field?.blur();
        getSelection().removeAllRanges();
    });
    const idleFrame = wire.frames.length;
    const idleConnections = wire.connectionCount;
    assert.ok(Number.isInteger(idleConnections) && idleConnections > 0,'The harness must count actual native host connections.');
    const fresh = await context.newPage();
    try {
        await fresh.goto(url + '?fresh=1');
        await fresh.bringToFront();
        assert.equal(await fresh.evaluate(() => getSelection().toString()),'');
        await delay(3250);
        assert.equal(wire.connectionCount,idleConnections,'Opening an ordinary page without a selection must not launch a native host.');
        assert.equal(wire.frames.length,idleFrame,'Opening an ordinary page without a selection must leave the native wire idle.');

        const passage = fresh.locator('#alternate');
        await passage.scrollIntoViewIfNeeded();
        const glyphs = await passage.evaluate(el => {
            const text = el.firstChild, word = 'Copper';
            if (!text.data.startsWith(word)) throw Error('Missing synthetic selection target.');
            const range = new Range();
            range.setStart(text,0);
            range.setEnd(text,1);
            const first = range.getBoundingClientRect();
            range.setStart(text,word.length - 1);
            range.setEnd(text,word.length);
            const last = range.getBoundingClientRect();
            return {x1:first.left + .1,y1:first.top + first.height / 2,x2:last.right - .1,y2:last.top + last.height / 2};
        });
        await fresh.mouse.move(glyphs.x1,glyphs.y1);
        await fresh.mouse.down();
        await fresh.mouse.move(glyphs.x2,glyphs.y2,{steps:8});
        await fresh.mouse.up();
        assert.equal(await fresh.evaluate(() => getSelection().toString()),'Copper','A physical drag selected exactly the first word.');
        // Ignore any intermediate range announced while the pointer was moving.
        // The stable selection sends a native heartbeat even if the initial event already arrived.
        await delay(240);
        const ready = await wire.next(wire.frames.length, (m,socket) => isReady(m) && !socket.destroyed, 'settled pointer selection on a new tab');
        const dragRequest = randomUUID();
        reads.set(dragRequest,'Copper');
        const readCut = wire.frames.length;
        emit(ready.socket,{type:'toolbarRead',target:ready.message.target,requestId:dragRequest});
        const dragRead = await wire.next(readCut,m => m.type === 'read' && m.requestId === dragRequest,'native Read after physical pointer selection');
        assert.equal(dragRead.message.target,ready.message.target);
        assert.equal(dragRead.message.text,'Copper');
        emit(dragRead.socket,{type:'clear',session:dragRead.message.session});
        await waitClosed(dragRead,'Ending the pointer-selected read');
        await fresh.evaluate(() => getSelection().removeAllRanges());
        await waitClosed(ready,'Removing the pointer selection');
    } finally {
        await fresh.close();
    }
    for (const {message} of wire.frames.slice(from)) {
        if (message.type === 'read') {
            assert.ok(reads.has(message.requestId), 'A passage left Chrome without its authorized native request.');
            assert.ok(!rejectedIds.has(message.requestId), 'A stale native request read text.');
            assert.equal(message.source,'web');
            assert.equal(message.text,reads.get(message.requestId));
        } else if (message.type === 'presence') {
            assert.deepEqual(Object.keys(message).sort(), ['source','target','type']);
            assert.equal(message.source,'web');
            assert.match(message.target,/^[a-f0-9-]{36}$/i);
        } else {
            assert.equal(message.type,'toolbarRejected','Only toolbar metadata may be sent before a valid Read.');
            assert.deepEqual(Object.keys(message).sort(), ['requestId','target','type']);
            assert.ok(rejectedIds.has(message.requestId));
        }
    }
    console.log('web: changing range bounds, identical text on another node and replacement of the boundary node retired their native targets. A valid Read captured exactly eight selected characters. Tab switch and clear withdrew readiness; drafts, fields and idle hover stayed unavailable.');
    console.log('web: fresh tab made zero native connections or frames over 3.25 seconds, then a trusted mouse drag and native toolbar Read captured exactly “Copper”.');
};
