// Draw an offline document, send timed cues through the production Docs content
// listener, and compare its painted pixels to independently measured word bounds.
const assert = require('node:assert/strict');
const path = require('node:path');
const {chromium} = require('playwright');

const extension = process.env.RR_TEST_EXTENSION_DIR || path.join(__dirname,'../chrome');
const fixtureUrl = 'https://docs.google.com/document/d/offline-timing/edit';
const period = 160; // 150 words/minute at normal speed; 375 at 2.5x.
const sentences = [
    'During the morning review, Violet placed three narrow files beside the ledger.',
    'Omar checked $24.75 twice, found two entries, and marked the exact balance.',
    "A second violet folder held twelve green tickets for Thursday's quiet delivery.",
    'After lunch, the team checked every name and filed the signed copy.'
];

function drawDocument(sentences) {
    const tile = document.querySelector('.kix-canvas-tile-content');
    const ctx = tile.getContext('2d');
    ctx.scale(2,2);
    ctx.fillStyle = '#1c1a20';
    ctx.font = '20px Arial';
    const rows = [];
    for (const [sentence,words] of sentences.entries()) {
        let line = '';
        for (const word of words.split(' ')) {
            if (line && ctx.measureText(line + ' ' + word).width > 325) {
                rows.push({sentence,line});
                line = '';
            }
            line += (line ? ' ' : '') + word;
        }
        rows.push({sentence,line});
    }
    const text = rows.map(row => row.line).join('\n'), tokens = [];
    let offset = 0;
    for (const [index,{sentence,line}] of rows.entries()) {
        const baseline = 44 + index*36;
        ctx.fillText(line,24,baseline);
        const ink = ctx.measureText(line);
        for (const match of line.matchAll(/\S+/g)) {
            const start = offset + match.index, end = start + match[0].length;
            const x = 24 + ctx.measureText(line.slice(0,match.index)).width;
            const right = 24 + ctx.measureText(line.slice(0,match.index+match[0].length)).width;
            tokens.push({start,end,sentence,x,right,top:baseline-ink.fontBoundingBoxAscent,
                bottom:baseline+ink.fontBoundingBoxDescent});
        }
        offset += line.length+1;
    }
    for (const token of tokens) {
        const scope = tokens.filter(t=>t.sentence===token.sentence);
        token.sentenceStart = scope[0].start;
        token.sentenceEnd = scope.at(-1).end;
    }
    return {text,tokens,lineCount:rows.length};
}

async function runClock({fixture,capture,period}) {
    const tile = document.querySelector('.kix-canvas-tile-content');
    const root = document.querySelector('.kix-appview-editor');
    const tokens = fixture.tokens;
    const startTime = performance.now()+90;
    const results = [];
    let publishedIndex = -1, candidate = null, frame = 0;
    const due = index => startTime + index*period;
    const bbox = token => {
        const tileRect = tile.getBoundingClientRect();
        return {left:tileRect.left+token.x, right:tileRect.left+token.right,
            top:tileRect.top+token.top, bottom:tileRect.top+token.bottom};
    };
    function painted(token) {
        const canvas = document.querySelector('[data-rr-rounded-overlay]');
        if (!canvas || getComputedStyle(canvas).visibility !== 'visible') return false;
        const target = bbox(token), clip = root.getBoundingClientRect(), box = canvas.getBoundingClientRect();
        if (target.top < clip.top || target.bottom > clip.bottom || !box.width || !box.height) return false;
        const scale = canvas.width/box.width, y = Math.floor(((target.top+target.bottom)/2-box.top)*canvas.height/box.height);
        if (y < 0 || y >= canvas.height) return false;
        const pixels = canvas.getContext('2d').getImageData(0,y,canvas.width,1).data;
        let first = -1, last = -1, count = 0;
        for (let i=0; i<pixels.length; i+=4) {
            if (pixels[i]===170 && pixels[i+1]===173 && pixels[i+2]===250 && pixels[i+3]===255) {
                if (first<0) first=i/4;
                last=i/4;
                count++;
            }
        }
        // Solid word fill at the line midpoint must start and end at that word
        // and cover its interior, even for a repeated word elsewhere on the page.
        return first>=0 && Math.abs(box.left+first/scale-(target.left-1))<1.7 &&
            Math.abs(box.left+(last+1)/scale-(target.right+1))<1.7 && count===last+1-first;
    }
    function observe() {
        // Two consecutive animation frames verify that the paint survived a
        // rendering opportunity. Neither this observer nor readback gates cues.
        const index = publishedIndex;
        if (index>=0 && results[index].painted==null && painted(tokens[index])) {
            if (candidate === index) {
                results[index].painted = performance.now();
                results[index].scroll = root.scrollTop;
            }
            candidate=index;
        } else candidate=null;
        frame=requestAnimationFrame(observe);
    }
    frame=requestAnimationFrame(observe);
    try {
        await Promise.all(tokens.map((token,index)=>new Promise((resolve,reject)=>{
            setTimeout(async()=>{
                try {
                    const published=performance.now();
                    const {start,end,sentenceStart,sentenceEnd}=token;
                    const reply=await window.fixtureCommand({type:'rr.cue',session:capture.session,start,end,sentenceStart,sentenceEnd});
                    if (!reply?.ok) throw Error('Cue '+index+' failed: '+reply?.reason);
                    results[index]={published};
                    publishedIndex=index;
                    resolve();
                } catch(error) {reject(error);}
            },Math.max(0,Math.ceil(due(index)-performance.now())));
        })));
        await new Promise(resolve=>setTimeout(resolve,Math.max(0,Math.ceil(due(tokens.length)+period/2-performance.now()))));
    } finally {
        cancelAnimationFrame(frame);
    }
    return {results:results.map((row,index)=>({index,producer:row.published-due(index),
        elapsed:row.painted==null?null:row.painted-due(index),scroll:row.scroll})),last:bbox(tokens.at(-1))};
}

async function main() {
    const channel = process.env.RR_TEST_BROWSER_CHANNEL;
    // Reading pixels every frame otherwise forces a synchronous GPU-to-CPU
    // transfer. Production never reads its highlight pixels back. Software 2D
    // raster keeps that test-only transfer from blocking the playback clock.
    const browser = await chromium.launch({channel,args:['--disable-accelerated-2d-canvas']});
    try {
        const page = await browser.newPage({viewport:{width:920,height:660},deviceScaleFactor:1});
        await page.addInitScript({path:path.join(extension,'docs-canvas.js')});
        await page.route('**/*',route=>route.request().url()===fixtureUrl ? route.fulfill({contentType:'text/html',
            body:'<style>body{background:white;margin:24px} .kix-appview-editor{height:195px;width:410px;overflow:auto;background:white} canvas.kix-canvas-tile-content{width:390px;height:620px;display:block}</style>'+
                '<div class="kix-appview-editor"><div class="kix-page-paginated"><canvas class="kix-canvas-tile-content" width="780" height="1240"></canvas></div></div>'}) : route.abort());
        await page.goto(fixtureUrl);
        const fixture = await page.evaluate(drawDocument,sentences);
        assert.ok(fixture.lineCount>=6 && fixture.tokens.length>=30);
        await page.evaluate(()=>{
            const listeners=[];
            (globalThis.chrome ||= {}).runtime={id:'timing-fixture',getManifest:()=>({version:'1'}),sendMessage:async()=>({}),
                onMessage:{addListener(listener){listeners.push(listener);}}};
            window.fixtureCommand=message=>new Promise((resolve,reject)=>{
                if (listeners.length!==1) return reject(Error('Expected exactly one production content listener.'));
                listeners[0](message,{id:chrome.runtime.id},resolve);
            });
        });
        await page.addStyleTag({path:path.join(extension,'highlight.css')});
        for (const script of ['google-docs.js','routes.js','selection.js']) await page.addScriptTag({path:path.join(extension,script)});
        const capture = await page.evaluate(()=>window.fixtureCommand({type:'rr.capture'}));
        assert.ok(capture.ok,capture.reason); assert.equal(capture.source,'docs'); assert.equal(capture.text,fixture.text);
        // Measure an open document. Launching headless Chrome and the initial
        // private page may still be starting its compositor. Warm the page's
        // frame loop without publishing or painting any reader cue.
        await page.screenshot();
        await page.evaluate(async()=>{
            await document.fonts.ready;
            for (let i=0;i<30;i++) await new Promise(requestAnimationFrame);
        });
        const {results,last} = await page.evaluate(runClock,{fixture,capture,period});
        const times = results.map(row=>row.elapsed).filter(Number.isFinite).sort((a,b)=>a-b);
        const missed = results.filter(row=>row.elapsed==null || row.elapsed>=period);
        const scrolls = new Set(results.map(row=>row.scroll).filter(Number.isFinite));
        const p95 = times[Math.ceil(times.length*.95)-1], max = times.at(-1);
        console.log('Google Docs canvas at 2.5x: '+times.length+'/'+fixture.tokens.length+' exact painted words over '+
            fixture.lineCount+' lines and '+scrolls.size+' scroll positions; '+missed.length+' missed 160 ms deadlines; scheduled-to-frame p95/max '+
            (p95?.toFixed(1) ?? 'n/a')+'/'+(max?.toFixed(1) ?? 'n/a')+' ms.');
        assert.deepEqual(missed,[],'Missing, misplaced or late word paint');
        assert.ok(scrolls.size>=2,'Following should span multiple scroll positions.');
        // Confirm that the final canvas fill reached the composited page.
        const clip = {x:Math.floor(last.left),y:Math.floor(last.top),width:Math.ceil(last.right-last.left),height:Math.ceil(last.bottom-last.top)};
        const png=await page.screenshot({clip,scale:'css'});
        const count=await page.evaluate(async data=>{
            const image=new Image();image.src='data:image/png;base64,'+data;await image.decode();
            const canvas=document.createElement('canvas');canvas.width=image.width;canvas.height=image.height;
            const brush=canvas.getContext('2d');brush.drawImage(image,0,0);
            const pixels=brush.getImageData(0,0,image.width,image.height).data;
            let lavender=0,ink=0;
            for(let i=0;i<pixels.length;i+=4) {
                if(pixels[i]===170 && pixels[i+1]===173 && pixels[i+2]===250) lavender++;
                if(pixels[i]<70 && pixels[i+1]<70 && pixels[i+2]<70) ink++;
            }
            return {lavender,ink};
        },png.toString('base64'));
        assert.ok(count.lavender>=10 && count.ink>=5,'Spoken word must have visible letters and their lavender background in the screenshot.');
        await page.evaluate(session=>window.fixtureCommand({type:'rr.clear',session}),capture.session);
    } finally {await browser.close();}
}
main().catch(error=>{console.error(error);process.exitCode=1;});
