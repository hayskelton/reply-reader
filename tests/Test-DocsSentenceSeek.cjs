// Uses the real isolated content scripts, trusted Chromium mouse input and
// a synthetic editor caret. All document text and events stay in the fixture.
const assert = require('node:assert/strict');
const path = require('node:path');

exports.run = async (page,files) => {
    await page.addScriptTag({path:path.join(files,'paragraph-controls.js')});
    const point = await page.evaluate(async () => {
        const label=document.querySelector('[aria-label="First word is precise."]');
        const original=label.cloneNode(true), line='First sentence. Follow the second sentence.';
        const measure=document.createElement('canvas').getContext('2d');
        measure.font=label.getAttribute('data-font-css');
        label.setAttribute('aria-label',line);
        label.setAttribute('width',measure.measureText(line).width);
        const rect=label.getBoundingClientRect(), x=rect.left+measure.measureText('First sentence. Follow the sec').width;
        const y=(rect.top+rect.bottom)/2;
        const frame=document.createElement('iframe');
        frame.className='docs-texteventtarget-iframe';
        frame.style.cssText='position:fixed;right:0;bottom:0;width:48px;height:24px';
        document.querySelector('.kix-appview-editor').append(frame);
        frame.contentDocument.body.contentEditable='true';
        frame.contentDocument.body.textContent='Caret';
        const seek=[],clicks=[],runtime=chrome.runtime,send=runtime.sendMessage;
        runtime.sendMessage=async m=>{if(m.type==='rr.seek')seek.push(m.offset);return {ok:true};};
        const receive=event=>{
            clicks.push(event.defaultPrevented);
            frame.contentWindow.focus();
            frame.contentDocument.getSelection().collapse(frame.contentDocument.body.firstChild,2);
        };
        label.addEventListener('click',receive);
        const captured=await __replyReaderSelection.handle({type:'rr.capture'});
        if (!captured.ok) throw Error(captured.reason);
        const playback=state=>__replyReaderSelection.handle({type:'rr.playback',session:captured.session,state});
        await playback('reading');
        window.seekTest={label,frame,seek,clicks,playback,cleanup(){
            __replyReaderSelection.handle({type:'rr.clear',session:captured.session});
            label.replaceWith(original);frame.remove();runtime.sendMessage=send;
        }};
        return {x,y,expected:line.indexOf('Follow'),space:rect.left+measure.measureText('First sentence.').width+measure.measureText(' ').width/2};
    });
    try {
        await page.mouse.click(point.x,point.y);
        await page.waitForFunction(()=>seekTest.seek.length===1,undefined,{timeout:3000});
        assert.deepEqual(await page.evaluate(()=>({
            offsets:seekTest.seek, prevented:seekTest.clicks,
            focus:document.activeElement===seekTest.frame,
            caret:seekTest.frame.contentDocument.getSelection().anchorOffset
        })),{offsets:[point.expected],prevented:[false],focus:true,caret:2});
        async function unchanged(message) {
            await page.waitForTimeout(550);
            assert.equal(await page.evaluate(()=>seekTest.seek.length),1,message);
        }
        // Space, ordinary double-click editing, modified click, drag, a comment
        // over the same word and a paused read must not make a seek request.
        await page.mouse.click(point.space,point.y);
        await unchanged('Whitespace cannot seek a sentence.');
        await page.mouse.dblclick(point.x,point.y);
        await unchanged('Double-click must remain a word-selection gesture.');
        await page.keyboard.down('Control');await page.mouse.click(point.x,point.y);await page.keyboard.up('Control');
        await unchanged('Modified click cannot seek a sentence.');
        await page.mouse.move(point.x,point.y);await page.mouse.down();
        await page.mouse.move(point.x+15,point.y);await page.mouse.move(point.x,point.y);await page.mouse.up();
        await unchanged('Dragging from and back to a word cannot seek.');
        await page.evaluate(p=>{
            const comment=document.createElement('div');comment.className='docs-comment-thread';
            comment.style.cssText='position:fixed;z-index:15;width:30px;height:30px;top:'+(p.y-10)+'px;left:'+(p.x-10)+'px';
            seekTest.label.closest('.kix-canvas-tile-content').append(comment);
        },point);
        await page.mouse.click(point.x,point.y);
        await unchanged('A comment over a readable word cannot seek.');
        await page.evaluate(()=>document.querySelector('.docs-comment-thread').remove());
        await page.evaluate(()=>seekTest.playback('paused'));
        await page.mouse.click(point.x,point.y);
        await unchanged('Clicking an editor with playback paused cannot seek.');
        await page.evaluate(()=>{seekTest.playback('reading');seekTest.label.setAttribute('aria-label','Revised text.');});
        await page.mouse.click(point.x,point.y);
        await unchanged('A revised row cannot seek the old sentence.');
        console.log('PASS trusted Docs sentence click preserves editor focus, caret and click propagation; editing gestures and stale text stay untouched.');
    } finally { await page.evaluate(()=>{seekTest.cleanup();delete window.seekTest;}); }
};
