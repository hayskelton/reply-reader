// Google Docs can paint the document without providing a text annotation layer.
// Observe only mounted document tiles. The drawing calls always run normally.
(() => {
  'use strict';
  const documentPath = () => location.pathname.match(/^\/document\/(?:u\/\d+\/)?d\/(?!e\/)([\w-]+)\/(?:edit|view|preview)\/?$/)?.[1];
  if (location.origin !== 'https://docs.google.com' || window !== window.top || !documentPath()) return;
  const proto = globalThis.CanvasRenderingContext2D?.prototype;
  const marker = Symbol.for('reply-reader.docs-canvas.1');
  if (!proto || proto[marker]) return;
  Object.defineProperty(proto, marker, {value:true});

  const states = new WeakMap();
  const maxRows = 800, maxText = 100000;
  const tile = 'canvas.kix-canvas-tile-content';
  const page = '.kix-page-paginated,.kix-page-pageless,.kix-page';
  const excluded = '[role="dialog"],[role="toolbar"],[role="complementary"],[role="banner"],[role="contentinfo"],' +
    '.kix-page-header,.kix-page-footer,header,footer,aside';
  function isBody(canvas) {
    return canvas.isConnected && canvas.matches(tile) && canvas.closest(page)?.closest('.kix-appview-editor') &&
      !canvas.closest(excluded);
  }
  function reset(state) {
    state.rows.clear();
    state.chars = 0;
    state.overflow = false;
    state.dirty = true;
  }
  function resetContext(state) {
    reset(state);
    state.clip = null;
    state.path = null;
    state.stack = [];
  }
  function sync(state, canvas) {
    const id = documentPath();
    if (state.document !== id || state.observer.takeRecords().length ||
        state.width !== canvas.width || state.height !== canvas.height) {
      resetContext(state);
      state.document = id;
      state.width = canvas.width;
      state.height = canvas.height;
    }
  }
  function sameRow(a, b) {
    return a.text === b.text && a.font === b.font && a.x === b.x && a.y === b.y &&
      a.width === b.width && a.height === b.height && a.localWidth === b.localWidth;
  }
  function report(state, canvas, mode) {
    sync(state, canvas);
    if (!isBody(canvas) || !state.document) return;
    const bounds = canvas.getBoundingClientRect(), style = getComputedStyle(canvas);
    if (!bounds.width || !bounds.height || style.visibility !== 'visible' || Number(style.opacity) === 0) return;
    if (state.dirty) {
      const rows = Array.from(state.rows.values()).sort((a,b) => a.baseline - b.baseline || a.x - b.x);
      if (rows.length !== state.last.length || rows.some((row,i) => !sameRow(row, state.last[i]))) {
        state.revision++;
        state.last = rows;
      }
      state.dirty = false;
    }
    const result = {version:1, revision:state.revision, rowCount:state.last.length};
    if (mode === 'geometry') result.boxes = state.last.map(({x,y,width,height}) => ({x,y,width,height}));
    if (mode === 'capture') result.rows = state.last;
    canvas.dispatchEvent(new CustomEvent('rr-docs-canvas-result', {detail:JSON.stringify(result)}));
  }
  function watch(canvas) {
    const state = {document:documentPath(), width:canvas.width, height:canvas.height, rows:new Map(),
      chars:0, dirty:false, overflow:false, last:[], revision:0, clip:null, path:null, stack:[]};
    state.observer = new MutationObserver(() => resetContext(state));
    state.observer.observe(canvas, {attributes:true, attributeFilter:['width','height']});
    canvas.addEventListener('contextlost', () => resetContext(state));
    canvas.addEventListener('rr-docs-canvas-query', event => {
      if (event.target === canvas && ['presence','geometry','capture'].includes(event.detail))
        report(state, canvas, event.detail);
    });
    states.set(canvas, state);
    return state;
  }

  function bitmapRect(matrix, x, y, w, h) {
    if (matrix.a <= 0 || matrix.d <= 0 || matrix.b !== 0 || matrix.c !== 0) return null;
    const x1 = x * matrix.a + matrix.e, x2 = (x+w) * matrix.a + matrix.e;
    const y1 = y * matrix.d + matrix.f, y2 = (y+h) * matrix.d + matrix.f;
    if (![x1,x2,y1,y2].every(Number.isFinite)) return null;
    return {x:Math.min(x1,x2), y:Math.min(y1,y2), width:Math.abs(x2-x1), height:Math.abs(y2-y1)};
  }
  function opaque(color) {
    return typeof color === 'string' && (/^#[0-9a-f]{6}$/i.test(color) || /^rgb\(/i.test(color));
  }
  function intersect(a, b) {
    if (a === false || b === false) return false;
    if (!a || !b) return a || b;
    const x = Math.max(a.x,b.x), y = Math.max(a.y,b.y);
    return {x,y,width:Math.max(0, Math.min(a.x+a.width,b.x+b.width)-x),
      height:Math.max(0, Math.min(a.y+a.height,b.y+b.height)-y)};
  }
  // Docs uses standard rectangular clips for partial page redraws and table cells.
  // A Path2D or curved clip does not expose its bounds, so it cannot prove visible text.
  function canvasPath(name, ctx, state, args) {
    switch (name) {
      case 'save': state.stack.push(state.clip); break;
      case 'restore': if (state.stack.length) state.clip = state.stack.pop(); break;
      case 'beginPath': state.path = null; break;
      case 'rect':
        state.path = state.path === null ? bitmapRect(ctx.getTransform(),...args) || false : false;
        break;
      case 'clip': {
        const usesCurrentPath = !args.length || typeof args[0] === 'string';
        state.clip = intersect(state.clip, usesCurrentPath && state.path ? state.path : false);
        break;
      }
      default: state.path = false;
    }
  }
  function erase(state, box) {
    if (!box) { reset(state); return; }
    if (box.width <= 0 || box.height <= 0) return;
    if (box.x <= 0 && box.y <= 0 && box.x + box.width >= state.width && box.y + box.height >= state.height) {
      reset(state); return;
    }
    for (const [key,row] of state.rows) {
      if (row.x < box.x + box.width && box.x < row.x + row.width &&
          row.y < box.y + box.height && box.y < row.y + row.height) {
        state.rows.delete(key);
        state.chars -= row.text.length;
        state.dirty = true;
      }
    }
  }
  function saveText(ctx, state, args) {
    const [text,x,y,maxWidth] = args;
    if (state.overflow || typeof text !== 'string' || !text.trim() || text.length > 8192 ||
        !opaque(ctx.fillStyle) || ctx.globalAlpha < 0.05 || ctx.globalCompositeOperation !== 'source-over' ||
        ctx.textBaseline !== 'alphabetic' || ctx.direction === 'rtl' || /[\u0590-\u08ff\u202b\u202e\u2067]/u.test(text) ||
        (ctx.letterSpacing && ctx.letterSpacing !== '0px') || (ctx.wordSpacing && ctx.wordSpacing !== '0px')) return;
    const measure = ctx.measureText(text);
    const localWidth = measure.width, w = Math.min(localWidth, maxWidth ?? Infinity);
    const ascent = measure.fontBoundingBoxAscent, descent = measure.fontBoundingBoxDescent;
    if (!(w > 0 && ascent > 0 && descent >= 0)) return;
    const left = ctx.textAlign === 'center' ? x-w/2 : ['right','end'].includes(ctx.textAlign) ? x-w : x;
    const matrix = ctx.getTransform();
    const box = bitmapRect(matrix, left, y-ascent, w, ascent+descent);
    if (!box || box.width <= 0 || box.x < -1 || box.y < -1 ||
        box.x + box.width > state.width + 1 || box.y + box.height > state.height + 1) return;
    const clip = state.clip;
    if (clip === false || (clip && (box.x < clip.x-1 || box.y < clip.y-1 ||
        box.x+box.width > clip.x+clip.width+1 || box.y+box.height > clip.y+clip.height+1))) return;
    const key = box.x + ',' + box.y;
    const row = {...box, localWidth, font:ctx.font, text};
    Object.defineProperty(row, 'baseline', {value:y * matrix.d + matrix.f});
    const prior = state.rows.get(key);
    if (prior && sameRow(prior,row)) return;
    const chars = state.chars - (prior?.text.length || 0) + text.length;
    if ((!prior && state.rows.size >= maxRows) || chars > maxText) {
      reset(state);
      state.overflow = true;
      return;
    }
    state.rows.set(key, row);
    state.chars = chars;
    state.dirty = true;
  }
  function afterPaint(name, ctx, args) {
    const canvas = ctx.canvas;
    let state = states.get(canvas);
    if (!state) {
      if (!isBody(canvas)) return;
      state = watch(canvas);
    }
    sync(state, canvas);
    if (!state.document || !isBody(canvas)) { resetContext(state); return; }
    if (pathMethods.has(name)) { canvasPath(name, ctx, state, args); return; }
    if (name === 'fillText') { saveText(ctx,state,args); return; }
    if (name === 'reset') { resetContext(state); return; }
    let box;
    if (name === 'drawImage') {
      const [image] = args;
      const coords = args.length === 3 ? [args[1],args[2],image.naturalWidth || image.width,image.naturalHeight || image.height] : args.slice(-4);
      box = bitmapRect(ctx.getTransform(), ...coords);
    } else {
      if (name === 'fillRect' && (ctx.globalAlpha !== 1 || !opaque(ctx.fillStyle))) return;
      box = bitmapRect(ctx.getTransform(), ...args);
    }
    erase(state, box && state.clip ? intersect(box,state.clip) : box);
  }
  const pathMethods = new Set(['save','restore','beginPath','rect','clip','roundRect','arc','arcTo',
    'ellipse','moveTo','lineTo','bezierCurveTo','quadraticCurveTo']);
  for (const name of ['fillText','clearRect','fillRect','drawImage','reset',...pathMethods]) {
    const original = proto[name];
    if (typeof original !== 'function') continue;
    proto[name] = new Proxy(original, {apply(target,receiver,args) {
      const result = Reflect.apply(target,receiver,args);
      try { afterPaint(name,receiver,args); } catch { /* Reading must never interrupt the document's drawing. */ }
      return result;
    }});
  }
})();
