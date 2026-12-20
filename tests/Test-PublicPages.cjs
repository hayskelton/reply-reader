// Optional live regression. Public sites can change layout or block automated visits.
// Only use the isolated profile and silent native host supplied by public-browser.
const assert = require('node:assert/strict');
const {setTimeout: delay} = require('node:timers/promises');
const {withPublicBrowser, until} = require('./public-browser.cjs');
const targets = [
    ['react.dev/learn', 'main p', /React/],
    ['docs.python.org/3/tutorial/introduction.html', '[role=main] p', /Python/],
    ['www.w3.org/WAI/fundamentals/accessibility-intro/', 'main p', /accessibility/i],
    ['www.iana.org/help/example-domains', 'main p', /example/i],
    ['developer.mozilla.org/en-US/docs/Web/HTML/Reference/Elements/article', 'main p', /article/i],
    ['www.gutenberg.org/files/1342/1342-h/1342-h.htm', 'body > p', null],
    ['www.gov.uk/renew-driving-licence', 'main p', /licence/i]
];
const clean = s => s.replace(/\s+/gu,' ').trim();

async function exercise(context,worker,[site,selector,expected]) {
    const page = await context.newPage();
    page.setDefaultTimeout(7000);
    try {
        const response = await page.goto('https://' + site, {waitUntil:'load',timeout:45000});
        assert(response.ok(), 'HTTP ' + response.status());
        const paragraphs = page.locator(selector);
        await paragraphs.first().waitFor({state:'attached'});
        // Allow the page to hydrate before starting a read. Replacing the
        // captured nodes correctly invalidates an in-progress read.
        await page.evaluate(() => document.fonts.ready.then(() => true));
        await delay(1800);
        let body;
        if (expected) {
            const target = await until(() => worker.evaluate(() => publicProbe.target), 'page readiness');
            const id = await worker.evaluate(t => publicProbe.press(t),target);
            const first = await until(() => worker.evaluate(i => publicProbe.messages.find(m =>
                m.type === 'read' && m.requestId === i),id),'toolbar Read');
            assert.match(first.text, expected);
            await worker.evaluate(session => publicProbe.send({type:'clear',session}),first.session);
            body = clean(first.text);
        } else {
            assert(!await worker.evaluate(() => publicProbe.target), 'Oversized document must not be truncated');
        }
        // Pick prose in the rendered page independently of the extension's ranges.
        const blocks = await paragraphs.allInnerTexts();
        const index = blocks.findIndex(text => clean(text).length >= 90 && (!body || body.includes(clean(text))));
        assert(index >= 0, 'Missing an intact prose paragraph');
        const paragraph = paragraphs.nth(index);
        await paragraph.evaluate(el => el.scrollIntoView({block:'center'}));
        await delay(400);
        const point = await paragraph.evaluate(el => {
            const walker = document.createTreeWalker(el, NodeFilter.SHOW_TEXT);
            for (let node; (node = walker.nextNode()); ) {
                const match = /\p{L}{3,}/u.exec(node.data);
                if (!match || node.parentElement.closest('a,button')) continue;
                const r = new Range();
                r.setStart(node,match.index);
                r.setEnd(node,match.index+2);
                const rect = r.getBoundingClientRect();
                if (rect.width) return {x:rect.left+2,y:rect.top+rect.height/2};
            }
        });
        assert(point, 'No hoverable text');
        const cut = await worker.evaluate(() => publicProbe.messages.length);
        await page.mouse.move(point.x,point.y);
        await page.locator('button[data-reply-reader-play]').click();
        const read = await until(() => worker.evaluate(cut => publicProbe.messages.slice(cut).find(m =>
            m.type === 'read' && !m.requestId), cut),'paragraph Play');
        const text = clean(blocks[index]);
        assert(clean(read.text.slice(read.offset || 0)).startsWith(text), 'Wrong paragraph offset');
        if (!expected) assert.equal(clean(read.text),text, 'Single paragraph only');
        const words = Array.from(read.text.slice(read.offset || 0).matchAll(/\p{L}+/gu)).slice(0,10);
        assert.equal(words.length,10);
        let hits = 0;
        for (const [ordinal,word] of words.entries()) {
            const start = (read.offset || 0) + word.index;
            const before = performance.now();
            await worker.evaluate(m => publicProbe.send(m), {type:'cue',session:read.session,start,end:start+word[0].length});
            try {
                await page.waitForFunction(({selector,index,word,ordinal}) => {
                    const range = CSS.highlights.get('rr-spoken-word')?.values().next().value;
                    const rect = range?.getBoundingClientRect();
                    const block = document.querySelectorAll(selector)[index];
                    if (!block || range?.toString() !== word || !block.contains(range.startContainer)) return false;
                    const prefix = document.createRange();
                    prefix.selectNodeContents(block);
                    prefix.setEnd(range.startContainer, range.startOffset);
                    return (prefix.toString().match(/\p{L}+/gu) || []).length === ordinal &&
                        rect.width > 0 && rect.height > 0 && rect.bottom > 0 && rect.top < innerHeight &&
                        rect.right > 0 && rect.left < innerWidth;
                },{selector,index,word:word[0],ordinal},{timeout:200});
                if (performance.now()-before <= 200) hits++;
            } catch (error) { if (error.name !== 'TimeoutError') throw error; }
            await delay(Math.max(0,200-(performance.now()-before)));
        }
        await worker.evaluate(session => publicProbe.send({type:'clear',session}),read.session);
        console.log(site, hits + '/10 correct visible words within 200 ms');
        assert.equal(hits,10);
    } finally { await page.close(); }
}
withPublicBrowser(async (context,worker) => {
    for (const target of targets) {
        try { await exercise(context,worker,target); }
        catch (e) { console.error(target[0],e.message.slice(0,180)); process.exitCode = 1; }
    }
}).catch(e => { console.error(e.message); process.exitCode = 1; });
