// Synthetic Confluence edit-v2 DOM. All text and draft identifiers are test data.
const assert = require('node:assert/strict');

const url = 'https://wiki-fixture.atlassian.net/wiki/spaces/RR/pages/edit-v2/314159?draftShareId=synthetic-fixture';
const sentences = [
    'Review the current draft.', 'Compare the freight rates.', 'Record the shipment dates.', 'Check each payment term.',
    'Update the delivery window.', 'Compare the freight rates.', 'Confirm the service charges.', 'Discuss the final changes.',
    'Inspect the revised schedule.', 'Share the finished draft.'
];
const excerpt = sentences[1];

function fixture() {
    let index = 0;
    const paragraphs = sentences.map((sentence, line) => {
        const words = sentence.split(' ').map(word => '<span data-token="' + index++ + '">' + word + '</span>').join(' ');
        if (line === 3) return '<h2>' + words + '</h2>';
        if (line === 6) return '<ul><li>' + words + '</li></ul>';
        return '<p>' + words + '</p>';
    });
    paragraphs.splice(5,0,'<div contenteditable="false" role="toolbar"><button>Configure embedded macro</button></div>' +
        '<div contenteditable="false"><iframe id="macro-frame" title="Embedded macro" srcdoc="<input>"></iframe></div>');
    return '<!doctype html><meta charset="utf-8"><style>body{margin:14px;color:#132338;background:white;font:18px/1.45 Arial}' +
        'main{max-width:48em}.ProseMirror p,.ProseMirror h2,.ProseMirror li{padding:15px 0;margin:0;font:inherit}' +
        'textarea,input{display:block}.ProseMirror{outline:none}</style>' +
        '<nav>Search all spaces | Recently visited pages</nav><main><p id="before-editor">Draft workspace metadata.</p>' +
        '<div class="wiki-content" data-testid="editor-wrapper"><div data-testid="editor-title-container">' +
        '<textarea id="draft-title">Synthetic draft title outside the document</textarea></div>' +
        '<div role="toolbar" data-testid="editor-primary-toolbar"><button>Publish draft</button><button>Insert link</button></div>' +
        '<div data-testid="ak-editor-fp-content-area"><div data-testid="editor-content-container" role="region">' +
        '<div class="ak-editor-content-area"><div id="draft" contenteditable="true" role="textbox" class="ProseMirror">' +
        paragraphs.join('') + '</div></div></div></div></div><p id="after-editor">Last saved two minutes ago.</p>' +
        '<aside><div class="ProseMirror" role="textbox" contenteditable="true" id="comment">Unsent private review comment.</div>' +
        '<input id="private-field" type="password" value="synthetic-private-field"></aside></main>';
}

async function setSelection(page, first, last = null) {
    return page.evaluate(({first,last}) => {
        const editor = document.querySelector('#draft');
        const token = index => editor.querySelector('[data-token="' + index + '"]').firstChild;
        editor.focus({preventScroll:true});
        const selection = getSelection();
        if (last === null) selection.setBaseAndExtent(token(first),1,token(first),1);
        else selection.setBaseAndExtent(token(last),token(last).length,token(first),0);
    },{first,last});
}

async function selectionState(page) {
    return page.evaluate(() => {
        const selection = getSelection();
        const identity = node => node?.parentElement?.closest('[data-token]')?.dataset.token;
        return {anchor:identity(selection.anchorNode),focus:identity(selection.focusNode),
            anchorOffset:selection.anchorOffset,focusOffset:selection.focusOffset,
            text:selection.toString(),activeEditor:document.activeElement?.id === 'draft'};
    });
}

function receipt(reply) {
    return reply?.ok ? {ok:true,source:reply.source,mode:reply.mode,characters:reply.text?.length} :
        {ok:false,reason:reply?.reason || 'no response'};
}

async function run({page,worker,send,play,sameText,pollWorker,readFromToolbar,verifyPaint}) {
    await page.bringToFront();
    const editor = page.locator('#draft');
    await editor.evaluate(el => {
        window.draftCheck = {html:el.innerHTML,nodes:[...el.querySelectorAll('[data-token]')].map(s => s.firstChild),
            inputCount:0,clicks:0};
        for (const type of ['beforeinput','input']) el.addEventListener(type,()=>window.draftCheck.inputCount++);
        el.addEventListener('click',()=>window.draftCheck.clicks++);
    });
    await setSelection(page,2);
    const automatic = await send({type:'rr.capture'});
    await setSelection(page,4,7);
    const selected = await send({type:'rr.capture'});
    console.log('Confluence edit-v2 capture receipts ' + JSON.stringify({automatic:receipt(automatic),selected:receipt(selected)}));
    assert.ok(automatic?.ok,'A canonical draft with a collapsed editor caret must expose its document body.');
    assert.equal(automatic.source,'confluence');
    assert.equal(automatic.mode,'page');
    sameText(automatic.text,sentences.join(' '));
    assert.ok(selected?.ok,'A deliberate selection in the recognized editor must be readable.');
    assert.equal(selected.source,'confluence');
    assert.equal(selected.mode,'selection');
    sameText(selected.text,excerpt);

    async function readTarget() {
        const state = await send({type:'rr.toolbarTarget'});
        assert.ok(state?.ok && state.target,'The recognized draft must advertise the current excerpt or document.');
        await pollWorker(worker, target => globalThis.fixtureBridge.current('confluence')?.target === target,state.target,'active Confluence draft');
        return readFromToolbar(worker,'confluence');
    }
    const emit = msg => worker.evaluate(m=>globalThis.fixtureBridge.emit(m),msg);
    async function clear(session) {
        await emit({type:'clear',session});
        await page.waitForFunction(()=>!CSS.highlights.has('rr-spoken-word'));
    }

    await setSelection(page,2);
    const caret = await selectionState(page);
    const full = await readTarget();
    sameText(full.text,sentences.join(' '));
    await play('Confluence edit-v2 automatic body',page,full,emit,sentences);
    assert.deepEqual(await selectionState(page),caret,'Automatic follow-along must preserve the editing caret and focus.');
    await clear(full.session);
    assert.deepEqual(await selectionState(page),caret);

    // Reversed selection tests native anchor/focus direction and disambiguates the repeated sentence.
    await setSelection(page,4,7);
    const before = await selectionState(page);
    const selectionPaint = () => page.locator('[data-token="6"]').evaluate(el=>({
        marked:document.documentElement.hasAttribute('data-reply-reader-draft-selection'),
        background:getComputedStyle(el,'::selection').backgroundColor,color:getComputedStyle(el,'::selection').color
    }));
    const normalSelectionPaint = await selectionPaint();
    assert.equal(normalSelectionPaint.marked,false);
    const part = await readTarget();
    sameText(part.text,excerpt);
    const word = 'freight', start = part.text.indexOf(word);
    await emit({type:'cue',session:part.session,start,end:start + word.length,sentenceStart:0,sentenceEnd:part.text.length});
    await page.waitForFunction(() => {
        const mark = [...(CSS.highlights.get('rr-spoken-word') || [])][0];
        return mark?.startContainer === document.querySelector('[data-token="6"]').firstChild && mark.toString() === 'freight';
    });
    assert.equal((await selectionPaint()).marked,true,'The selection paint override is scoped to this draft cue.');
    await verifyPaint(page,6,'rr-spoken-word');
    await verifyPaint(page,5,'rr-spoken-sentence');
    assert.deepEqual(await selectionState(page),before,'A selected draft excerpt must stay selected during the cue.');
    await clear(part.session);
    assert.deepEqual(await selectionState(page),before,'Stopping must preserve the original backward selection.');
    assert.deepEqual(await selectionPaint(),normalSelectionPaint,'Clearing the cue must restore ordinary selection styling.');

    await setSelection(page,2);
    const listening = await readTarget();
    const first = listening.text.indexOf('Review');
    await emit({type:'cue',session:listening.session,start:first,end:first + 6,sentenceStart:0,sentenceEnd:sentences[0].length});
    await page.waitForFunction(()=>CSS.highlights.has('rr-spoken-word'));
    const countSeeks = () => worker.evaluate(()=>globalThis.fixtureBridge.messages.filter(m=>m.type === 'seek').length);
    const seeks = await countSeeks();
    await page.locator('[data-token="15"]').click();
    const clicked = await selectionState(page);
    assert.equal(clicked.activeEditor,true);
    assert.equal(clicked.focus,'15','A normal editing click places the caret in its target word.');
    assert.equal(clicked.text,'');
    await clear(listening.session);
    assert.deepEqual(await selectionState(page),clicked,'Clearing a cue cannot move a user-placed caret.');
    assert.equal(await countSeeks(),seeks,'An editor click cannot seek the speech session.');
    assert.deepEqual(await editor.evaluate(el => ({
        html:el.innerHTML === window.draftCheck.html, input:window.draftCheck.inputCount, clicks:window.draftCheck.clicks,
        nodes:window.draftCheck.nodes.every((node,i)=>el.querySelector('[data-token="'+i+'"]').firstChild===node)
    })),{html:true,input:0,clicks:1,nodes:true},'Reading must leave the document and its editing events intact.');

    await page.evaluate(()=>{
        document.activeElement.blur();
        const before = document.querySelector('#before-editor').firstChild;
        const after = document.querySelector('#after-editor').firstChild;
        getSelection().setBaseAndExtent(before,0,after,after.length);
    });
    assert.equal((await send({type:'rr.capture'}))?.ok,false,'A range crossing into and out of the draft cannot read its contents.');
    assert.equal((await send({type:'rr.toolbarTarget'}))?.ok,false,'The floating toolbar cannot target a cross-editor selection.');
    await page.locator('#comment').evaluate(el => {
        el.focus(); const selection = getSelection(); selection.selectAllChildren(el);
    });
    assert.equal((await send({type:'rr.capture'}))?.ok,false,'A selected comment draft must stay private.');
    for (const selector of ['#draft-title','#private-field']) {
        await page.locator(selector).evaluate(el=>{ el.focus(); el.select(); });
        assert.equal((await send({type:'rr.capture'}))?.ok,false,'Capture must decline the focused field ' + selector);
    }
    await page.frameLocator('#macro-frame').locator('input').focus();
    assert.equal(await page.evaluate(()=>document.activeElement.id),'macro-frame');
    assert.equal((await send({type:'rr.toolbarTarget'}))?.ok,false,'An embedded field cannot advertise the surrounding draft.');
    assert.equal((await send({type:'rr.capture'}))?.ok,false,'Reading in an embedded field cannot capture the surrounding draft.');
    await page.evaluate(()=>{ document.activeElement.blur(); getSelection().removeAllRanges(); document.getElementById('draft').remove(); });
    assert.equal((await send({type:'rr.capture'}))?.ok,false,'Editor chrome alone cannot become the draft body.');
    assert.equal((await send({type:'rr.toolbarTarget'}))?.ok,false,'A draft without the recognized editor body is unavailable.');
    console.log('Confluence edit-v2: preserved editor caret, backward excerpt, user click and document nodes; title, comment, private field and missing-body guards passed.');
}

module.exports = {url,fixture,sentences,excerpt,run,setSelection,selectionState};
