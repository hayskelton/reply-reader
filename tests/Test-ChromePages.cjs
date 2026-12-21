// Exercise the packaged scripts and service worker without a live site, native host or synthesis.
const assert = require('node:assert/strict');

module.exports = async function testPages({context,worker,readFromToolbar,waitMessage,waitTarget,sameText}) {
    const page = await context.newPage();
    const title = 'A field guide';
    const start = 'Choose a clear stretch of river before you begin the survey.';
    const end = 'Record the water level at the same time each day.';
    const prose = '<p>' + start + '</p><p>' + end + '</p>';
    const heading = '<h1>' + title + '</h1>';
    const expected = [title,start,end].join(' ');
    const button = page.getByRole('button',{name:'Read from this paragraph'});
    let html, index = 0;
    await page.route('**/*',route => route.fulfill({contentType:'text/html',body:html}));
    const send = message => worker.evaluate(async message => {
        const [tab] = await chrome.tabs.query({active:true,lastFocusedWindow:true});
        return chrome.tabs.sendMessage(tab.id,message);
    },message);
    async function open(body,scheme='https') {
        html = '<!doctype html><meta charset="utf-8"><style>body{margin:40px;font:15px/1.5 Arial}</style>' + body;
        await page.goto(scheme + '://guide.example.test/' + ++index);
        await page.bringToFront();
        await page.waitForFunction(() => document.readyState === 'complete');
        await worker.evaluate(() => { globalThis.fixtureBridge.messages.length = 0; });
        for (let i=0;;i++) {
            try { if ((await send({type:'rr.bindings'})).ready) return; }
            catch (error) { if (!String(error).includes('Receiving end does not exist')) throw error; }
            if (i >= 100) throw Error('Page reader did not bind');
            await new Promise(resolve => setTimeout(resolve,25));
        }
    }
    async function check(text) {
        const capture = await send({type:'rr.capture'});
        assert.ok(capture.ok, 'Fixture ' + index + ': ' + capture.reason);
        assert.equal(capture.source,'article');
        sameText(capture.text,text);
        assert.ok((await send({type:'rr.validate',session:capture.session})).ok);
        await send({type:'rr.clear',session:capture.session});
    }
    async function decline() {
        assert.equal((await send({type:'rr.toolbarTarget'})).ok,false,'Unexpected toolbar offer on fixture ' + index);
        assert.equal((await send({type:'rr.capture'})).ok,false,'Unexpected automatic read on fixture ' + index);
    }
    async function playFromHere(text,offsetWord) {
        await page.locator('#here').hover();
        await button.click({timeout:3500});
        const read = await waitMessage(worker,'read',1);
        sameText(read.text,text);
        assert.equal(read.offset,read.text.lastIndexOf(offsetWord));
        await worker.evaluate(cue => globalThis.fixtureBridge.emit(cue),{
            type:'cue',session:read.session,start:read.offset,end:read.offset + offsetWord.length,
            sentenceStart:read.offset,sentenceEnd:read.text.length
        });
        await page.waitForFunction(() => CSS.highlights.has('rr-spoken-word'));
        assert.ok(await page.evaluate(word => {
            const [range] = CSS.highlights.get('rr-spoken-word');
            return range.toString() === word && document.querySelector('#here').contains(range.startContainer);
        },offsetWord));
        await worker.evaluate(session => globalThis.fixtureBridge.emit({type:'clear',session}),read.session);
        await page.waitForFunction(() => !CSS.highlights.has('rr-spoken-word'));
    }
    try {
        await open('<header><h1>Site</h1></header><main>' + heading + '<nav>'+prose+'</nav>' +
            '<p>' + start.replace('clear','<a href="/">clear</a>') + '</p><aside>' + prose + '</aside>' +
            '<form>'+prose+'</form><table><tr><td><p>Do not read this cell</p></td></tr></table>' +
            '<section hidden>'+prose+'</section><div contenteditable>'+prose+'</div>' +
            '<p><span id="here">Record</span> the water level at the same time each day.</p></main><footer>'+prose+'</footer>');
        await check(expected);
        await waitTarget(worker,'article');
        assert.ok(await worker.evaluate(() => fixtureBridge.messages.every(m => m.type === 'presence' &&
            Object.keys(m).sort().join() === 'source,target,type')));
        await playFromHere(expected,'Record');
        await page.locator('#here').evaluate(el => getSelection().selectAllChildren(el));
        const selection = await readFromToolbar(worker,'web');
        assert.equal(selection.text,'Record');
        await worker.evaluate(session => globalThis.fixtureBridge.emit({type:'clear',session}),selection.session);

        await open('<div role="main">'+prose+'</div>','http');
        await check(start+' '+end);
        await open('<div id="content"><h2>'+title+'</h2><div>'+start+'</div><div>'+end+'</div></div>');
        await check(expected);
        await open(heading+prose);
        await check(expected);
        await open('<main>'+heading+'<ol><li>'+start+'</li><li>'+end+'</li></ol></main>');
        await check(expected);
        await open('<main>'+heading+'<h2><a href="#one">First</a></h2><p>'+start+'</p>' +
            '<h2><a href="#two">Second</a></h2><p>'+end+'</p><h2>External links</h2>'+prose+'</main>');
        await check([title,'First',start,'Second',end].join(' '));
        await open('<main>'+heading+prose+'<div class="footer-legal">'+prose+'</div>' +
            '<p class="rubric">Footnotes</p>'+prose+'</main>');
        await check(expected);
        // Documentation pages often replace code panels after the first paint.
        await open('<main>'+heading+prose+'<div class="code-example"><div>Sample output to ignore</div></div>' +
            '<pre><code>let sample = true;</code></pre></main>');
        await check(expected);
        const original = await send({type:'rr.toolbarTarget'});
        await page.locator('pre').evaluate(el => { el.hidden = true; });
        assert.ok(original.target);
        assert.equal((await send({type:'rr.toolbarTarget'})).target,original.target);
        for (const code of ['<pre><code id="sample">const x = 1;</code></pre>',
            '<pre class="language-javascript"><span id="sample">const x = 1;</span></pre>',
            '<pre><div><code id="sample">const x = 1;</code></div></pre>',
            '<div class="highlight"><pre><span id="sample">const x = 1;</span></pre></div>']) {
            // Both article discovery paths must skip syntax-highlighted code,
            // while an explicit selection in the sample remains available.
            for (const container of ['main','article']) {
                await open('<'+container+'>'+heading+prose+code+'</'+container+'>');
                const target = await send({type:'rr.toolbarTarget'});
                const read = await send({type:'rr.capture'});
                assert.ok(read.ok,read.reason);
                sameText(read.text,expected);
                await page.locator('#sample').evaluate(el => { el.textContent = 'const x = 2;'; });
                assert.equal((await send({type:'rr.toolbarTarget'})).target,target.target);
                assert.ok((await send({type:'rr.validate',session:read.session})).ok);
                await send({type:'rr.clear',session:read.session});
                await page.locator('#sample').evaluate(el => getSelection().selectAllChildren(el));
                const selected = await send({type:'rr.capture'});
                assert.ok(selected.ok,selected.reason);
                assert.equal(selected.text,'const x = 2;');
                await send({type:'rr.clear',session:selected.session});
            }
        }
        await open('<main>'+heading+prose+'<p>Choose <code>river-level</code> before submitting.</p></main>');
        await check(expected+' Choose river-level before submitting.');
        await open('<main><p>Seasonal shipping offer from our store.</p>'+heading+prose+'<p>Last updated: yesterday.</p></main>');
        await check(expected);
        await open('<div>Important announcement about the new release</div><div id="docContent">'+heading+prose+'</div>'+prose);
        await check(expected);
        await open('<main>Loading</main>');
        await decline();
        await page.locator('main').evaluate((el,body) => { el.innerHTML = body; },prose);
        const dynamic = await readFromToolbar(worker,'article');
        sameText(dynamic.text,start+' '+end);
        await page.locator('main').evaluate(el => { el.contentEditable = 'true'; });
        assert.equal((await send({type:'rr.validate',session:dynamic.session})).ok,false);

        const cards = '<a href="/first"><h2>River news</h2><p>'+start+'</p></a>' +
            '<a href="/next"><h2>Weather report</h2><p>'+end+'</p></a>';
        for (const body of ['<main>'+heading+prose+'</main><main>'+prose+'</main>',
            '<main>'+heading+'<p>Last updated: yesterday.</p><h2>Was this page helpful?</h2>'+prose+'</main>',
            '<main>'+prose+heading+'<ul class="card-set"><li>'+start+'</li><li>'+end+'</li></ul></main>',
            '<main><article>'+heading+cards+'</article></main>',
            '<main>'+heading+cards+'</main>',
            '<main>'+heading+prose+'<input type=password></main>',
            '<main>'+heading+prose+'<dialog open>Subscribe</dialog></main>',
            '<main contenteditable>'+heading+prose+'</main>',
            '<main>'+heading+'<div style="filter:blur(6px)">'+prose+'</div></main>',
            '<main>'+heading+'<section role="feed">'+prose+'</section></main>',
            '<main>'+heading+'<article>'+prose+'</article><article>'+prose+'</article></main>']) {
            await open(body);
            await decline();
        }
        const here = '<p><span id="here">Record</span> the water level at the same time each day.</p>';
        await open('<main><article>'+prose+'</article><article>'+here+prose+'</article></main>');
        await decline();
        await playFromHere(end,'Record');
        const plain = '<div><span id="here">Record</span> the water level at the same time each day.</div>';
        await open('<main><article>'+prose+'</article><article>'+plain+'</article></main>');
        await decline();
        await playFromHere(end,'Record');
        await open('<main><article>'+prose+'</article><article><form>'+plain+'</form></article></main>');
        await decline();
        await page.locator('#here').hover();
        await new Promise(resolve => setTimeout(resolve,300));
        assert.equal(await button.isVisible(),false,'Form prose must not offer paragraph Play.');
        await open('<main>'+heading+prose.repeat(700)+here+prose+'</main>');
        await decline();
        await playFromHere(end,'Record');
        console.log('Web pages: main landmarks, plain prose, lists, inline links, dynamic mounting, explicit selection, guarded refusal and paragraph highlights passed.');
    } finally { await page.close(); }
};
