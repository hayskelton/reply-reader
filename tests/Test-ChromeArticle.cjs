// Synthetic publisher markup, served only through Playwright interception in the isolated Linux native-host test.
const assert = require('node:assert/strict');
const {randomUUID} = require('node:crypto');
const {once} = require('node:events');
const {setTimeout: delay} = require('node:timers/promises');
const {copyChromePackage} = require('./chrome-package.cjs');

const url = 'https://publisher.example.test/weekly-shipping-review';
const title = 'The weekly shipping review';
const subtitle = 'What changed across the three shipping routes this month.';
const opening = 'Several teams tested the shorter route before comparing results.';
const localReports = 'Albany Austin Bangor Boston Buffalo Canton Dallas Denver Dover Eugene Fresno Helena Jackson Laredo Lowell Mesa Miami Mobile Newark Odessa Omaha Peoria Reno Salina Tulsa Waco'
    .split(' ').map(city => city + ' confirmed.');
const sentences = [title, subtitle, opening, 'The report traces each delivery from the port to its destination.',
    'What the numbers show', 'Compare delivery counts before interpreting the chart or drawing conclusions.',
    'Route Count', 'North 24', 'South 31', 'The original analysis includes the individual delivery dates.',
    'Each regional office checked its records before submitting a final estimate.',
    'The figures explain why several shipments reached customers earlier than expected.', ...localReports];

function cards(className, markBodies = false) {
    const summary = '<p>A separate story describes recent changes to freight rail and sales forecasts for regional distributors.</p>';
    return ['New rail links','City market news','A guide to seaports'].map(t =>
        '<article class="'+className+'"><h2><a href="/x">'+t+'</a></h2>' +
        (markBodies ? '<div class="entry-content">'+summary+'</div>' : summary) + '</article>').join('');
}

function fixture(address) {
    const head = '<!doctype html><html><head><meta charset="utf-8"><style>body{margin:10px auto;max-width:640px;font:18px/1.45 Arial;color:#171717;background:white}' +
        'p,h1,h2,nav,aside{margin:0;padding:12px 4px}table{border-collapse:collapse}th,td{border:1px solid #888;padding:3px}' +
        '.regwall{position:fixed;bottom:0;left:0;right:0;background:white;height:22vh}' +
        '</style></head><body><header><nav>Home · Newsletters · Search · Sign in</nav></header>';
    if (address.pathname === '/loading') return head + '<main>Loading…</main></body></html>';
    if (address.pathname === '/feed') return head + '<main><h1>Latest articles</h1>' + cards('teaser',true) + '</main></body></html>';
    if (address.pathname === '/semantic') return head + '<main><section><header><h1>'+title+'</h1>' +
        '<div class="byline"><a rel="author">Staff writer</a> · <time>Wednesday</time></div></header>' +
        '<div itemprop="articleBody"><p>'+opening+'</p><p>'+sentences[3]+'</p><p>'+sentences[5]+'</p></div></section>' +
        '<section class="editors-picks"><h2>Other stories</h2>'+cards('teaser')+'</section></main></body></html>';
    let index = 0;
    const words = (line, linkWords = []) => line.split(' ').map(word => {
        const span = '<span data-token="' + index++ + '">' + word + '</span>';
        return linkWords.includes(word) ? '<a href="/report">' + span + '</a>' : span;
    }).join(' ');
    const gate = address.searchParams.has('signed-out');
    const intro = '<div class="post-intro"><h1 class="short-title">'+words(title)+'</h1><p class="subtitle">'+words(subtitle)+'</p>' +
        '<div id="post-meta-bar"><a rel="author">Staff writer</a> · 8 min read · Share</div></div>';
    const body = '<div class="post-body"><nav aria-label="Table of contents">Contents · Skip to results</nav>' +
        '<p id="opening">'+words(opening)+'</p><p>'+words(sentences[3])+'</p>' +
        '<div class="ea-block normal"><p>Sponsored offer from our partner.</p></div>' +
        '<h2>'+words(sentences[4])+'</h2><p>'+words(sentences[5])+'</p>' +
        '<table><thead><tr><th>'+words('Route')+'</th><th>'+words('Count')+'</th></tr></thead>' +
        '<tbody><tr><td>'+words('North')+'</td><td>'+words('24')+'</td></tr><tr><td>'+words('South')+'</td><td>'+words('31')+'</td></tr></tbody></table>' +
        '<p>'+words(sentences[9],['analysis'])+'</p><p hidden>Hidden mobile duplicate.</p>' +
        '<p>'+words(sentences[10])+'</p><p>'+words(sentences[11])+'</p>' +
        localReports.map(report => '<p>'+words(report)+'</p>').join('') +
        '<nav aria-label="References"><a href="/sources">Windows and Chrome test results</a></nav></div>';
    return head + '<div id="main-content"><div class="post">' + intro +
        (gate ? '<div style="height:100vh"></div>' : '') + body +
        (gate ? '<div class="post-body"><div class="ea-block normal"><p>Subscribe to our sponsor.</p></div></div>' : '') + '</div>' +
        '<section id="post-related-essays"><div class="post-list">'+cards('post-preview')+'</div></section></div>' +
        '<footer id="site-footer">Newsletter archive · Account settings</footer><textarea aria-label="Unsent draft"></textarea>' +
        (gate ? '<div class="regwall" role="dialog" aria-modal="true"><h2 id="ai-level-regwall-title">Sign in to continue</h2></div>' : '') + '</body></html>';
}

async function run({page,context,wire,emit,data,installedPath,extension,cdp,id}) {
    await page.goto(url);
    await page.bringToFront();
    assert.equal(await page.locator('#main-content > .post .post-body').count(),1);
    assert.equal(await page.locator('.post-body p').count(),34);
    assert.equal(await page.locator('#main-content > #post-related-essays > .post-list > article.post-preview').count(),3);
    const draft = page.getByRole('textbox',{name:'Unsent draft'});
    await draft.fill('Keep the editor draft here.');
    await draft.evaluate(el => { window.originalDraft = el; el.setSelectionRange(4,4); el.blur(); });
    await page.evaluate(() => { window.originalArticleNode = document.querySelector('#opening').firstChild; window.scrollTo(0,0); });
    let navigations = 0;
    page.on('framenavigated', f => { if (f === page.mainFrame()) navigations++; });
    const worker = () => context.serviceWorkers().find(w => w.url() === 'chrome-extension://' + id + '/background.js');
    const query = type => worker().evaluate(async type => {
        const [tab] = await chrome.tabs.query({active:true,lastFocusedWindow:true});
        return chrome.tabs.sendMessage(tab.id,{type});
    },type);
    const presence = (source, cut = 0, timeoutMs) => wire.next(cut, (m,s) =>
        m.type === 'presence' && m.source === source && !s.destroyed, source + ' native readiness',timeoutMs);
    async function read(ready, source) {
        const from = wire.frames.length, requestId = randomUUID();
        emit(ready.socket, {type:'toolbarRead',target:ready.message.target,requestId});
        const packet = await wire.next(from, m => m.type === 'read' && m.requestId === requestId, source + ' native Read');
        assert.equal(packet.message.source,source);
        assert.equal(packet.message.target,ready.message.target);
        assert.notEqual(packet.socket,ready.socket);
        return packet;
    }
    async function finish(packet) {
        emit(packet.socket,{type:'clear',session:packet.message.session});
        if (!packet.socket.destroyed) await once(packet.socket,'close',{signal:AbortSignal.timeout(5000)});
    }
    assert.equal(await page.evaluate(() => getSelection().toString()),'');
    const cut = wire.frames.length;
    let expectedVersion;
    if (process.env.RR_TEST_PREVIOUS_ARTICLE_DIR) {
        const before = await query('rr.bindings');
        assert.deepEqual(before,{ready:true, version:'1.7.1'});
        assert.equal((await query('rr.toolbarTarget')).ok,false);
        assert.match((await query('rr.capture')).reason,/Select the passage you want to read/);
        // Only the local installer stages new bytes. The page remains focused as the old worker's own alarm activates them.
        expectedVersion = (await copyChromePackage(extension,installedPath)).version;
        assert.notEqual(before.version,expectedVersion);
    }
    let ready;
    try { ready = await presence('article',cut,expectedVersion ? 90000 : 15000); }
    catch (error) {
        const capture = await query('rr.capture');
        throw Error('Unselected article did not advertise itself: ' + (capture?.reason || error.message));
    }
    if (expectedVersion) {
        const info = (await cdp.send('Extensions.getExtensions')).extensions.find(ext => ext.id === id);
        assert.equal(info?.version,expectedVersion);
        assert.equal(await worker().evaluate(() => chrome.runtime.getManifest().version),expectedVersion);
        assert.deepEqual(await query('rr.bindings'),{ready:true,version:expectedVersion});
        console.log('Already-open article with three related stories went from 1.7.1’s selection prompt to ' + expectedVersion + ' readiness without a manual reload.');
    }
    for (const {message} of wire.frames.slice(cut)) {
        assert.equal(message.type,'presence');
        assert.deepEqual(Object.keys(message).sort(),['source','target','type'],'Content must stay in the tab until Read.');
    }
    const full = await read(ready,'article');
    data.sameText(full.message.text,sentences.join(' '));
    assert.equal(full.message.offset,0);
    assert.equal(navigations,0);
    assert.ok(await page.evaluate(() => window.originalArticleNode === document.querySelector('#opening').firstChild));
    assert.deepEqual(await draft.evaluate(el => [el === window.originalDraft,el.value,el.selectionStart,el.selectionEnd]),
        [true,'Keep the editor draft here.',4,4]);
    await data.play('unselected Every-style article',page,full.message,cue => emit(full.socket,cue),sentences);
    await finish(full);
    const selectionCut = wire.frames.length;
    await page.locator('#opening').evaluate(p => {
        const range = new Range();
        range.selectNodeContents(p);
        getSelection().removeAllRanges();
        getSelection().addRange(range);
    });
    const selected = await read(await presence('web', selectionCut),'web');
    assert.equal(selected.message.text,opening);
    await finish(selected);

    const signedOut = wire.frames.length;
    await page.setViewportSize({width:1440,height:900});
    await page.goto(url + '?signed-out=1');
    assert.ok(await page.locator('#opening').evaluate(el => el.getBoundingClientRect().top > innerHeight));
    const preview = await read(await presence('article',signedOut),'article');
    data.sameText(preview.message.text,title + ' ' + subtitle);
    await finish(preview);

    await page.goto(new URL('/loading',url).href);
    await delay(1350); // Allow initial readiness checks to finish while only the loading placeholder exists.
    const semanticCut = wire.frames.length;
    await page.locator('main').evaluate((placeholder,html) => {
        const main = new DOMParser().parseFromString(html,'text/html').querySelector('main');
        placeholder.replaceChildren(...main.children);
    },fixture(new URL('/semantic',url)));
    // No reader command, focus change or selection after the article mounts. Its own listener must announce it.
    const semantic = await read(await presence('article',semanticCut),'article');
    data.sameText(semantic.message.text,[title,opening,sentences[3],sentences[5]].join(' '));
    await finish(semantic);

    await page.goto(new URL('/feed',url).href);
    await page.waitForLoadState('load');
    const feedCut = wire.frames.length;
    await delay(3250);
    assert.equal((await query('rr.toolbarTarget')).ok,false,'An index of stories must require a selection.');
    assert.equal((await query('rr.capture')).ok,false,'The extension action must also decline an ambiguous feed.');
    assert.ok(!wire.frames.slice(feedCut).some(f => ['read','presence'].includes(f.message.type)));
    console.log('Existing unselected Every-style article read its headline, deck, prose, inline link and table. Native capture honored an explicit selection, limited the signed-out page to its preview and declined a multi-story feed.');
}

module.exports = {url,fixture,run};
