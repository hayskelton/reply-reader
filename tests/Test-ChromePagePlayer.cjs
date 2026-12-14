// Trusted browser gestures on synthetic content. Native speech is replaced by
// the same framed-message fixture as the other Chrome document tests.
const assert = require('node:assert/strict');

const genericUrl = 'https://reader-fixture.atlassian.net/example/selection-player';
const chosen = 'Selected violet words.';
const genericHtml = '<!doctype html><meta charset="utf-8"><style>body{margin:25px;font:24px/1.6 Arial;background:white;color:#161622}' +
    'main{width:270px;padding-bottom:150vh}</style><main><p>Unselected navigation text.</p>' +
    '<p id="line"><span>Selected </span><span id="word">violet</span><span> words.</span></p><p>Unselected related story.</p></main>';

async function assertWordShape(page) {
    const rect = await page.locator('#word').evaluate(el => {
        const r = new Range(); r.selectNodeContents(el);
        const b = r.getBoundingClientRect();
        const line = el.closest('p').getBoundingClientRect();
        return {x:Math.floor(line.x)-3,y:Math.floor(b.y)-4,w:Math.ceil(line.width)+6,h:Math.ceil(b.height)+8,
            wordLeft:b.x-line.x+3,wordRight:b.right-line.x+3};
    });
    const png = await page.screenshot({caret:'initial',scale:'css'});
    const shape = await page.evaluate(async ({png,rect}) => {
        const img = new Image(); img.src = 'data:image/png;base64,' + png; await img.decode();
        const canvas = document.createElement('canvas'); canvas.width = rect.w; canvas.height = rect.h;
        const ctx = canvas.getContext('2d',{willReadFrequently:true});
        ctx.drawImage(img,-rect.x,-rect.y);
        const data = ctx.getImageData(0,0,rect.w,rect.h).data;
        const isWord = (x,y) => {
            const at = 4*(y*rect.w+x);
            return Math.abs(data[at]-170)<=2 && Math.abs(data[at+1]-173)<=2 && Math.abs(data[at+2]-250)<=2;
        };
        const points = [];
        let lavender = 0, ink = 0;
        for (let y=0;y<rect.h;y++) for (let x=0;x<rect.w;x++) {
            const at = 4*(y*rect.w+x);
            if (isWord(x,y)) points.push([x,y]);
            if (data[at]===224 && data[at+1]===223 && data[at+2]===254) lavender++;
            if (x>=rect.wordLeft && x<rect.wordRight && Math.max(data[at],data[at+1],data[at+2])<90) ink++;
        }
        if (!points.length) return {pixels:0};
        const xs = points.map(p=>p[0]), ys = points.map(p=>p[1]);
        const left = Math.min(...xs), right = Math.max(...xs), top = Math.min(...ys), bottom = Math.max(...ys);
        const corner = [[left,top],[right,top],[left,bottom],[right,bottom]].filter(([x,y])=>isWord(x,y)).length;
        const mid = Math.round((left+right)/2);
        return {pixels:points.length,lavender,ink,corner,topMid:isWord(mid,top),bottomMid:isWord(mid,bottom),
            width:right-left+1,height:bottom-top+1};
    },{png:png.toString('base64'),rect});
    assert.ok(shape.pixels>30 && shape.width>12 && shape.height>9,'The expected violet word must paint on its original text.');
    assert.ok(shape.lavender>30 && shape.ink>5,'Sentence lavender and the word’s dark glyphs must both remain visibly painted.');
    assert.equal(shape.corner,0,'Square native rectangles cannot pass the rounded-word check.');
    assert.ok(shape.topMid || shape.bottomMid,'A rounded word must have a filled midpoint at its top or bottom edge.');
}

async function run({context,worker,pollWorker,selectNode,sameText,gmail,groups}) {
    const page = await context.newPage();
    const toolbar = page.getByRole('toolbar',{name:'Reply Reader'});
    const button = name => toolbar.getByRole('button',{name,exact:true});
    const frameCount = () => worker.evaluate(()=>fixtureBridge.messages.length);
    const next = (from,type,action) => pollWorker(worker,({from,type,action})=>fixtureBridge.messages.slice(from)
        .find(m=>m.type===type && (!action || action===m.action)),{from,type,action},'page-player '+(action||type));
    const emit = msg => worker.evaluate(msg=>fixtureBridge.emit(msg),msg);
    async function clickFrame(locator,type,action) {
        const from = await frameCount();
        await locator.click({timeout:4000});
        return next(from,type,action);
    }
    try {
        await page.goto(gmail+'#inbox/player');
        await page.bringToFront();
        const presence = await pollWorker(worker,()=>fixtureBridge.current('gmail'),null,'Gmail presence');
        const desktop = visible => worker.evaluate(({target,visible})=>
            fixtureBridge.emit({type:'desktopPlayer',target,visible},'gmail'),{target:presence.target,visible});
        await button('Play').waitFor({state:'visible'});
        await desktop(true);
        await toolbar.waitFor({state:'hidden'});
        await page.locator('[data-token="16"]').hover();
        const paragraph = await clickFrame(page.getByRole('button',{name:'Read from this paragraph'}),'read');
        await emit({type:'status',session:paragraph.session,state:'reading',desktopPlayerVisible:true,speed:2.5});
        const words=[...paragraph.text.matchAll(/\S+/g)];
        const startWord=words.find(m=>m.index===paragraph.offset);
        assert.ok(startWord);
        await emit({type:'cue',session:paragraph.session,start:startWord.index,end:startWord.index+startWord[0].length,
            sentenceStart:startWord.index,sentenceEnd:startWord.index+startWord[0].length});
        await page.waitForFunction(()=>CSS.highlights.has('rr-spoken-word'));
        const other=await context.newPage();
        await other.bringToFront();
        await pollWorker(worker,()=>!fixtureBridge.current('gmail'),null,'withdrawn Gmail presence');
        const nextWord=words[words.indexOf(startWord)+1];
        await emit({type:'cue',session:paragraph.session,start:nextWord.index,end:nextWord.index+nextWord[0].length,
            sentenceStart:startWord.index,sentenceEnd:nextWord.index+nextWord[0].length});
        await emit({type:'status',session:paragraph.session,state:'paused',desktopPlayerVisible:true,speed:2.5});
        await page.bringToFront();
        await page.waitForFunction(text=>[...(CSS.highlights.get('rr-spoken-word')||[])][0]?.toString()===text,nextWord[0]);
        await toolbar.waitFor({state:'hidden'});
        await emit({type:'desktopPlayer',session:paragraph.session,visible:false});
        await button('Resume').waitFor({state:'visible'});
        await emit({type:'clear',session:paragraph.session});
        await other.close();
        const currentOffer = await pollWorker(worker,()=>fixtureBridge.current('gmail'),null,'restored Gmail presence');
        await worker.evaluate(target=>fixtureBridge.emit({type:'desktopPlayer',target,visible:false},'gmail'),currentOffer.target);
        const automatic = await clickFrame(button('Play'),'read');
        sameText(automatic.text,groups.join(' '));
        assert.equal(automatic.source,'gmail');
        await emit({type:'status',session:automatic.session,state:'reading',speed:2.5,remainingSeconds:1});
        await button('Pause').waitFor({state:'visible'});
        await emit({type:'clear',session:automatic.session,completed:true});
        const replayed = await clickFrame(button('Replay'),'read');
        sameText(replayed.text,automatic.text);
        assert.notEqual(replayed.session,automatic.session);
        await emit({type:'clear',session:replayed.session,completed:true});

        // The desktop controls the read. Replay stays with the completed page passage.
        await worker.evaluate(target=>fixtureBridge.emit({type:'desktopPlayer',target,visible:true},'gmail'),currentOffer.target);
        await toolbar.waitFor({state:'hidden'});
        await page.locator('[data-token="16"]').hover();
        const excerpt=await clickFrame(page.getByRole('button',{name:'Read from this paragraph'}),'read');
        assert.ok(excerpt.offset>0,'Replay must retain a start beyond the beginning of the message');
        await emit({type:'status',state:'reading',session:excerpt.session,desktopPlayerVisible:true});
        await emit({type:'cue',session:excerpt.session,start:excerpt.offset,end:excerpt.offset+1,
            sentenceStart:excerpt.offset,sentenceEnd:excerpt.offset+1});
        await page.waitForFunction(()=>CSS.highlights.has('rr-spoken-word'));
        await emit({type:'clear',session:excerpt.session,completed:true});
        const contextual = page.getByRole('button',{name:'Replay last passage',exact:true});
        const repeated=await clickFrame(contextual,'read');
        assert.equal(repeated.offset,excerpt.offset);
        sameText(repeated.text,excerpt.text);
        assert.notEqual(repeated.session,excerpt.session);
        assert.ok(await toolbar.isHidden());
        await emit({type:'clear',session:repeated.session});
        await contextual.waitFor({state:'hidden'});

        await page.route(genericUrl,r=>r.fulfill({contentType:'text/html',body:genericHtml}));
        await page.goto(genericUrl);
        await page.bringToFront();
        await page.mouse.move(3,3);
        await toolbar.waitFor({state:'hidden'});
        assert.equal(await worker.evaluate(()=>Boolean(fixtureBridge.current('web'))),false);
        await selectNode(page,'#line');
        await button('Play').waitFor({state:'visible'});
        await button('Reading speed').waitFor({state:'hidden',timeout:3000});
        const readyAt = await frameCount();
        const read = await clickFrame(button('Play'),'read');
        assert.equal(read.source,'web');
        assert.equal(read.text,chosen,'Clicking the player must preserve the chosen excerpt.');
        assert.equal(read.offset,0);
        const session = read.session;
        const status = (state,speed,remainingSeconds)=>emit({type:'status',session,state,speed,remainingSeconds,voice:'verse'});
        const control = async (locator,action,speed) => {
            const frame = await clickFrame(locator,'control',action);
            assert.equal(frame.session,session,'Every playback action belongs to the visible reading.');
            if (speed !== undefined) assert.equal(frame.speed,speed);
        };
        await status('reading',2,61);
        await button('Pause').waitFor({state:'visible'});
        const timer = toolbar.getByRole('timer',{name:'Time remaining'});
        await timer.filter({hasText:/1:0[01]/}).waitFor({state:'visible',timeout:3000});
        const start = chosen.indexOf('violet');
        await emit({type:'cue',session,start,end:start+6,sentenceStart:0,sentenceEnd:chosen.length});
        await page.waitForFunction(()=>[...(CSS.highlights.get('rr-spoken-word')||[])][0]?.toString()==='violet');
        await assertWordShape(page);
        await button('Bookmark position').click();
        assert.equal((await clickFrame(button('Go to bookmark'),'seek')).offset,start);
        const followSwitch = button('Follow on page');
        assert.equal(await followSwitch.getAttribute('aria-pressed'),'true');
        await button('Voice').click();
        await toolbar.getByText('Voice: Verse',{exact:true}).waitFor({state:'visible'});
        for (const label of ['Piper','Hazel','Willow','Ivy','V'+'x'.repeat(127)]) {
            await emit({type:'status',session,state:'reading',speed:2,remainingSeconds:60,voice:label.toLowerCase()});
            const name = toolbar.getByText('Voice: '+label,{exact:true});
            await name.waitFor({state:'visible'});
            assert.ok(await name.evaluate(el => el.scrollWidth <= el.clientWidth + 1),
                'The configured voice name must fit the Chrome panel.');
        }
        await status('reading',2,60);
        await page.keyboard.press('Escape');
        await button('Settings').click();
        const follow = toolbar.getByRole('checkbox',{name:'Follow on page'});
        assert.ok(await follow.isChecked());
        await follow.uncheck();
        assert.equal(await follow.isChecked(),false);
        await page.keyboard.press('Escape');
        await emit({type:'desktopPlayer',session,visible:true});
        await toolbar.waitFor({state:'hidden'});
        await page.evaluate(()=>scrollBy(0,400));
        const chip = page.getByRole('button',{name:'Return to spoken word',exact:true});
        await chip.filter({hasText:'violet'}).waitFor({state:'visible',timeout:3500});
        assert.ok(await page.locator('#word').evaluate(el=>el.getBoundingClientRect().bottom<=0));
        await chip.click();
        await page.waitForFunction(()=>{
            const r = document.querySelector('#word').getBoundingClientRect();
            return r.top>=0 && r.bottom<=innerHeight;
        },null,{timeout:3500});
        await chip.waitFor({state:'hidden',timeout:2500});
        assert.ok(await toolbar.isHidden(),'The return-to-word button must work independently of the browser player.');
        await emit({type:'desktopPlayer',session,visible:false});
        await button('Pause').waitFor({state:'visible'});
        assert.equal(await followSwitch.getAttribute('aria-pressed'),'true','Jumping back should enable on-page following.');
        const controlStart = await frameCount();
        await button('Pause').focus();
        await page.keyboard.press('Space');
        assert.equal((await next(controlStart,'control','pause')).session,session);
        await status('paused',2,55);
        await button('Resume').waitFor({state:'visible'});
        await timer.filter({hasText:/0:55$/}).waitFor();
        const pausedTime = await timer.textContent();
        await new Promise(resolve=>setTimeout(resolve,1150));
        assert.equal(await timer.textContent(),pausedTime,'Paused wall time must stay fixed.');
        await control(button('Resume'),'resume');
        await status('reading',2,55);
        await button('Pause').hover();
        await control(button('Previous section'),'skipBack');
        await control(button('Next section'),'skipForward');
        await button('Reading speed').click();
        const speedOption = page.getByRole('menuitemradio',{name:'2.5×',exact:true});
        await control(speedOption,'setSpeed',2.5);
        await status('reading',2.5,44);
        await timer.filter({hasText:/0:4[34]/}).waitFor();
        const beforeScroll = await toolbar.boundingBox();
        await page.evaluate(()=>scrollBy(0,180));
        const afterScroll = await toolbar.boundingBox();
        assert.ok(beforeScroll && afterScroll && Math.abs(beforeScroll.x-afterScroll.x)<2 &&
            Math.abs(beforeScroll.y-afterScroll.y)<2,'Page scrolling must leave the rail in place.');
        await button('Pause').hover();
        assert.equal((await clickFrame(button('Stop'),'cancel')).session,session);
        await page.waitForFunction(()=>!CSS.highlights.has('rr-spoken-word'));
        await page.evaluate(()=>getSelection().removeAllRanges());
        await toolbar.waitFor({state:'hidden'});
        assert.equal(await worker.evaluate(from=>fixtureBridge.messages.slice(from).filter(m=>m.type==='read').length,readyAt),1);
        const draft = require('./Test-ChromeConfluenceEditor.cjs');
        await page.goto(draft.url);
        await draft.setSelection(page,4,7);
        const originalSelection = await draft.selectionState(page);
        const draftRead = await clickFrame(button('Play'),'read');
        sameText(draftRead.text,draft.excerpt);
        await emit({type:'status',session:draftRead.session,state:'reading',speed:2.5,remainingSeconds:3});
        await emit({type:'cue',session:draftRead.session,start:0,end:7,sentenceStart:0,sentenceEnd:draft.excerpt.length});
        await page.waitForFunction(()=>CSS.highlights.has('rr-spoken-word'));
        assert.deepEqual(await draft.selectionState(page),originalSelection,'Rail Play must keep the exact backward editor selection and focus.');
        await button('Pause').hover();
        assert.equal((await clickFrame(button('Stop'),'cancel')).session,draftRead.session);
        await page.waitForFunction(()=>!CSS.highlights.has('rr-spoken-word'));
        assert.deepEqual(await draft.selectionState(page),originalSelection,'Rail Stop must keep the original editor caret and selection.');
        console.log('Desktop handoff, paragraph Play, highlight and return with the page player hidden, restored paused session after tab switch, and fallback player controls passed.');
    } finally { await page.close(); }
}

module.exports = {run};
