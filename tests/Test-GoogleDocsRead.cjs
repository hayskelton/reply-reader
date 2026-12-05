// Offline by default. Pass --public to also inspect Google's public Docs API
// Quickstart sample in a new, unsigned Chrome profile. No speech requests.
const assert = require('node:assert/strict');
const path = require('node:path');
const {chromium} = require('playwright');
const files = path.resolve(process.env.RR_TEST_EXTENSION_DIR || path.join(__dirname,'../chrome'));

async function adapter(page) {
    await page.addScriptTag({path:path.join(files,'google-docs.js')});
}
async function commands(page) {
    await page.addStyleTag({path:path.join(files,'highlight.css')});
    await page.evaluate(() => { (globalThis.chrome ||= {}).runtime = {
        id:'fixture',getURL:p=>p,getManifest:()=>({version:'1.0'}),sendMessage:async()=>({}),onMessage:{addListener(){}}
    }; });
    for (const file of ['routes.js','selection.js','page-player.js']) await page.addScriptTag({path:path.join(files,file)});
}
async function synthetic(browser) {
    const page = await browser.newPage({viewport:{width:1120,height:760}});
    try {
        await page.route('https://docs.google.com/**',route=>route.fulfill({contentType:'text/html',body:
            '<style>body{margin:0} .kix-appview-editor{height:420px;width:800px;overflow:auto;background:white}' +
            '.kix-page-paginated{height:650px;width:700px;position:relative}.kix-canvas-tile-text{position:absolute;inset:0}</style>' +
            '<div class="kix-appview-editor"></div>'}));
        await page.goto('https://docs.google.com/document/d/fixture/edit');
        await adapter(page);
        assert.equal(await page.evaluate(()=>__replyReaderGoogleDocs.readyRoot() === null),true);
        await page.evaluate(()=>{
            const root=document.querySelector('.kix-appview-editor'),ns='http://www.w3.org/2000/svg';
            const measure=document.createElement('canvas').getContext('2d');measure.font='20px Arial';
            for(const lines of [['First word is precise.','Joined fragments.'],['Last page stays anchored.']]) {
                const p=document.createElement('div');p.className='kix-page-paginated';root.append(p);
                const t=document.createElement('div');t.className='kix-canvas-tile-content kix-canvas-tile-text';p.append(t);
                const svg=document.createElementNS(ns,'svg');svg.setAttribute('width','700');svg.setAttribute('height','650');t.append(svg);
                for(const [i,line] of lines.entries()){
                    const g=document.createElementNS(ns,'g');g.setAttribute('role','paragraph');svg.append(g);
                    let x=48;const split=line==='Joined fragments.'?['Joined ','fragments.']:[line];
                    for(const part of split){const e=document.createElementNS(ns,'rect');const width=measure.measureText(part).width;
                        for(const [name,value] of Object.entries({x,y:68+38*i,width,height:24,'aria-label':part,'data-font-css':measure.font,fill:'transparent'})) e.setAttribute(name,value);
                        g.append(e);x+=width;}
                }
            }
            const pages=[...root.children];
            root.style.position='relative';
            pages.forEach((p,i)=>Object.assign(p.style,{position:'absolute',top:(650*i)+'px'}));
            root.prepend(pages[1]); // Real Docs rotates retained nodes in DOM order.
        });
        const report=await page.evaluate(()=>{
            const api=__replyReaderGoogleDocs, snap=api.capture(); if(!snap.ok)throw Error(snap.reason);
            const label=document.querySelector('[aria-label="First word is precise."]'),el=label.getBoundingClientRect();
            const i=snap.text.indexOf('word'),word=snap.rects(i,i+4)[0],ctx=document.createElement('canvas').getContext('2d');
            ctx.font='20px Arial';const hover=api.hoverAt(el.left,el.top+2);
            return {text:snap.text,partial:snap.partial,ready:api.readyRoot()===snap.root,offset:snap.offsetForAnchor(hover.anchor),
                delta:Math.abs(word.x-el.left-ctx.measureText('First ').width)+Math.abs(word.width-ctx.measureText('word').width)};
        });
        assert.equal(report.text,'First word is precise.\nJoined fragments.\nLast page stays anchored.');
        assert.equal(report.ready,true);assert.equal(report.partial,false);assert.equal(report.offset,0);assert.ok(report.delta<.25);
        await commands(page);
        await require('./Test-DocsSentenceSeek.cjs').run(page,files);
        const captured=await page.evaluate(()=>__replyReaderSelection.handle({type:'rr.capture'}));
        assert.ok(captured.ok,captured.reason);assert.equal(captured.source,'docs');
        const painted=await page.evaluate(async ({session,text})=>{
            const start=text.indexOf('word');
            const cue=await __replyReaderSelection.handle({type:'rr.cue',session,start,end:start+4,sentenceStart:0,sentenceEnd:text.indexOf('\n')});
            await new Promise(resolve=>requestAnimationFrame(()=>requestAnimationFrame(resolve)));
            const c=document.querySelector('canvas[data-rr-rounded-overlay]'),r=c?.getBoundingClientRect();
            return cue.ok && r?.width>30 && r?.height>10;
        },captured);
        assert.ok(painted,'A real word cue must paint the overlay on the Docs page.');
        const held=await page.evaluate(()=>{
            const s=__replyReaderGoogleDocs.capture(),original=document.querySelector('[aria-label="First word is precise."]');
            const copy=original.cloneNode(true);original.replaceWith(copy);
            const remounted=s.rects(0,5).length;
            copy.setAttribute('aria-label','Other text.');const changed=s.rects(0,5).length;
            const n=s.text.indexOf('Last');s.reveal(n,n+4);
            return {remounted,changed,scrolled:s.root.scrollTop>0};
        });
        assert.deepEqual(held,{remounted:1,changed:0,scrolled:true});
        const focused=await page.evaluate(async()=>{
            const test=async(kind,inside,cls='')=>{
                const el=document.createElement(kind);
                el.className=cls;
                (inside?document.querySelector('.kix-appview-editor'):document.body).append(el);
                el.focus();
                const result=await __replyReaderSelection.handle({type:'rr.capture'});
                el.remove();return result.ok;
            };
            return [await test('iframe',true,'docs-texteventtarget-iframe'),await test('iframe',true),await test('textarea',false)];
        });
        assert.deepEqual(focused,[true,false,false],'Only the Google Docs typing frame may own editor focus.');
        const partial=await page.evaluate(()=>{
            document.querySelector('[aria-label="Other text."]').closest('.kix-page-paginated').remove();
            const s=__replyReaderGoogleDocs.capture();
            return {partial:s.partial,text:s.text};
        });
        assert.deepEqual(partial,{partial:true,text:'Last page stays anchored.'});
        const partialRead=await page.evaluate(()=>__replyReaderSelection.handle({type:'rr.capture'}));
        assert.ok(partialRead.ok,partialRead.reason);
        await page.evaluate(session=>__replyReaderSelection.handle({type:'rr.playback',session,state:'reading',desktopPlayerVisible:true}),partialRead.session);
        await page.getByRole('note',{name:'Reading currently rendered pages'}).waitFor({state:'visible',timeout:3000});
        assert.ok(await page.getByRole('toolbar',{name:'Reply Reader'}).isHidden());
        await page.evaluate(session=>__replyReaderSelection.handle({type:'rr.clear',session}),partialRead.session);
        await page.getByRole('note',{name:'Reading currently rendered pages'}).waitFor({state:'hidden'});
        console.log('PASS physical page order, UTF-16 word geometry, hover, cue paint, remount, partial coverage with desktop player, document typing and comment/frame focus.');
    }finally{await page.close();}
}
async function publicSample(browser) {
    const page=await browser.newPage({viewport:{width:1280,height:800}});
    try {
        await page.addInitScript({path:path.join(files,'docs-canvas.js')});
        await page.addInitScript({path:path.join(files,'google-docs.js')});
        await page.goto('https://docs.google.com/document/d/195j9eDD3ccgjQRttHhJPymLJUCOUjs-jmwTrekvdjFE/edit',
            {waitUntil:'domcontentloaded',timeout:40000});
        await page.waitForFunction(()=>Boolean(globalThis.__replyReaderGoogleDocs?.readyRoot()),{},{timeout:25000});
        const data=await page.evaluate(()=>{
            const s=__replyReaderGoogleDocs.capture();if(!s.ok) throw Error('Public document exposed no readable paint.');
            const words=[...s.text.matchAll(/[\p{L}\p{N}]+/gu)];
            return {words:words.length,located:words.filter(m=>s.rects(m.index,m.index+m[0].length).length>0).length,
                declared:s.root.querySelectorAll('svg rect[aria-label]').length};
        });
        assert.ok(data.words>0 && data.located===data.words,JSON.stringify(data));
        console.log('PASS real public Docs: '+data.located+'/'+data.words+' words with verified bounds ('+data.declared+' annotated rows).');
        // The official extension migration sample spans seven pages. Scrolling
        // it replaces canvas elements, sometimes in reverse DOM order.
        await page.goto('https://docs.google.com/document/d/1vUnn0ePU-ynArE1OdxyEHXR2G0sl74ja_st_4OOzlgE/edit',
            {waitUntil:'domcontentloaded',timeout:40000});
        await page.waitForFunction(()=>document.querySelector('.kix-appview-editor')?.scrollHeight>6000 &&
            Boolean(globalThis.__replyReaderGoogleDocs?.readyRoot()),{},{timeout:25000});
        const original=await page.evaluate(()=>{
            const a=__replyReaderGoogleDocs.capture();window.sampleFirstPass=a.text;
            const match=[...a.text.matchAll(/[\p{L}\p{N}]+/gu)].find(m=>a.rects(m.index,m.index+m[0].length).length);
            if (!match) return false;
            window.sampleAnchor={a,start:match.index,end:match.index+match[0].length};
            if (a.ok) a.root.scrollTo({top:a.root.scrollHeight*.50,behavior:'instant'});
            return a.ok && a.partial;
        });
        assert.ok(original);
        await page.waitForFunction(()=>{
            const e=document.querySelector('.kix-appview-editor');
            return e.scrollTop>2500 && [...e.querySelectorAll('.kix-page-paginated')].every(p=>
                p.getBoundingClientRect().top-e.getBoundingClientRect().top+e.scrollTop>2000);
        },{},{timeout:10000});
        const mid=await page.evaluate(()=>{
            const root=document.querySelector('.kix-appview-editor'),offset=root.scrollTop;
            const current=__replyReaderGoogleDocs.capture();
            if (!current.ok) return false;
            const first=[...root.querySelectorAll('.kix-page-paginated')].map(el=>el.getBoundingClientRect()).sort((a,b)=>a.top-b.top)[0];
            const word=[...current.text.matchAll(/[\p{L}\p{N}]+/gu)].slice(0,20).map(m=>current.rects(m.index,m.index+m[0].length)[0]).find(Boolean);
            return current.partial && current.text!==window.sampleFirstPass && word && word.top>=first.top && word.top<first.bottom &&
                root.scrollTop===offset;
        });
        assert.ok(mid,'Capture must start on newly mounted pages in physical reading order without moving the viewport.');
        const away=await page.evaluate(()=>{
            const {a,start,end}=window.sampleAnchor;
            return a.rects(start,end).length===0 && a.direction(start)==='above' && a.reveal(start,end);
        });
        assert.ok(away,'The original word must be offscreen, and Return must remount its page.');
        await page.waitForFunction(()=>{
            const {a,start,end}=window.sampleAnchor, box=a.rects(start,end)[0];
            const root=a.root.getBoundingClientRect();
            return box && box.top>=root.top && box.bottom<=root.bottom;
        },{},{timeout:10000});
        console.log('PASS real seven-page public Doc: newly mounted midpoint text, preserved scroll, and verified Return to the original word.');
    }finally{await page.close();}
}
async function recycledBitmap(browser) {
    const page=await browser.newPage();
    try {
        await page.addInitScript({path:path.join(files,'docs-canvas.js')});
        await page.route('https://docs.google.com/**',route=>route.fulfill({contentType:'text/html',body:
            '<style>.kix-appview-editor{position:relative;width:700px;height:350px;overflow:auto}' +
            '.kix-page-paginated{position:absolute;left:20px;top:0;width:600px;height:700px}</style>' +
            '<div class="kix-appview-editor"><div style="height:2400px"></div><div class="kix-page-paginated">' +
            '<canvas class="kix-canvas-tile-content" width="600" height="700"></canvas></div></div>'}));
        await page.goto('https://docs.google.com/document/d/canvas-fixture/edit');await adapter(page);
        const results=await page.evaluate(()=>{
            const root=document.querySelector('.kix-appview-editor'),p=root.querySelector('.kix-page-paginated');
            let c=p.querySelector('canvas');
            function draw(text,x=32){const ctx=c.getContext('2d');ctx.clearRect(0,0,c.width,c.height);
                ctx.font='20px Arial';ctx.fillText(text,x,96);}
            draw('Return to this word.');
            const a=__replyReaderGoogleDocs.capture();
            if(!a.ok)throw Error(a.reason);
            const start=a.text.indexOf('word'),end=start+4;
            const box=()=>a.rects(start,end)[0],expected=box().left;
            const hit=()=>{const r=box();return a.seekOffsetAtPoint(r.left+r.width/2,r.top+r.height/2);};
            const firstHit=hit()===start;
            p.style.top='1550px'; root.scrollTop=1550;
            // The exact same connected canvas and revision now occupy a different page.
            const away=!box() && a.direction(start)==='above';
            const returned=a.reveal(start,end) && root.scrollTop<100;
            const replacement=p.cloneNode(true);replacement.style.top='0px';p.replaceWith(replacement);c=replacement.querySelector('canvas');
            draw('Return to that word.');const changed=!box();
            draw('Return to this word.',52);const moved=!box();
            draw('Return to this word.');const rebound=Math.abs(box()?.left-expected)<.5;
            return {away,returned,changed,moved,rebound,firstHit,reboundHit:hit()===start};
        });
        assert.deepEqual(results,{away:true,returned:true,changed:true,moved:true,rebound:true,firstHit:true,reboundHit:true});
        console.log('PASS bitmap page recycling, direction, return, changed/shifted text rejection, and verified remounted word.');
    } finally {await page.close();}
}
(async()=>{
    const browser=await chromium.launch(process.env.RR_TEST_BROWSER_CHANNEL?{channel:process.env.RR_TEST_BROWSER_CHANNEL}:{});
    try {await synthetic(browser);await recycledBitmap(browser);if(process.argv.includes('--public'))await publicSample(browser);}
    finally{await browser.close();}
})().catch(error=>{console.error(error);process.exitCode=1;});
