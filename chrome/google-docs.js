(() => {
  'use strict';
  if (location.hostname !== 'docs.google.com' || !/^\/document\/(?:u\/\d+\/)?d\/[^/]+(?:\/|$)/.test(location.pathname)) return;
  const EDITOR = '.kix-appview-editor', PAGE = '.kix-page-paginated,.kix-page,.kix-page-pageless';
  const GROUP = '.kix-canvas-tile-content svg g[role="paragraph"]';
  const LABEL = 'rect[aria-label][data-font-css]';
  const MAX_TEXT = 64000, MAX_ROWS = 10000;
  const measure = document.createElement('canvas').getContext('2d');
  const pageKey = () => location.href;
  const finite = Number.isFinite;
  const usable = b => b && finite(b.left) && finite(b.top) && b.width > 0 && b.height > 0;
  const containsPoint = (r,x,y) => x >= r.left && x <= r.right && y >= r.top && y <= r.bottom;
  // Docs wraps even ordinary Latin paint runs in LTR-override / pop-direction.
  // Those controls have no ink. Keep mixed-direction runs intact for narration.
  const visibleString = s => /[\u0590-\u08ff\u202b\u202e\u2067\u2068]/u.test(s)
    ? s : s.replace(/[\u200e\u202a\u202c\u202d\u2066\u2069]/gu,'');

  function editor() {
    const candidates = Array.from(document.querySelectorAll(EDITOR)).filter(el => usable(el.getBoundingClientRect()));
    return candidates.length === 1 ? candidates[0] : null;
  }

  // MAIN owns the short-lived rendering cache. This synchronous exchange stays
  // in the tab. The only pre-Read query returns counts and paint revisions.
  function canvasQuery(canvas, mode) {
    let result;
    const receive = e => {
      if (e.target !== canvas || result || typeof e.detail !== 'string' || e.detail.length > 2097152) return;
      try {
        const value = JSON.parse(e.detail);
        if (value.version === 1 && Number.isSafeInteger(value.revision) && Number.isSafeInteger(value.rowCount) &&
            value.rowCount >= 0 && value.rowCount <= MAX_ROWS) result = value;
      } catch { /* the page can dispatch unrelated events */ }
    };
    canvas.addEventListener('rr-docs-canvas-result',receive);
    try { canvas.dispatchEvent(new CustomEvent('rr-docs-canvas-query',{detail:mode})); }
    finally { canvas.removeEventListener('rr-docs-canvas-result',receive); }
    return result;
  }

  function declaredRows(page) { return Array.from(page.querySelectorAll(GROUP + ' ' + LABEL)); }
  function readyRoot() {
    const root = editor();
    if (!root) return null;
    if (root.querySelector(GROUP + ' ' + LABEL)) return root;
    for (const canvas of root.querySelectorAll('canvas'))
      if (canvasQuery(canvas,'presence')?.rowCount > 0) return root;
    return null;
  }

  function hoverAt(x,y) {
    const root = editor();
    if (!root || !containsPoint(root.getBoundingClientRect(),x,y)) return null;
    for (const page of mountedPages(root)) {
      const p=page.getBoundingClientRect();
      if (y<p.top || y>p.bottom) continue;
      for (const group of page.querySelectorAll(GROUP)) {
        const line = group.querySelector(LABEL);
        if (!line) continue;
        const r = line.getBoundingClientRect(), g = group.getBoundingClientRect();
        if (usable(r) && usable(g) && y >= g.top && y <= g.bottom && x >= g.left - 40 && x <= g.right)
          return { rect:r, direction:'ltr', anchor:group };
      }
      if (!page.querySelector(GROUP+' '+LABEL)) {
        for (const canvas of page.querySelectorAll('canvas')) {
          const c=canvas.getBoundingClientRect();
          if (!usable(c) || y<c.top || y>c.bottom) continue;
          const shape=canvasQuery(canvas,'geometry');
          if (!shape || !Array.isArray(shape.boxes) || shape.boxes.length!==shape.rowCount) continue;
          for (const box of shape.boxes) {
            const r=bitmapBox(canvas,box);
            if (usable(r) && y>=r.top && y<=r.bottom && x>=r.left-40 && x<=r.right)
              return {rect:r,direction:'ltr',anchor:{canvas,revision:shape.revision,key:bitmapKey(box)}};
          }
        }
      }
    }
    return null;
  }

  function svgRow(el,page) {
    const text = el.getAttribute('aria-label'), font = el.getAttribute('data-font-css');
    if (!text?.trim() || !font || !usable(el.getBoundingClientRect())) return null;
    const initial=el.getBoundingClientRect(), oldPage=page.getBoundingClientRect();
    const relX=(initial.left-oldPage.left)/oldPage.width, relY=(initial.top-oldPage.top)/oldPage.height;
    const root=page.closest(EDITOR), initialTop=(oldPage.top-root.getBoundingClientRect().top+root.scrollTop)/oldPage.height;
    const scrollHeight=root.scrollHeight, documentY=initial.top-root.getBoundingClientRect().top+root.scrollTop;
    // A rotating tile may discard its SVG while scrolling. Reuse a replacement
    // only when its page, original label, font and normalized layout agree.
    function verify() {
      const rootTop=root.getBoundingClientRect().top;
      function originalPage(candidate) {
        const r=candidate.getBoundingClientRect();
        return r.height>0 && Math.abs((r.top-rootTop+root.scrollTop)/r.height-initialTop)<.016;
      }
      if (el.isConnected && page.contains(el) && originalPage(page))
        return el.getAttribute('aria-label')===text && el.getAttribute('data-font-css')===font;
      const samePage=mountedPages(root).filter(candidate=>{
        return originalPage(candidate);
      });
      if (samePage.length!==1) return false;
      const p=samePage[0].getBoundingClientRect();
      const found=declaredRows(samePage[0]).filter(node=>{
        if (node.getAttribute('aria-label')!==text || node.getAttribute('data-font-css')!==font) return false;
        const r=node.getBoundingClientRect();
        return Math.abs((r.left-p.left)/p.width-relX)*p.width<2 && Math.abs((r.top-p.top)/p.height-relY)*p.height<2;
      });
      if (found.length!==1) return false;
      el=found[0];
      return true;
    }
    return {text:visibleString(text),font,node:el,group:el.closest('g[role="paragraph"]'),getBox:()=>el.getBoundingClientRect(),
      savedY:()=>!el.isConnected && Math.abs(root.scrollHeight-scrollHeight)<3 ? documentY : null,
      length:()=>el.width.baseVal.value, verify, horizontal:()=> {
          const m=el.getScreenCTM();
          return m && m.a>0 && m.d>0 && Math.abs(m.b)<.001 && Math.abs(m.c)<.001;
        }};
  }

  function bitmapKey(s) { return [s.x,s.y,s.width,s.height].join('/'); }
  function bitmapBox(canvas,s) {
    if (!s || ![s.x,s.y,s.width,s.height].every(finite) || s.width<=0 || s.height<=0) return null;
    const r=canvas.getBoundingClientRect(), sx=r.width/canvas.width, sy=r.height/canvas.height;
    return new DOMRect(r.left+s.x*sx,r.top+s.y*sy,s.width*sx,s.height*sy);
  }

  // This cache belongs to one requested read. Ask for text again only when
  // the renderer has painted a different revision on the candidate canvas.
  function bitmapFrame(canvas,frames) {
    if (!canvas.isConnected) return null;
    const cached=frames.get(canvas), state=canvasQuery(canvas,'presence');
    if (!state?.rowCount) return null;
    if (cached && cached.revision===state.revision) return cached;
    const frame=canvasQuery(canvas,'capture');
    if (!frame || !Array.isArray(frame.rows) || frame.rows.length!==frame.rowCount) return null;
    frames.set(canvas,frame);
    return frame;
  }

  function bitmapRows(canvas,page,root,frames) {
    const result=bitmapFrame(canvas,frames);
    if (!result) return [];
    const initialPage=page.getBoundingClientRect(), rootTop=()=>root.getBoundingClientRect().top;
    const logicalTop=initialPage.top-rootTop()+root.scrollTop, scrollHeight=root.scrollHeight;
    const logicalLeft=initialPage.left-root.getBoundingClientRect().left+root.scrollLeft;
    function samePage(candidate) {
      if (!candidate?.isConnected || !root.contains(candidate)) return false;
      const r=candidate.getBoundingClientRect();
      return Math.abs(r.height-initialPage.height)<2 && Math.abs(r.width-initialPage.width)<2 &&
        Math.abs(r.top-rootTop()+root.scrollTop-logicalTop)<2 &&
        Math.abs(r.left-root.getBoundingClientRect().left+root.scrollLeft-logicalLeft)<2;
    }
    return result.rows.flatMap(s => {
      if (!s || typeof s.text !== 'string' || !s.text.trim() || typeof s.font !== 'string' ||
          ![s.x,s.y,s.width,s.height,s.localWidth].every(finite) || s.width <= 0 || s.height <= 0 || s.localWidth <= 0) return [];
      const original=bitmapBox(canvas,s);
      if (!usable(original)) return [];
      const documentY=original.top-rootTop()+root.scrollTop;
      const x=original.left-initialPage.left, y=original.top-initialPage.top;
      let bound=canvas, shape=s, revision=result.revision;
      function verify() {
        // A connected canvas may have been reparented or recycled in place
        // for another page with the same header. Require the original page.
        const owner=bound?.closest(PAGE);
        if (owner && samePage(owner) && canvasQuery(bound,'presence')?.revision===revision) {
          const box=bitmapBox(bound,shape), p=owner.getBoundingClientRect();
          if (usable(box) && Math.abs(box.left-p.left-x)<2 && Math.abs(box.top-p.top-y)<2) return true;
        }
        bound=null;
        const pages=mountedPages(root).filter(samePage);
        if (pages.length!==1) return false;
        const p=pages[0].getBoundingClientRect();
        let match=null;
        for (const candidate of pages[0].querySelectorAll('canvas')) {
          const frame=bitmapFrame(candidate,frames);
          for (const row of frame?.rows || []) {
            if (!row || row.text!==s.text || row.font!==s.font || Math.abs(row.localWidth-s.localWidth)>.5) continue;
            const box=bitmapBox(candidate,row);
            if (!usable(box) || Math.abs(box.left-p.left-x)>=2 || Math.abs(box.top-p.top-y)>=2 ||
                Math.abs(box.width-original.width)>=2 || Math.abs(box.height-original.height)>=2) continue;
            if (match) return false;
            match={candidate,row,revision:frame.revision};
          }
        }
        if (!match) return false;
        bound=match.candidate;shape=match.row;revision=match.revision;
        return true;
      }
      return [{text:visibleString(s.text),font:s.font,node:canvas,group:null,
        getBox:()=>bound && bitmapBox(bound,shape),length:()=>s.localWidth,
        savedY:()=>Math.abs(root.scrollHeight-scrollHeight)<3 ? documentY : null,
        bitmapKey:bitmapKey(s),revision:result.revision,verify,horizontal:()=>true}];
    });
  }

  function mountedPages(root) {
    const all = Array.from(root.querySelectorAll(PAGE)).filter(el => !el.parentElement.closest(PAGE));
    // Docs recycles the same elements for different pages. DOM order is not
    // document order, particularly after scrolling back toward the first page.
    return all.length ? all.map(el=>({el,box:el.getBoundingClientRect()}))
      .sort((a,b)=>a.box.top-b.box.top || a.box.left-b.box.left).map(p=>p.el) : [root];
  }
  function partialCoverage(root,pages) {
    if (pages[0]===root) return true;
    const top=root.getBoundingClientRect().top-root.scrollTop;
    const boxes=pages.map(p=>p.getBoundingClientRect());
    let previousEnd=0;
    for (const b of boxes) {
      if (b.top-top-previousEnd>Math.max(96,b.height*.25)) return true;
      previousEnd=Math.max(previousEnd,b.bottom-top);
    }
    return root.scrollHeight-previousEnd>Math.max(96,boxes.at(-1).height*.25);
  }

  function capture() {
    const root = readyRoot(), key = pageKey();
    const fail = reason => ({ok:false,reason});
    if (!root || !measure) return fail('Google Docs has not exposed readable page text.');
    const rows=[], anchors=new Map(), frames=new WeakMap();
    let text='', lastPage=null, previous=null, previousBox=null;
    const pages=mountedPages(root);
    for (const page of pages) {
      const labels=declaredRows(page);
      const contents=labels.length ? labels.map(el=>svgRow(el,page)).filter(Boolean) :
        Array.from(page.querySelectorAll('canvas')).flatMap(canvas=>bitmapRows(canvas,page,root,frames));
      // Native canvas paints are issued in repaint order, which can differ
      // from the visual reading order. Annotations already preserve paragraph order.
      if (!labels.length) contents.sort((a,b)=>{
        const ar=a.getBox(), br=b.getBox();
        return Math.abs(ar.top-br.top)<Math.min(ar.height,br.height)*.45 ? ar.left-br.left : ar.top-br.top;
      });
      const seen=new Set();
      for (const row of contents) {
        const box=row.getBox();
        if (!usable(box)) continue;
        const k=[box.left.toFixed(2),box.top.toFixed(2),box.width.toFixed(2),row.text].join('|');
        if (seen.has(k)) continue;
        seen.add(k);
        let gap='';
        if (previous) {
          const sameLine=page===lastPage && Math.abs(box.top-previousBox.top)<Math.min(box.height,previousBox.height)*.45;
          const sameParagraph=page===lastPage && row.group && row.group===previous.group;
          if (!sameLine && !sameParagraph) gap='\n';
          else if (!/\s$/u.test(previous.text) && !/^\s/u.test(row.text) &&
              (!sameLine || box.left-previousBox.right > Math.max(.8,box.height*.08))) gap=' ';
        }
        if (text.length+gap.length+row.text.length > MAX_TEXT || rows.length >= MAX_ROWS)
          return fail('This Google Docs passage is too long. Use a shorter passage.');
        text+=gap;
        row.start=text.length;
        if (row.group && !anchors.has(row.group)) anchors.set(row.group,row.start);
        text+=row.text;
        row.end=text.length;
        rows.push(row); previous=row; previousBox=box; lastPage=page;
      }
    }
    if (!rows.length) return fail('Google Docs has not exposed readable page text.');
    const validate=()=>root.isConnected && root.ownerDocument===document && pageKey()===key;
    function rowsFrom(start) {
      let lo=0,hi=rows.length;
      while (lo<hi) { const mid=(lo+hi)>>>1; if(rows[mid].end<=start) lo=mid+1; else hi=mid; }
      return lo;
    }
    function bounds(row,a,b,exactWord=false) {
      if (!row.verify() || !row.horizontal()) return null;
      const r=row.getBox();
      if (!usable(r)) return null;
      if (!exactWord && a===0 && b===row.text.length) return r;
      // Multi-directional shaping needs glyph clusters from the renderer. Avoid
      // guessing word positions when the annotation only supplies line bounds.
      if (/[\u0590-\u08ff\u202a-\u202e\u2066-\u2069]/u.test(row.text)) return null;
      measure.font=row.font;
      const width=measure.measureText(row.text).width, local=row.length();
      if (!width || !local || Math.abs(width-local)>Math.max(.7,local*.012)) return null;
      const left=measure.measureText(row.text.slice(0,a)).width, right=measure.measureText(row.text.slice(0,b)).width;
      return right>left ? new DOMRect(r.left+r.width*left/width,r.top,r.width*(right-left)/width,r.height) : null;
    }
    function rects(start,end) {
      if (!validate() || !Number.isInteger(start) || !Number.isInteger(end) || start<0 || end<=start || end>text.length) return [];
      const boxes=[];
      for (let i=rowsFrom(start);i<rows.length && rows[i].start<end;i++) {
        const row=rows[i], box=bounds(row,Math.max(0,start-row.start),Math.min(row.text.length,end-row.start));
        if (!box) return [];
        boxes.push(box);
      }
      return boxes;
    }
    function reveal(start,end) {
      const word=rects(start,end)[0];
      const r=root.getBoundingClientRect();
      if (!word) {
        const y=validate() && rows[rowsFrom(start)]?.savedY?.();
        if (!finite(y)) return false;
        if (y>=root.scrollTop && y<root.scrollTop+r.height) return false;
        root.scrollTo({top:y-r.height*.35,behavior:'instant'});
        return true;
      }
      const margin=Math.min(64,r.height/6);
      if (word.top < r.top+margin || word.bottom > r.bottom-margin)
        root.scrollBy({top:word.top-r.top-r.height*.35,behavior:'instant'});
      return true;
    }
    function direction(start) {
      const y=validate() && rows[rowsFrom(start)]?.savedY?.();
      if (!finite(y)) return null;
      return y<root.scrollTop ? 'above' : y>root.scrollTop+root.clientHeight ? 'below' : null;
    }
    function offsetForAnchor(anchor) {
      if (!validate() || !anchor) return -1;
      if (anchor.isConnected) return anchors.get(anchor) ?? -1;
      const row=rows.find(r=>r.node===anchor.canvas && r.revision===anchor.revision && r.bitmapKey===anchor.key);
      return row && row.verify() ? row.start : -1;
    }
    function seekOffsetAtPoint(x,y) {
      if (!validate() || !finite(x) || !finite(y) || !containsPoint(root.getBoundingClientRect(),x,y)) return -1;
      const target=document.elementFromPoint(x,y);
      if (!target || !root.contains(target) || !target.closest('.kix-canvas-tile-content,.kix-canvas-tile-selection') ||
          target.closest('a,button,input,textarea,select,iframe,[contenteditable="true"],[role="link"],[role="button"],[role="dialog"],[role="toolbar"],[role="menu"],[role="textbox"],[class*="comment" i]')) return -1;
      const words=new Intl.Segmenter(undefined,{granularity:'word'});
      let found=-1;
      for (const row of rows) {
        const box=row.getBox();
        if (!usable(box) || !containsPoint(box,x,y)) continue;
        for (const part of words.segment(row.text)) {
          if (!part.isWordLike) continue;
          const r=bounds(row,part.index,part.index+part.segment.length,true);
          if (!r || !containsPoint(r,x,y)) continue;
          if (found!==-1) return -1;
          found=row.start+part.index;
        }
      }
      return found;
    }
    return {ok:true,text,root,surface:root,clip:()=>root.getBoundingClientRect(),coverage:'rendered',partial:partialCoverage(root,pages),
      validate,rects,reveal,direction,offsetForAnchor,seekOffsetAtPoint};
  }
  globalThis.__replyReaderGoogleDocs = Object.freeze({readyRoot,capture,hoverAt});
})();
