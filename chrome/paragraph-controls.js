// Paragraph playback controls for supported document views in the extension's isolated world.
(() => {
  const page = globalThis.__replyReaderSelection;
  if (!page?.eligibleParagraph || !page.captureParagraph || !page.seekOffset) return;
  if (globalThis.__replyReaderParagraphControls?.page === page) return;
  // An invalidated isolated world may leave its mounted hover button behind.
  for (const old of document.querySelectorAll('html > div[data-reply-reader-controls]')) {
    if (!old.shadowRoot?.querySelector('button[data-reply-reader-play]')) continue;
    old.shadowRoot.replaceChildren();
    old.remove();
  }

  const isDocs = location.hostname === 'docs.google.com' && location.pathname.startsWith('/document/');
  const interactive = 'a[href],button,input,select,textarea,summary,label,[data-reply-reader-player],[contenteditable]:not([contenteditable="false"]),[role="button"],[role="link"],[role="textbox"],[role="menuitem"],[role="option"]';
  const host = document.createElement('div');
  host.dataset.replyReaderControls = '';
  const shadow = host.attachShadow({ mode: 'open' });
  const sheet = new CSSStyleSheet();
  sheet.replaceSync(`
    :host { all: initial !important; }
    button,output { position:fixed; z-index:2147483646; box-sizing:border-box; font:13px system-ui,sans-serif; }
    button { width:30px; height:30px; display:grid; place-items:center; padding:0; border:0;
      border-radius:50%; background:#fff; color:#000; box-shadow:0 3px 12px #0002;
      opacity:1; visibility:visible; transition:opacity 100ms ease-out; cursor:pointer; }
    button:focus-visible { outline:2px solid currentColor; outline-offset:2px; }
    button[hidden] { display:grid; opacity:0; visibility:hidden; pointer-events:none;
      transition:opacity 180ms ease-out, visibility 0s linear 180ms; }
    button span { width:14px; height:16px; background:currentColor; margin-left:2px;
      clip-path:path('M1 2.6 Q1 .4 3 .9 L12.4 6.4 Q14.8 7.9 12.4 9.5 L3 15 Q1 15.8 1 13.3 Z'); }
    @media (prefers-reduced-motion:reduce) { button,button[hidden] { transition:none; } }
    output[hidden] { display:none; }
    output { inset:auto 18px 18px auto; max-width:min(420px,85vw); padding:8px 12px; border-radius:6px;
      background:#272433; color:white; box-shadow:0 2px 8px #0004; pointer-events:none; }
  `);
  shadow.adoptedStyleSheets = [sheet];
  const play = document.createElement('button');
  play.type = 'button';
  play.dataset.replyReaderPlay = '';
  play.setAttribute('aria-label', 'Read from this paragraph');
  play.hidden = true;
  const icon = document.createElement('span');
  icon.setAttribute('aria-hidden', 'true');
  play.append(icon);
  const notice = document.createElement('output');
  notice.setAttribute('role', 'status');
  notice.hidden = true;
  shadow.append(play, notice);

  let paragraph, firstWord, anchor, docsHit, hideTimer, noticeTimer, scheduled, press;
  function mount() {
    if (page.connected() && !host.isConnected) document.documentElement.append(host);
  }
  function showNotice(message) {
    mount();
    clearTimeout(noticeTimer);
    notice.textContent = String(message || 'Reply Reader is unavailable.').slice(0, 180);
    notice.hidden = false;
    noticeTimer = setTimeout(() => { notice.hidden = true; notice.textContent = ''; }, 4500);
  }
  function hide() {
    clearTimeout(hideTimer);
    hideTimer = null;
    play.hidden = true;
    paragraph = firstWord = anchor = docsHit = null;
  }
  function leave() {
    if (!play.hidden && !hideTimer) hideTimer = setTimeout(hide, 220);
  }
  function firstRange(block, visualStart) {
    if (visualStart?.node?.nodeType === Node.TEXT_NODE) {
      const word = /\S+/.exec(visualStart.node.data.slice(visualStart.offset));
      if (word) {
        const range = new Range();
        const start = visualStart.offset + word.index;
        range.setStart(visualStart.node, start);
        range.setEnd(visualStart.node, start + word[0].length);
        return range;
      }
    }
    const walker = document.createTreeWalker(block, NodeFilter.SHOW_TEXT);
    for (let node; (node = walker.nextNode());) {
      const word = /\S+/.exec(node.data);
      if (!word || node.parentElement.closest('[hidden],[inert],[aria-hidden="true"],button,svg,script,style')) continue;
      const range = new Range();
      range.setStart(node, word.index);
      range.setEnd(node, word.index + word[0].length);
      if (range.getClientRects().length && node.parentElement.checkVisibility({visibilityProperty: true})) return range;
    }
    return null;
  }
  function place(rect, rtl) {
    const size = 30, gap = 52;
    const max = Math.max(1, innerWidth - size - 1);
    const left = Math.max(1, rect.left - gap - size), right = Math.min(max, rect.right + gap);
    const x = rtl ? (right >= rect.right ? right : left) : (left + size <= rect.left ? left : right);
    play.style.left = x + 'px';
    play.style.top = Math.max(1, Math.min(innerHeight - size - 1, rect.top + (rect.height - size) / 2)) + 'px';
  }
  function overGutter(x, y) {
    if (play.hidden) return false;
    const word = docsHit?.rect || (firstWord?.startContainer.isConnected && firstWord.getClientRects()[0]);
    const button = play.getBoundingClientRect();
    if (!word || y < button.top || y > button.bottom) return false;
    return x >= Math.min(word.right, button.right) && x <= Math.max(word.left, button.left);
  }
  function showButton(rect, rtl) {
    clearTimeout(hideTimer);
    hideTimer = null;
    mount();
    place(rect, rtl);
    play.hidden = false;
  }
  function showAt(target, x, y) {
    if (!target || target.closest('button,input,textarea,select,[data-reply-reader-player]')) return leave();
    if (!target.closest(interactive) && overGutter(x, y)) {
      clearTimeout(hideTimer);
      hideTimer = null;
      return;
    }
    if (isDocs) {
      if (target.closest('a[href],[role="toolbar"],[role="dialog"],[role="menu"],[role="button"]')) return leave();
      const hit = page.docsHover?.(x, y);
      if (!hit) return leave();
      docsHit = hit;
      return showButton(hit.rect, hit.direction === 'rtl');
    }
    if (target.closest('[contenteditable]:not([contenteditable="false"])')) return leave();
    const block = page.eligibleParagraph(target.closest('a[href]')?.parentElement || target);
    if (!block) return leave();
    const caret = document.caretRangeFromPoint(x, y);
    const hit = caret?.getClientRects()[0];
    if (!hit || caret.startContainer.nodeType !== Node.TEXT_NODE || !block.contains(caret.startContainer) ||
        x < hit.left - 14 || x > hit.right + 14 || y < hit.top - 4 || y > hit.bottom + 4) return leave();
    const visualStart = page.paragraphAnchor?.(block, caret.startContainer, caret.startOffset);
    const sameStart = visualStart?.node === anchor?.node && visualStart?.offset === anchor?.offset;
    const range = block === paragraph && sameStart && firstWord?.startContainer.isConnected ?
      firstWord : firstRange(block, visualStart);
    const rect = range?.getClientRects()[0];
    if (!rect || rect.bottom <= 0 || rect.top >= innerHeight) return leave();
    const rtl = getComputedStyle(block).direction === 'rtl';
    if (!page.readableHover(block, range.startContainer, range.startOffset)) return leave();
    paragraph = block;
    firstWord = range;
    anchor = visualStart;
    showButton(rect, rtl);
  }

  // Hit-test once per rendered frame even on gaming mice with high pointer sample rates.
  let hovered, pointerX, pointerY;
  document.addEventListener('pointermove', event => {
    if (!page.connected() || !event.isTrusted || event.pointerType === 'touch') return;
    if (press && Math.hypot(event.clientX - press.x, event.clientY - press.y) >= 4) press.dragged = true;
    if (event.buttons) {
      cancelAnimationFrame(scheduled);
      scheduled = 0;
      return leave();
    }
    hovered = event.target instanceof Element ? event.target : null;
    pointerX = event.clientX;
    pointerY = event.clientY;
    if (scheduled) return;
    scheduled = requestAnimationFrame(() => {
      scheduled = 0;
      if (hovered === host || shadow.activeElement === play) { clearTimeout(hideTimer); hideTimer = null; return; }
      if (document.getSelection()?.isCollapsed === false) return leave();
      showAt(hovered, pointerX, pointerY);
    });
  }, { capture:true, passive:true });
  document.addEventListener('pointerout', event => { if (!event.relatedTarget) leave(); }, true);
  document.addEventListener('scroll', hide, true);
  for (const event of ['resize', 'pagehide', 'blur']) addEventListener(event, hide);
  play.addEventListener('blur', leave);
  play.addEventListener('mousedown', event => {
    if (event.button === 0) event.preventDefault(); // Keep focus in the message while starting a read.
  });
  play.addEventListener('click', async event => {
    if (!event.isTrusted || (!docsHit && !paragraph?.isConnected) || event.button !== 0) return;
    event.stopPropagation();
    const clickedDocs = docsHit, clickedBlock = paragraph, clickedAnchor = anchor;
    hide();
    let capture;
    try {
      capture = clickedDocs ? await page.captureDocsParagraph(clickedDocs.anchor) :
        page.captureParagraph(clickedBlock, clickedAnchor);
      if (!capture?.ok) return showNotice(capture?.reason);
      const {session, text, source, mode, offset} = capture;
      const response = await chrome.runtime.sendMessage({type:'rr.play', session, text, source, mode, offset});
      if (!response?.ok) throw new Error(response?.reason || 'Could not start reading.');
    } catch (error) {
      if (capture?.session) page.handle({type:'rr.clear', session:capture.session});
      showNotice(error.message);
    }
  });

  function plain(event) {
    return page.connected() && event.isTrusted && !event.defaultPrevented && event.button === 0 &&
      !event.metaKey && !event.altKey && !event.ctrlKey && !event.shiftKey;
  }
  async function seekSentence(session,offset) {
    try {
      const response = await chrome.runtime.sendMessage({type:'rr.seek',session,offset});
      if (!response?.ok) showNotice(response?.reason || 'Could not jump to that sentence.');
    } catch (error) { showNotice(error.message); }
  }
  let pendingDocsClick;
  window.addEventListener('pointerdown', event => {
    clearTimeout(pendingDocsClick);
    press = null;
    if (plain(event) && page.isReading() && event.target instanceof Element && event.target !== host &&
        !event.target.closest(interactive) && document.getSelection()?.isCollapsed !== false) {
      if (isDocs && (!event.isPrimary || event.pointerType !== 'mouse')) return;
      const x=event.clientX, y=event.clientY;
      const offset=isDocs ? page.docsSeekOffset(x,y) : -1;
      if (!isDocs || offset >= 0) press = {x,y,offset,session:page.sessionId(),dragged:false};
    }
  }, { capture:true, passive:true });
  document.addEventListener('pointercancel', () => { press = null; }, true);
  document.addEventListener('dragstart', () => { press = null; }, true);
  window.addEventListener('click', async event => {
    const down = press;
    press = null;
    if (!down || down.dragged || !plain(event) || event.detail !== 1 ||
        !page.isReading() || page.sessionId() !== down.session ||
        Math.hypot(event.clientX - down.x, event.clientY - down.y) >= 4 ||
        document.getSelection()?.isCollapsed === false || !(event.target instanceof Element) ||
        event.target === host || event.target.closest(interactive)) return;
    if (isDocs) {
      const x=event.clientX, y=event.clientY;
      if (page.docsSeekOffset(x,y) !== down.offset) return;
      // Let the editor handle focus, caret placement and selection, including
      // the second press in a double click. Never cancel an editor event.
      pendingDocsClick=setTimeout(() => {
        if (document.hasFocus() && !document.hidden && page.sessionId() === down.session &&
            document.getSelection()?.isCollapsed !== false &&
            page.docsSeekOffset(x,y) === down.offset) void seekSentence(down.session,down.offset);
      }, 500);
      return;
    }
    const caret = document.caretRangeFromPoint(event.clientX, event.clientY);
    const node = caret?.startContainer;
    if (!node || node.nodeType !== Node.TEXT_NODE || node.parentElement?.closest(interactive)) return;
    // A caret can snap to a nearby word even when the click was in an empty margin.
    for (const index of [caret.startOffset, caret.startOffset - 1]) {
      if (index < 0 || index >= node.length) continue;
      const glyph = new Range();
      glyph.setStart(node, index);
      glyph.setEnd(node, index + 1);
      if (![...glyph.getClientRects()].some(r => event.clientX >= r.left && event.clientX <= r.right &&
          event.clientY >= r.top && event.clientY <= r.bottom)) continue;
      const offset = page.seekOffset(node, index);
      if (offset < 0) return;
      // Jira opens its inline editor from a bubbling click. Claim only a verified
      // sentence click during playback, before the editor replaces the source nodes.
      event.preventDefault();
      event.stopImmediatePropagation();
      await seekSentence(down.session,offset);
      return;
    }
  }, true);
  chrome.runtime.onMessage.addListener((message, sender, reply) => {
    if (sender.id !== chrome.runtime.id || message?.type !== 'rr.notice') return;
    showNotice(message.message);
    reply({ok:true});
  });
  globalThis.__replyReaderParagraphControls = Object.freeze({page, version:page.version});
})();
