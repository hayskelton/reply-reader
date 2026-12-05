// Synthetic Confluence Cloud reader scenarios. No Workspace credentials or live content are used.
const assert = require('node:assert/strict');

const url = 'https://reader-fixture.atlassian.net/wiki/spaces/RR/pages/314159/Synthetic-brief';
const sentences = [
    'Quarterly port operations review.', 'Compare the freight rates.', 'Check monthly import costs.', 'Keep both shipments separate.',
    'The quoted rate applies.', 'Record planned port charges.', 'Verify the invoice currency.', 'The quoted rate applies.',
    'Confirm the quoted volume.', 'Send the final estimate.'
];
const excerpt = sentences[1];

function fixture(address = url) {
    const addressUrl = new URL(address);
    const layout = addressUrl.searchParams.get('layout');
    let index = 0;
    const content = sentences.map(line => line.split(' ').map(word =>
        '<span data-token="' + index++ + '">' + word + '</span>').join(' '));
    const title = '<h1 id="title-text" data-testid="title-text">' + content[0] + '</h1>';
    const paragraphs = content.slice(1).map(text => '<p>' + text + '</p>').join('');
    const body = layout === 'unknown' ? '<article>' + paragraphs + '</article>' :
        addressUrl.pathname.endsWith('/viewpage.action') ? '<div id="content"><div id="main-content" class="wiki-content">' + paragraphs + '</div></div>' :
        '<article class="ak-renderer-document">' + (layout === 'title-in-body' ? title : '') + paragraphs + '</article>';
    return '<!doctype html><meta charset="utf-8"><style>body{margin:16px;background:white;color:#181724;font:20px/1.4 Arial}' +
        'p{margin:0;padding:16px 0}h1{font-size:25px}nav,aside,footer{font-size:13px}</style>' +
        '<header><nav>Home Your work Spaces</nav></header><aside aria-label="Page tree">Recent drafts and page links</aside>' +
        '<main id="ak-main-content">' + (layout === 'title-in-body' ? '' : title) +
        '<div data-testid="byline">Last edited by Example Author</div><div role="toolbar"><button>Edit page</button>Share document</div>' + body +
        '<section aria-label="Comments" data-testid="comments-section"><h2>Comments</h2>' +
        '<div data-testid="comment-content"><div class="ak-renderer-document">Discussion outside the written page.</div></div>' +
        '<div contenteditable="true" role="textbox">Unsent private comment.</div></section></main>' +
        (layout === 'collision' ? '<aside><div id="description-val">Jira macro metadata outside this page.</div></aside>' : '') +
        '<footer>Labels and page analytics</footer>';
}

async function selectTokens(page, first, last) {
    await page.evaluate(([first,last]) => {
        const range = new Range();
        range.setStart(document.querySelector('[data-token="' + first + '"]').firstChild,0);
        const end = document.querySelector('[data-token="' + last + '"]').firstChild;
        range.setEnd(end,end.length);
        const selection = getSelection();
        selection.removeAllRanges();
        selection.addRange(range);
    },[first,last]);
}

function receipt(capture) {
    return capture?.ok ? {ok:true,source:capture.source,mode:capture.mode,words:capture.text.trim().split(/\s+/).length} :
        {ok:false,reason:capture?.reason || 'no capture'};
}

async function run({page,worker,send,play,sameText,pollWorker,readFromToolbar}) {
    const emitNative = msg => worker.evaluate(msg => globalThis.fixtureBridge.emit(msg),msg);
    async function toolbarRead() {
        const {target,source} = await send({type:'rr.toolbarTarget'});
        assert.equal(source,'confluence');
        await pollWorker(worker, target => globalThis.fixtureBridge.current('confluence')?.target === target,target,'Confluence native target');
        return readFromToolbar(worker,'confluence');
    }
    async function clear() { await page.evaluate(() => getSelection().removeAllRanges()); }
    const automatic = await send({type:'rr.capture'});
    await selectTokens(page,4,7);
    const chosen = await send({type:'rr.capture'});
    console.log('Confluence published direct captures: ' + JSON.stringify({automatic:receipt(automatic),selected:receipt(chosen)}));
    assert.equal(automatic?.ok,true,'Published Confluence pages must read without selection.');
    assert.equal(automatic.source,'confluence'); assert.equal(automatic.mode,'page');
    sameText(automatic.text,sentences.join(' '));
    assert.equal(chosen?.ok,true); assert.equal(chosen.source,'confluence'); assert.equal(chosen.mode,'selection');
    sameText(chosen.text,excerpt);
    await clear();
    const all = await toolbarRead();
    sameText(all.text,sentences.join(' '));
    await play('Confluence published page',page,all,emitNative,sentences);
    await emitNative({type:'clear',session:all.session});
    await page.waitForFunction(() => !CSS.highlights.has('rr-spoken-word'));

    await selectTokens(page,4,39);
    const selected = await toolbarRead();
    sameText(selected.text,sentences.slice(1).join(' '));
    await play('Confluence selected body',page,selected,emitNative,sentences.slice(1),4);
    await emitNative({type:'clear',session:selected.session});
    await page.waitForFunction(() => !CSS.highlights.has('rr-spoken-word'));
    await clear();
    for (const next of [url + '?layout=title-in-body',url + '?layout=collision',
        new URL('/wiki/pages/viewpage.action?pageId=314159',url).href,
        new URL('/wiki/spaces/RR/live/314159/Weekly-brief',url).href,
        new URL('/wiki/spaces/RR/blog/314159/Weekly-post',url).href]) {
        await page.goto(next);
        const result = await send({type:'rr.capture'});
        assert.equal(result?.source,'confluence',next);
        assert.equal(result.mode,'page');
        sameText(result.text,sentences.join(' '));
    }
    await page.goto(url + '?layout=unknown');
    assert.equal((await send({type:'rr.capture'}))?.ok,false,'Unrecognized body markup must not read the application shell.');
    await selectTokens(page,4,7);
    const unfamiliar = await toolbarRead();
    sameText(unfamiliar.text,excerpt);
    await emitNative({type:'clear',session:unfamiliar.session});

    const pageList = new URL('/wiki/spaces/RR/pages/',url);
    await page.goto(pageList.href);
    assert.equal((await send({type:'rr.capture'}))?.ok,false,'A list of pages has no automatic passage.');
    await page.evaluate(next => history.pushState(null,'',next),url);
    const routed = await toolbarRead();
    sameText(routed.text,sentences.join(' '));
    await emitNative({type:'clear',session:routed.session});
    const id = page.locator('[data-token="4"]');
    await id.hover();
    await page.getByRole('button',{name:'Read from this paragraph'}).waitFor({state:'visible',timeout:4000});
    console.log('Confluence published: full page, explicit body, classic and modern routes, title de-duplication, comments exclusion, unfamiliar layout selection, and same-document navigation passed.');
}
module.exports = {url,fixture,sentences,excerpt,run};
