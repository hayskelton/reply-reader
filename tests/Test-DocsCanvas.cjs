// Isolated draw-observer regressions. The Docs URL is intercepted with local HTML.
const assert = require('node:assert/strict');
const path = require('node:path');
const {chromium} = require('playwright');

async function run() {
    const browser = await chromium.launch({headless:true});
    try {
        const page = await browser.newPage();
        await page.addInitScript({path:path.join(__dirname, '../chrome/docs-canvas.js')});
        await page.route('https://docs.google.com/**', route => route.fulfill({contentType:'text/html', body:
            '<div class="kix-appview-editor"><div class="kix-page-paginated">' +
            '<canvas class="kix-canvas-tile-content" width="640" height="400"></canvas>' +
            '<aside><canvas class="kix-canvas-tile-content"></canvas></aside></div></div>'}));
        await page.goto('https://docs.google.com/document/d/fixture/edit');
        const result = await page.evaluate(() => {
            const [canvas,aside] = document.querySelectorAll('canvas');
            const ctx = canvas.getContext('2d');
            function query(mode, target=canvas) {
                let reply = null;
                const receive = event => { reply = JSON.parse(event.detail); };
                target.addEventListener('rr-docs-canvas-result',receive);
                target.dispatchEvent(new CustomEvent('rr-docs-canvas-query',{detail:mode}));
                target.removeEventListener('rr-docs-canvas-result',receive);
                return reply;
            }
            function draw() {
                ctx.resetTransform(); ctx.clearRect(0,0,canvas.width,canvas.height);
                ctx.scale(2,2); ctx.font = '16px Arial';
                ctx.fillText('First phrase.',12,25);
                ctx.save(); ctx.beginPath(); ctx.rect(6,44,180,47); ctx.clip();
                ctx.fillText('Not in this clip.',8,110); ctx.fillText('Second phrase.',12,67);
                ctx.restore();
            }
            aside.getContext('2d').fillText('Outside document',2,15);
            draw();
            const initial=query('capture'), presence=query('presence'), geometry=query('geometry');
            draw();
            const replay=query('presence');
            ctx.save(); ctx.beginPath(); ctx.rect(0,40,250,60); ctx.clip(); ctx.clearRect(0,0,1000,1000); ctx.restore();
            const partial=query('capture');
            ctx.save(); ctx.rotate(Math.PI/6); ctx.fillText('Rotated',12,25); ctx.restore();
            ctx.save(); ctx.globalAlpha = 0; ctx.fillText('Invisible',12,25); ctx.restore();
            ctx.save(); const curved=new Path2D(); curved.arc(20,20,15,0,2*Math.PI); ctx.clip(curved);
            ctx.fillText('Unproved clip.',12,25); ctx.restore();
            canvas.style.visibility='hidden';
            const hidden=query('presence'); canvas.style.visibility='';
            const beforeResize=query('capture');
            canvas.width=canvas.width;
            const resized=query('presence');
            return {initial,presence,geometry,replay,partial,hidden,beforeResize,resized,sidebar:query('capture',aside)};
        });
        const {initial,presence,geometry,replay,partial,hidden,beforeResize,resized,sidebar}=result;
        assert.deepEqual(initial.rows.map(r=>r.text),['First phrase.','Second phrase.']);
        assert.deepEqual(Object.keys(presence).sort(),['revision','rowCount','version']);
        assert.deepEqual(geometry.boxes,initial.rows.map(({x,y,width,height})=>({x,y,width,height})));
        assert.ok(initial.rows.every(row=>row.x===24 && row.width===2*row.localWidth && row.height>0));
        assert.equal(replay.revision,presence.revision,'Unchanged repaints keep existing passage valid');
        assert.deepEqual(partial.rows.map(r=>r.text),['First phrase.'],'Clipped erase keeps the other paragraph');
        assert.ok(partial.revision>replay.revision);
        assert.deepEqual(beforeResize.rows,partial.rows);
        assert.equal(resized.rowCount,0); assert.ok(resized.revision>partial.revision);
        assert.equal(hidden,null); assert.equal(sidebar,null);
        for (const [route, enabled] of [['/document/u/1/d/fixture/preview',true],['/document/d/e/pub/view',false]]) {
            await page.goto('https://docs.google.com'+route);
            const active = await page.evaluate(()=>!!CanvasRenderingContext2D.prototype[Symbol.for('reply-reader.docs-canvas.1')]);
            assert.equal(active,enabled,'The canvas observer is limited to supported Docs routes');
        }
        console.log('Google Docs canvas geometry, privacy, filtering, repaint and resize checks passed.');
    } finally { await browser.close(); }
}
run().catch(error=>{ console.error(error); process.exitCode=1; });
