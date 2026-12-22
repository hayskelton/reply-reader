// Called by Test-ChromeRead.cjs inside its real Chromium extension fixture.
const assert = require('node:assert/strict');

const intro = 'Verify the report for 12/4/2026 and send $1,245.60.';
const action = 'Review the full report before Friday.';
const spokenPause = 'Wait then continue now.';
const final = 'After the table, retain 2.75 units.';
const postscript = 'P.S. Please keep the December figures.';

function testBody(surface) {
    // The report is a presentation table containing both actual narrative and nested tabular data.
    const content = '<table><tr><td><table role="presentation"><tr><td>' +
        '<p id="intro">' + (surface === 'gmail' ? 'Hi Jordan, ' : '') + intro + '</p><p><a href="#report">Review the full report</a> before Friday.</p>' +
        '<table><thead><tr><th id="ledger-heading">Cost center</th><th>Allocation<button>Sort column</button></th></tr></thead>' +
        '<tfoot><tr><td>Net change</td><td>$425.00</td></tr></tfoot>' +
        '<tbody><tr><th scope="row" id="data-cell">Dispatch</th><td id="amount">$731.45<span hidden>Archived amount</span></td></tr>' +
        '<tr hidden><td>Hidden reserve</td><td>9000</td></tr><tr><td>Reserve</td><td id="loss">($1,210.50)</td></tr>' +
        '<tr><td>Rate</td><td id="percent">11.25%<button id="row-action">Edit allocation</button></td></tr>' +
        '<tr><td>Billing mailbox</td><td>accounts@example.test</td></tr><tr><td>Remit to</td><td>123 Main Street</td></tr>' +
        '<tr><td>Reference</td><td><a href="#april-detail">April detail</a></td></tr>' +
        '<tr><td>---</td><td>…</td></tr></tbody></table><div role="separator">Resize columns</div>' +
        '<p id="pauses">Wait…then… continue... now.</p><p id="punctuation">... … —</p>' +
        '<div role="table"><div role="row"><span role="columnheader" id="aria-heading">Project code</span><span role="columnheader">Count</span></div>' +
        '<div role="row" aria-hidden="true"><span role="cell">No longer current</span></div>' +
        '<div role="row"><span role="rowheader" id="aria-cell">Delta</span><span role="cell" id="aria-count">1,892' +
        '<span role="checkbox" aria-checked="false">Select entire row</span></span></div></div>' +
        '<table><tr><td>Zone</td><td>Units</td></tr><tr><td id="plain-cell">West</td><td>17</td></tr></table>' +
        '<p id="after">' + final + '</p></td></tr></table></td></tr></table>';
    if (surface === 'jira') return content;
    return content + '<div id="close">Best regards,</div><div>Jordan Reed</div><div>Operations Director</div>' +
        '<div id="contact">Phone: 479-555-0142</div><div>jordan.reed@example.test</div>' +
        '<p id="postscript">' + postscript + '</p><div>Sent from my iPhone</div>' +
        '<div class="gmail_signature" id="marked">Signature department</div>' +
        '<div class="gmail_quote">Earlier quoted reply.</div>';
}

// Place the real mouse over the letters. Centering a locator can miss short text in a full-width paragraph.
async function point(page, id, word, click = false) {
    const locator = page.locator('#' + id);
    await locator.scrollIntoViewIfNeeded();
    const position = await locator.evaluate((el, word) => {
        const node = el.firstChild;
        const offset = node.data.indexOf(word);
        if (offset < 0) throw new Error('Fixture word missing: ' + word);
        const range = new Range();
        range.setStart(node, offset);
        range.setEnd(node, offset + 1);
        const box = range.getBoundingClientRect();
        const bounds = el.getBoundingClientRect();
        const x = box.x + box.width / 2, y = box.y + box.height / 2;
        return {x,y, local:{x:x - bounds.left - el.clientLeft, y:y - bounds.top - el.clientTop}};
    }, word);
    if (click) await locator.click({position:position.local,timeout:3500});
    else await page.mouse.move(position.x,position.y);
}

module.exports = async function testNarration({surface, page, worker, send, sameText, selectNode, waitTarget, readFromToolbar, waitMessage, pollWorker}) {
    await page.reload();
    await page.bringToFront();
    const body = page.locator(surface === 'gmail' ? '[data-message-id="open"] .a3s' : '#description-val');
    async function replaceBody(html) {
        await body.evaluate((root, html) => {
            const updated = root.cloneNode(false);
            updated.innerHTML = html;
            root.replaceWith(updated);
        }, html);
    }
    const previous = await waitTarget(worker, surface);
    await page.locator(surface === 'gmail' ? '[role="main"]' : '[data-scroller]').evaluate(shell => {
        const outer = document.createElement('div');
        outer.setAttribute('role','grid');
        shell.replaceWith(outer);
        outer.append(shell);
    });
    await replaceBody(testBody(surface));
    await waitTarget(worker, surface, previous.target);
    await worker.evaluate(() => { globalThis.fixtureBridge.messages.length = 0; });
    const read = await readFromToolbar(worker, surface);
    const expected = [intro, action, spokenPause, final];
    if (surface === 'gmail') expected.push(postscript);
    sameText(read.text, expected.join(' '));
    const native = message => worker.evaluate(message => globalThis.fixtureBridge.emit(message), message);
    const session = read.session;
    const cues = [
        ['intro', intro, '12/4/2026'], ['intro', intro, '$1,245.60'], ['pauses', spokenPause, 'Wait'],
        ['pauses', spokenPause, 'then'], ['pauses', spokenPause, 'continue'], ['pauses', spokenPause, 'now'],
        ['after', final, '2.75']
    ];
    if (surface === 'gmail') cues.push(['postscript', postscript, 'December']);
    for (const [id, sentence, word] of cues) {
        const sentenceStart = read.text.indexOf(sentence);
        assert.ok(sentenceStart >= 0, 'Retained sentence begins at a known location in the narration.');
        const start = read.text.indexOf(word, sentenceStart);
        await native({type:'cue', session, start, end:start + word.length, sentenceStart, sentenceEnd:sentenceStart + sentence.length});
        await page.waitForFunction(({id,word}) => {
            const node = document.getElementById(id).firstChild;
            const first = node.data.indexOf(word);
            const range = [...(CSS.highlights.get('rr-spoken-word') || [])][0];
            return range?.startContainer === node && range.endContainer === node && range.startOffset === first &&
                range.endOffset === first + word.length && range.toString() === word;
        }, {id,word}, {timeout:3000});
    }
    await page.locator('#row-action').evaluate(button => button.addEventListener('click', () => button.dataset.clicked = 'yes'));
    await page.locator('#row-action').click();
    assert.equal(await page.locator('#row-action').getAttribute('data-clicked'),'yes');
    for (const [index, [id, word, sentence]] of [['pauses','then',spokenPause],['after','retain',final]].entries()) {
        await point(page,id,word,true);
        let seek;
        try { seek = await waitMessage(worker,'seek',index + 1); }
        catch (error) {
            const diagnostic = await worker.evaluate(async ({id,word,session}) => {
                const [tab] = await chrome.tabs.query({active:true,lastFocusedWindow:true});
                const [probe] = await chrome.scripting.executeScript({target:{tabId:tab.id},
                    func:(id,word,session) => {
                        const api = globalThis.__replyReaderSelection;
                        const el = document.getElementById(id), node = el.firstChild, index = node.data.indexOf(word);
                        const range = new Range();
                        range.setStart(node,index); range.setEnd(node,index + 1);
                        const box = range.getBoundingClientRect(), x = box.x + box.width / 2, y = box.y + box.height / 2;
                        const actual = document.elementFromPoint(x,y), caret = document.caretRangeFromPoint(x,y);
                        return {reading:api.isReading(),sameSession:api.sessionId() === session,logical:api.seekOffset(node,index),
                            target:actual?.id || actual?.localName,correctCaret:caret?.startContainer === node,caretAt:caret?.startOffset,
                            sourceOffset:index,collapsed:getSelection().isCollapsed,selectionLength:getSelection().toString().length,x,y};
                    },args:[id,word,session]});
                return {probe:probe.result, frames:globalThis.fixtureBridge.messages.filter(m => m.type !== 'presence').map(m => m.type)};
            },{id,word,session});
            throw Error(surface + ' click on ' + id + '/' + word + ' did not reach the reader: ' + JSON.stringify(diagnostic), {cause:error});
        }
        assert.equal(seek.session,session);
        assert.equal(seek.offset,read.text.indexOf(sentence), 'Click must seek to its own sentence.');
    }
    await native({type:'clear',session});
    await page.waitForFunction(() => !CSS.highlights.has('rr-spoken-word'));

    const player = page.getByRole('button',{name:'Read from this paragraph'});
    const omissions = [['punctuation','...'],['row-action','Edit'],['loss','($1,210.50)'],['aria-count','1,892'],['plain-cell','West']];
    if (surface === 'gmail') omissions.push(['contact','Phone'],['close','Best'],['marked','Signature']);
    for (const [id,word] of omissions) {
        await point(page,'after','After');
        await player.waitFor({state:'visible',timeout:3000});
        await point(page,id,word);
        await player.waitFor({state:'hidden',timeout:3000});
    }
    await point(page,'after','After');
    await player.click({timeout:3000});
    const hover = await waitMessage(worker,'read',2);
    sameText(hover.text,read.text);
    assert.equal(hover.offset,read.text.indexOf(final),'Hover starts on the paragraph following the tables.');
    await native({type:'clear',session:hover.session});

    await page.evaluate(() => {
        const range = new Range();
        range.setStart(document.querySelector('#intro').firstChild,0);
        range.setEnd(document.querySelector('#pauses').firstChild,0);
        const selection = getSelection();
        selection.removeAllRanges();
        selection.addRange(range);
    });
    sameText((await send({type:'rr.capture'})).text, (surface === 'gmail' ? 'Hi Jordan, ' : '') + [intro,action].join(' '));
    for (const id of ['data-cell','aria-count','plain-cell']) {
        await selectNode(page,'#' + id);
        assert.equal((await send({type:'rr.capture'}))?.ok,false,'A selected cell must stay silent.');
    }
    await page.evaluate(() => {
        const range = new Range();
        range.setStart(document.querySelector('#aria-cell').firstChild,2);
        range.setEnd(document.querySelector('#aria-count').firstChild,3);
        const selection = getSelection();
        selection.removeAllRanges();
        selection.addRange(range);
    });
    assert.equal((await send({type:'rr.capture'}))?.ok,false,'Partial cell selections must stay silent.');
    if (surface === 'gmail') {
        for (const [id,exact] of [['contact','Phone: 479-555-0142'],['marked','Signature department']]) {
            await selectNode(page,'#' + id);
            sameText((await send({type:'rr.capture'})).text,exact);
        }
        await page.evaluate(() => getSelection().removeAllRanges());
        // Shared document links in an email are often displayed as raw URLs.
        // Keep the names and surrounding prose, including repeated names, while
        // mapping later spoken words back across every omitted URL.
        const firstUrl = 'https://example.test/first?key=1';
        const secondUrl = 'https://example.test/second?key=2';
        const bareUrl = 'https://example.test/third';
        await replaceBody('<p>Here are the documents.</p>' +
            '<div id="first-name">Alex Reed - <a id="first-url" href="' + firstUrl + '">' + firstUrl + '</a></div>' +
            '<div id="second-name">Alex Reed - <a href="' + secondUrl + '">' + secondUrl + '</a></div>' +
            '<div>Jordan Smith - <span id="bare-url">' + bareUrl + '</span></div>' +
            '<p id="inline-url">Review https://example.test/fourth before Friday.</p>' +
            '<p><a href="#report" id="descriptive-link">Open the report</a> for details.</p>' +
            '<p id="after-links">Confirm receipt tomorrow.</p>');
        const links = await send({type:'rr.capture'});
        assert.ok(links.ok);
        sameText(links.text, 'Here are the documents. Alex Reed Alex Reed Jordan Smith Review before Friday. Open the report for details. Confirm receipt tomorrow.');
        const linkCues = [
            ['first-name','Alex',links.text.indexOf('Alex Reed')],
            ['second-name','Alex',links.text.lastIndexOf('Alex Reed')],
            ['inline-url','before',links.text.indexOf('before Friday')],
            ['descriptive-link','Open',links.text.indexOf('Open the report')],
            ['after-links','Confirm',links.text.indexOf('Confirm receipt')]
        ];
        for (const [id,word,start] of linkCues) {
            const cue = await send({type:'rr.cue',session:links.session,start,end:start + word.length,
                sentenceStart:start,sentenceEnd:start + word.length});
            assert.ok(cue.ok,'Retained word should have a valid highlight: ' + id);
            await page.waitForFunction(({id,word}) => {
                const node = document.getElementById(id).firstChild;
                const offset = node.data.indexOf(word);
                const range = [...(CSS.highlights.get('rr-spoken-word') || [])][0];
                return range?.startContainer === node && range.endContainer === node &&
                    range.startOffset === offset && range.endOffset === offset + word.length && range.toString() === word;
            },{id,word},{timeout:3000});
        }
        await send({type:'rr.clear',session:links.session});
        for (const [id,url] of [['first-url',firstUrl],['bare-url',bareUrl]]) {
            await selectNode(page,'#' + id);
            const explicit = await send({type:'rr.capture'});
            assert.ok(explicit.ok,'An explicit URL selection remains readable.');
            sameText(explicit.text,url);
            await send({type:'rr.clear',session:explicit.session});
        }
        await page.evaluate(() => getSelection().removeAllRanges());
        const header = '<div><b>From:</b> Morgan &lt;m@example.test&gt;<br>Sent: Tuesday<br>Date: December 1<br>' +
            'To: Jordan<br>Cc: Finance<br>Bcc: Admin<br>Reply-To: assistant@example.test<br>Subject: Budget</div>';
        for (const greeting of ['Jordan,','Hi Jordan,','Good morning, Jordan!','Dear team,','Hello everyone,']) {
            for (const gap of ['<br>',' ']) {
                await replaceBody(header + '<p>' + greeting + gap + 'Please check the balance.</p>' +
                    '<p>From: A previous sender<br>To: Another person<br>Subject: History</p><p>Obsolete figures.</p>');
                sameText((await send({type:'rr.capture'})).text,'Please check the balance.');
            }
        }
        for (const [html, expected] of [
            ['<div>To: Someone</div><div>Hi team!</div><div>Keep this sentence.</div>', 'Keep this sentence.'],
            ['<p>Date: Friday</p><p>Time: noon</p>', 'Date: Friday Time: noon'],
            ['<p>Security: Please bring your ID.</p>', 'Security: Please bring your ID.'],
            ['<p>Review <a href="#detail">the budget</a> today.</p><p><a href="#booking">Reserve your seat</a></p>' +
                '<div><a href="#visit">https://example.test/?tracking=123</a></div><div>Facebook | Instagram</div>' +
                '<p>Legal Disclaimer: Private information.</p><p>Further fine print.</p>',
                'Review the budget today. Reserve your seat'],
            ['<p>Please sign.</p><p>Regards,</p><p>Alex</p><p>https://example.test</p>' +
                '<p>This email is confidential.</p><p>Notify the sender.</p>', 'Please sign.'],
            ['<p>Good morning, Jordan!</p><p>Please verify Friday.</p><div>Thanks!</div>' +
                '<div>Alex Reed, CPA</div><div>Example Group | example.test</div><div>t 555-010-5555</div>' +
                '<p>†This is a disclosure.</p><p>*Services provided by Example.</p><p>Additional fine print.</p>',
                'Please verify Friday.'],
            ['<p>Keep the meeting.</p><p>Thanks!</p><div>Alex Reed</div><div>, CPA</div><div>Team Lead</div>' +
                '<div>Example Group</div><div>example.test</div><div>t 555-010-5555</div><p>†Disclosure</p>', 'Keep the meeting.'],
            ['<p>Jordan, you have the latest report.</p><p>Thank you for checking this.</p><div>Alex Reed</div>',
                'you have the latest report. Thank you for checking this.'],
            ['<div>Dear team,</div><div>Please call today.</div><div>Best,</div><div class="gmail_signature">Alex</div>',
                'Please call today.'],
            ['<p>Hello! Please send 5 m<sup>2</sup>.<sup role="doc-noteref">1</sup></p>' +
                '<div role="doc-footnote">1. Hidden note.</div><footer>Company details</footer>', 'Please send 5 m2.'],
            ['<p>Hi Alex, check the total.</p><p>Best, Alex</p><p>Footnotes:</p><div>1. Details.</div>', 'check the total.'],
            ['<p>Thanks!</p>', 'Thanks!'],
            ['<div>Good morning meetings are rare.</div><div>* Keep this request.</div><div>Thanks for helping.</div>',
                'Good morning meetings are rare. * Keep this request. Thanks for helping.'],
            ['<div>Send the check to:</div><div>123 Main Street</div><div>Dallas, TX 75201</div>',
                'Send the check to: 123 Main Street Dallas, TX 75201'],
            ['<div>First update.</div><div>--</div><div>Please call me tomorrow.</div>',
                'First update. Please call me tomorrow.'],
            ['<p>Please call the office at 479-555-0150 to confirm delivery.</p>' +
                '<div>Jordan Reed</div><div>Operations Director</div><div>jordan.reed@example.test</div><div>Office: 479-555-0142</div>',
                'Please call the office at 479-555-0150 to confirm delivery.'],
            ['<table role="presentation"><tr><td><p>Registration opens Monday.</p>' +
                '<p>Members can update their preferences during registration.</p><p><a href="#register">Reserve your seat</a></p>' +
                '<p><a href="#unsubscribe">Unsubscribe</a> | <a href="#prefs">Manage preferences</a></p>' +
                '<p>Copyright © 2026 Example Foundation. All rights reserved.</p></td></tr></table>',
                'Registration opens Monday. Members can update their preferences during registration. Reserve your seat'],
            ['<p>Please review the updated schedule.</p><div>Confidentiality Notice: This email and its attachments are intended only for the named recipient.</div>',
                'Please review the updated schedule.'],
            ['<p>Please review the updated schedule.</p><div>On Tue, Dec 1, 2026 at 9:00 AM Jordan Reed &lt;jordan@example.test&gt; wrote:</div>' +
                '<div>Superseded instructions from the previous message.</div>', 'Please review the updated schedule.']
        ]) {
            await replaceBody(html);
            sameText((await send({type:'rr.capture'})).text, expected);
        }
    }
    await page.evaluate(() => getSelection().removeAllRanges());
    const standaloneData = surface === 'gmail' ?
        '<table><tr><th>Quantity</th><th>Amount</th></tr><tr><td>48</td><td>12.45</td></tr>' +
            '<tr><td>Operations Director</td><td>contact@example.test</td></tr></table>' :
        '<div role="grid"><div role="row"><span role="columnheader">Quantity</span><span role="columnheader">Amount</span></div>' +
            '<div role="row"><span role="gridcell">48</span><span role="gridcell">12.45</span></div>' +
            '<div role="row"><span role="gridcell">Operations Director</span><span role="gridcell">contact@example.test</span></div></div>';
    await replaceBody(standaloneData +
        '<p>... …</p>' + (surface === 'gmail' ? '<div class="gmail_signature">Sender signature</div>' : ''));
    assert.equal((await send({type:'rr.capture'}))?.ok,false,'Table-only content must stay silent.');
    if (surface === 'jira') {
        await replaceBody('<table><thead><tr><th><span role="heading">Description</span></th></tr></thead><tbody><tr><td>None</td></tr></tbody></table>');
        assert.equal((await send({type:'rr.capture'}))?.ok,false);
        await replaceBody('<div role="table"><div role="row"><span role="cell">None</span></div></div>');
        assert.equal((await send({type:'rr.capture'}))?.ok,false);
        await replaceBody('<p>Add a description...</p>');
        assert.equal((await send({type:'rr.capture'}))?.ok,false);
    }
    await replaceBody('<p>... …</p><button>More options</button>');
    assert.equal((await send({type:'rr.capture'}))?.ok,false,'An entirely omitted passage cannot start a read.');
    console.log(surface + ': table data, selections and controls stayed silent. ' + cues.length +
        ' exact prose ranges, paragraph hover and sentence seeks passed.');
};
