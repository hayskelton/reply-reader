// Linux integration fixture for the production extension and real Chromium native messaging.
const assert = require('node:assert/strict');
const {randomUUID} = require('node:crypto');

const url = 'https://reader.example.test/markets/weekly-brief';
const sentences = [
    'Review the trade terms.', 'Check monthly import costs.', 'The quoted rate applies.', 'Compare each shipment date.',
    'The quoted rate applies.', 'Record planned port charges.', 'Verify the invoice currency.', 'Then compare delivery dates.',
    'Confirm the quoted volume.', 'Send the final estimate.'
];

function fixture() {
    let index = 0;
    const paragraphs = sentences.map(sentence => '<p>' + sentence.split(' ').map(word => {
        const i = index++;
        if (i === 0) return '<span id="web-start" data-token="0" data-word-start="8">Before. ' + word + '</span>';
        if (i === 39) return '<span id="web-end" data-token="39" data-word-end="' + word.length + '">' + word + ' After.</span>';
        return '<span data-token="' + i + '">' + word + '</span>';
    }).join(' ') + '</p>').join('');
    return '<!doctype html><meta charset="utf-8"><style>' +
        'body{font:16px/1.35 Arial;margin:6px;color:#131820;background:white}p{margin:0;padding:13px 0}' +
        'main{display:grid;grid-template-columns:1fr 1fr 1.6fr 1fr;gap:5px}main>*{min-width:0;overflow-wrap:break-word}' +
        'table{margin:16px 0;border-collapse:collapse}td,th{border:1px solid #ddd;padding:3px}</style>' +
        '<header><h1>Sample Project</h1><nav>Dashboard | Search | Saved reports</nav></header>' +
        '<main><section><h2>Regions</h2><p>Ancillary market navigation.</p></section>' +
        '<section><h2>Rates</h2><p id="alternate">Copper delivery schedules.</p></section>' +
        '<article><h2>Market analysis</h2><p>Unselected introductory paragraph.</p>' + paragraphs +
        '<p>Unselected concluding paragraph.</p></article>' +
        '<section><h2>Related reports</h2><p id="duplicate">Copper delivery schedules.</p></section></main>' +
        '<table><thead><tr><th>Market</th><th>Code</th><th>Volume</th><th>Unit cost</th></tr></thead><tbody>' +
        '<tr><td id="first-cell">US imports</td><td>C07</td><td>180 units</td><td id="last-cell">$14.80 per lot</td></tr></tbody></table>' +
        '<div id="editor" contenteditable="true">Private draft fixture.</div>' +
        '<textarea id="notes">Private notes fixture.</textarea><input type="password" id="password" value="synthetic-password">' +
        '<footer>Account settings | Terms and privacy</footer>';
}

async function select(page, first, start, last, end) {
    await page.evaluate(({first,start,last,end}) => {
        const range = new Range();
        range.setStart(document.getElementById(first).firstChild,start);
        range.setEnd(document.getElementById(last).firstChild,end);
        const selected = getSelection();
        selected.removeAllRanges();
        selected.addRange(range);
    }, {first,start,last,end});
}

async function run({page, context, wire, emit, reload, data}) {
    await page.goto(url);
    await page.bringToFront();
    await page.evaluate(() => {
        document.body.dataset.fixtureDocument = 'original';
        window.fixtureOriginalNode = document.getElementById('web-start').firstChild;
    });
    await select(page,'web-start',8,'web-end','estimate.'.length);
    let navigations = 0;
    page.on('framenavigated', frame => { if (frame === page.mainFrame()) navigations++; });
    // Version 1.2 has no passive selection listener on ordinary sites. Establish the excerpt before upgrading.
    await reload();
    const afterReload = wire.frames.length;
    await page.bringToFront();
    const ready = await wire.next(afterReload,(m,s) => m.type === 'presence' && m.source === 'web' && !s.destroyed,
        'existing ordinary page selection readiness after manager Reload');
    assert.equal(navigations,0);
    assert.equal(await page.evaluate(() => window.fixtureOriginalNode === document.getElementById('web-start').firstChild),true);
    assert.equal(await page.getByRole('button',{name:'Read from this paragraph'}).count(),0);
    for (const {message} of wire.frames) {
        assert.equal(message.type,'presence','A generic excerpt is private until the toolbar is pressed.');
        assert.deepEqual(Object.keys(message).sort(),['source','target','type']);
        assert.equal(message.source,'web');
        assert.match(message.target,/^[0-9a-f-]{36}$/i);
    }
    async function press(target) {
        const requestId = randomUUID(), from = wire.frames.length;
        emit(target.socket,{type:'toolbarRead',target:target.message.target,requestId});
        const read = await wire.next(from,m => m.type === 'read' && m.requestId === requestId,'ordinary page native toolbar read');
        assert.equal(read.message.source,'web');
        assert.equal(read.message.target,target.message.target);
        assert.equal(read.message.offset,0);
        assert.notEqual(read.socket,target.socket);
        return read;
    }
    const passage = await press(ready);
    data.sameText(passage.message.text,sentences.join(' '));
    await data.play('ordinary four-column webpage',page,passage.message,cue => emit(passage.socket,cue),sentences);
    emit(passage.socket,{type:'clear',session:passage.message.session});
    await page.waitForFunction(() => {
        const s = getSelection();
        if (s.rangeCount !== 1) return false;
        const r = s.getRangeAt(0);
        return !CSS.highlights.has('rr-spoken-word') && r.startContainer === document.getElementById('web-start').firstChild &&
            r.startOffset === 8 && r.endContainer === document.getElementById('web-end').firstChild && r.endOffset === 'estimate.'.length;
    },null,{timeout:3500});

    // Select through all four columns of a data row, beginning and ending inside its edge cells.
    const cut = wire.frames.length;
    await select(page,'first-cell',3,'last-cell',6);
    const worker = context.serviceWorkers().find(w => w.url().includes('/background.js'));
    const desired = await worker.evaluate(async () => {
        const [tab] = await chrome.tabs.query({active:true,lastFocusedWindow:true});
        return chrome.tabs.sendMessage(tab.id,{type:'rr.toolbarTarget'});
    });
    assert.equal(desired.source,'web');
    const rowTarget = await wire.next(cut,(m,s) => m.type === 'presence' && m.target === desired.target && !s.destroyed,
        'four-column selected table row');
    const row = await press(rowTarget);
    assert.equal(row.message.text,'imports\tC07\t180 units\t$14.80');
    emit(row.socket,{type:'clear',session:row.message.session});
    console.log('ordinary website: existing document survived the upgrade, toolbar read exactly the 40 selected words; ' +
        'selection endpoints were restored, and a four-column table excerpt preserved both partial edge cells.');
    await require('./Test-ChromeWebPrivacy.cjs')({page,context,wire,emit,url});
}

module.exports = {url,fixture,run};
