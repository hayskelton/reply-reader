// Injected on Read in the extension's isolated world. A passage retains its original DOM text nodes.
(() => {
  const runtime = chrome.runtime;
  const version = runtime.getManifest().version;
  if (globalThis.__replyReaderSelection?.version === version && globalThis.__replyReaderSelection.connected()) return;

  const WORD = 'rr-spoken-word';
  const SENTENCE = 'rr-spoken-sentence';
  const DRAFT_SELECTION_MARK = 'data-reply-reader-draft-selection';
  const PAINT_MARK = 'data-rr-rounded-paint';
  // A passage cannot survive loss of its native port during an extension reload.
  CSS.highlights.delete(WORD);
  CSS.highlights.delete(SENTENCE);
  document.documentElement.removeAttribute(DRAFT_SELECTION_MARK);
  document.documentElement.removeAttribute(PAINT_MARK);
  document.documentElement.querySelector(':scope > canvas[data-rr-rounded-overlay]')?.remove();
  document.documentElement.querySelector(':scope > button[data-rr-return-word]')?.remove();
  const GMAIL_BODY = '.a3s, [data-message-body]';
  const GMAIL_ID = '[data-message-id], [data-legacy-message-id]';
  const GMAIL_MESSAGE = GMAIL_ID + ', .adn';
  const GMAIL_EXTRAS = 'footer, [role="contentinfo"], [role="doc-noteref"], [role="doc-footnote"], [role="doc-endnotes"], .footnotes, .MsoFootnoteText, .MsoFootnoteReference, .gmail_signature, [data-smartmail="gmail_signature"], .moz-signature, #Signature, .gmail_quote, .gmail_attr, .gmail_extra, .yahoo_quoted, blockquote[type="cite"]';
  const JIRA_DESCRIPTION = '[data-testid="issue.views.field.rich-text.description"], [data-testid="issue.views.field.rich-text.description-content"], [data-testid="issue-description"], #description-val';
  const JIRA_CONTENT = '.ak-renderer-document, [data-testid="renderer"], [data-node-type="document"]';
  const JIRA_COMMENT = '[data-testid*="comment-body"], [data-testid*="comment-content"], .action-body';
  const CONFLUENCE_BODY = '#main-content, .wiki-content, [data-testid="page-content"], #ak-main-content .ak-renderer-document, main .ak-renderer-document, [role="main"] .ak-renderer-document';
  const CONFLUENCE_TITLE = '#title-text, [data-testid="title-text"], h1[data-testid="page-title"]';
  const CONFLUENCE_EXTRA = '#comments-section, [data-testid="comments-section"], section[aria-label="Comments" i], [role="region"][aria-label="Comments" i], [data-testid*="page-comments"], [data-testid*="comment-thread"], [data-testid*="comment-body"], [data-testid*="comment-content"], .page-metadata, [data-testid*="byline"], [data-testid="editor-primary-toolbar"], [role="dialog"]';
  const CONFLUENCE_EDITOR = '.wiki-content .ak-editor-content-area .ProseMirror[contenteditable="true"][role="textbox"]';
  const OMIT = 'script,style,template,noscript,svg,canvas,iframe,input,textarea,select,button,[role="button"],[role="checkbox"],[role="radio"],[role="switch"],[role="combobox"],[role="slider"],[role="spinbutton"],[role="separator"],[role="toolbar"],[role="menu"],[role="menubar"],[hidden],[inert],[aria-hidden="true"],[contenteditable]:not([contenteditable="false"]),[role="textbox"],[role="searchbox"]';
  const OFF_LIMITS = OMIT + ',nav,aside,[role="navigation"]';
  const ARTICLE_BODY = '[itemprop~="articleBody"],.post-body,.article-body,.story-body,.entry-content,.post-content,.article-content';
  const ARTICLE = 'article,[role="article"]';
  const ARTICLE_OWNER = ARTICLE + ',.post,.entry,.story,[itemtype$="Article"],[itemtype$="BlogPosting"]';
  const ARTICLE_HEADER = '.post-intro,.article-header,.entry-header,header,hgroup';
  const RELATED_STORIES = '[id^="related-" i],[id*="-related-" i],section[aria-label^="related " i],[role="region"][aria-label^="related " i],.post-preview,.article-preview,.story-card';
  const ARTICLE_MODAL = '[aria-modal="true"],dialog[open]';
  const ARTICLE_GATE = '.paywall,.regwall,[data-paywall],[data-testid*="paywall" i]';
  const MAIN = 'main,[role="main"]';
  const PAGE_BODY = '#main-content,#main,#content,.main-content,#docContent,.cms-content';
  const PAGE_BLOCK = 'p,h1,h2,h3,h4,h5,h6,blockquote,ol,ul,pre,dl,[role="paragraph"],[role="heading"]';
  const ARTICLE_STRUCTURE = [ARTICLE_BODY,ARTICLE,ARTICLE_MODAL,ARTICLE_GATE,MAIN,PAGE_BODY,'h1,input[type="password"]'].join(',');
  const ARTICLE_OMIT = OFF_LIMITS + ',' + RELATED_STORIES + ',footer,form,figure,figcaption,time,[role="feed"],[role="dialog"],[role="complementary"],[role="contentinfo"],[rel~="author"],[itemprop~="author"],[itemprop~="datePublished"],#post-meta-bar,[class*="byline" i],.author,.post-meta,.article-meta,.entry-meta,.post-author,.article-author,.author-bio,.author-box,.toc,#toc,[class*="table-of-contents" i],[aria-label*="table of contents" i],.related,.related-posts,.related-articles,.recommended,.comments,#comments,.share,.share-buttons,.social-share,.ea-block,.advertisement,.sponsored,.newsletter-signup,.paywall,.regwall,[data-paywall],[data-reply-reader-player],[data-reply-reader-controls]';
  const EDITOR = 'input,textarea,select,[contenteditable]:not([contenteditable="false"]),[role="textbox"],[role="searchbox"],[role="combobox"]';
  const BLOCK = /^(block|flow-root|list-item|table|table-row|table-cell|flex|grid)/;
  const MAX_CHARS = 64000;
  let passage = null;
  let completedRead = null;
  let captureGeneration = 0;
  let playbackState = {state:'idle'};
  let observer = null;
  let lastGmailMessage = null;
  let toolbarTarget = null;
  let toolbarChanges = null;
  let toolbarTimer = 0;
  let toolbarHeartbeat = 0;
  let announcedTarget = null;
  let offeredDesktopVisible = null;
  let waitForDesktop = 0;
  let lastAnnouncement = 0;
  let articleDiscoveryUntil = performance.now() + 10000;
  let hoverScope = null;
  const TABLE = 'table,[role="table"],[role="grid"],[role="treegrid"]';
  const PAGE_OMIT = [ARTICLE_OMIT,TABLE,
    '[role="banner"],[role="search"],[role="log"],[role="listbox"],[aria-live]:not([aria-live="off"])',
    '.sidebar,.breadcrumb,.breadcrumbs,.pagination,.footnotes,.reflist,.references,.mw-editsection,.headerlink',
    '#topnav,.code-example,pre:has(code),pre[class*="language-" i],pre[class*="lang-" i],.highlight pre,.footer,.footer-legal,#footer,.vcard,.visually-hidden,.sr-only,.card-set,.product-tile-set'].join(',');
  const CELL = 'td,th,[role="cell"],[role="gridcell"],[role="rowheader"],[role="columnheader"]';

  function dataTable(el) {
    const role = el.getAttribute('role');
    if (['table','grid','treegrid'].includes(role)) return true;
    if (el.tagName !== 'TABLE' || ['presentation','none'].includes(role)) return false;
    // HTMLTableElement.rows and row.cells describe this table, excluding nested
    // tables. Email layouts often wrap the entire message in one large cell.
    const rows = Array.from(el.rows);
    if (el.caption || el.tHead || rows.some(row => Array.from(row.cells).some(cell => cell.tagName === 'TH'))) return true;
    // Treat plain multi-row/column tables as data unless they are wrappers
    // around nested tables.
    return !el.querySelector('table') && (rows.length > 1 || rows.some(row => row.cells.length > 1));
  }

  function readingBlock(el, style = getComputedStyle(el)) {
    return BLOCK.test(style.display) || el.matches(CELL) || el.tagName === 'BR';
  }

  function mailGreetingLength(value) {
    const greeting = /^(?:hi|hello|hey|dear|greetings|good (?:morning|afternoon|evening))\b/i.exec(value);
    if (greeting) {
      const rest = value.slice(greeting[0].length);
      const address = /^(?:,? (?:team|everyone|everybody|all|there|folks|friends|[\p{Lu}][\p{L}’'-]*)(?: (?:and |& )?[\p{Lu}][\p{L}’'-]*){0,3})?(?:\s*[,!:—–.-](?:\s+|$)|$)/u.exec(rest);
      if (address) return greeting[0].length + address[0].length;
    }
    // A bare name can also be a heading or the subject of a sentence.
    // Leave inline labels such as "Security: Please bring ID" intact.
    if (/^(?:Reminder|Important|Note|Update|Action|Question|Summary|Details|Security|Date|Time|Attachments?|Today|Tomorrow|Yesterday|First|Next|Also|However|Finally|Monday|Tuesday|Wednesday|Thursday|Friday|Saturday|Sunday)\b/.test(value)) return 0;
    return /^\p{Lu}[\p{L}’'-]*(?: \p{Lu}[\p{L}’'-]*)?(?::$|[,—](?:$| +(?=(?:[Yy]ou|[Yy]our|[Cc]an you|[Cc]ould you|[Ww]ould you|[Pp]lease|[Hh]ere|[Tt]hank|[Tt]hanks|I|[Ww]e)\b)))/u.exec(value)?.[0].length || 0;
  }

  function mailOmissions(lines) {
    const values = lines.map(line => line[0]);
    const ignored = new Set();
    const postscript = /^(?:p\.?\s*s\.?(?=\s|:)|postscript\b)/i;
    const signoff = /^(?:thanks(?: again| so much)?|thank you(?: very much)?|many thanks|(?:best|kind|warm) regards|best(?: wishes)?|regards|sincerely|cheers|respectfully|blessings|all the best)[,!.\s]*$/i;
    const mobile = /^(?:sent from my (?:iphone|ipad|android|galaxy|mobile|phone|pixel|blackberry)\b|get outlook for (?:ios|android)\b|sent (?:via|from) (?:the )?(?:outlook|gmail) (?:for|on) (?:ios|android)\b)/i;
    const legal = /^(?:confidentiality (?:notice|statement|disclaimer)\b|(?:this (?:e-?mail|message)(?: and (?:any|its) attachments?)? (?:is|are|may (?:be|contain)) .{0,85}(?:confidential|intended (?:only|solely) for))|you (?:are receiving|received) this (?:e-?mail|message|newsletter) because\b|if you (?:have )?received this (?:e-?mail|message) in error\b|(?:any )?unauthorized (?:use|review|disclosure|distribution) of this (?:e-?mail|message)\b)/i;
    const utility = /^(?:unsubscribe(?: from (?:this (?:list|newsletter)|these emails|all emails))?|manage (?:your |email )?(?:preferences|subscriptions?)|update (?:your |email )?preferences|privacy policy|terms (?:of (?:service|use)|and conditions)|view (?:this (?:email|message) )?in (?:your |a )?browser|view (?:this )?email (?:in (?:your |a )?browser|online))\s*[.!]?$/i;
    const utilityLine = value => value.split(/\s*[|•·]\s*/u).every(part => utility.test(part)) ||
      /^(?:copyright\s*(?:©|\d{4})|©\s*\d{4}\b|all rights reserved[.\s]*$)/i.test(value);
    const contact = value => value.split(/\s+[|•·]\s+/u).every(part =>
      /^(?:(?:e-?mail|office|direct|mobile|cell|tel(?:ephone)?|phone|fax|web(?:site)?|[mopwef])\s*[:.]\s*)?(?:[\w.%+-]+@[\w.-]+\.[a-z]{2,}|(?:https?:\/\/|www\.)\S+|[+(\d][\d().\s+x-]{6,}\d)$/i.test(part) ||
      /^\d+\s+.{1,50}\b(?:street|avenue|boulevard|road|drive|suite|lane|st\.?|ave\.?|blvd\.?|rd\.?)\b/i.test(part) ||
      /^[\p{L} .'-]+,\s*[A-Z]{2}\s+\d{5}(?:-\d{4})?$/u.test(part));
    const identity = value => value.length < 75 && (
      /^(?:[\p{Lu}][\p{L}’'.-]*|&)(?:[\s,/|–-]+(?:[\p{Lu}][\p{L}’'.-]*|&|of|the|for|and|de|van)){0,7}$/u.test(value) ||
      (!/[.!?]\s|[!?]$/.test(value) && /\b(?:director|officer|manager|president|coordinator|specialist|assistant|founder|consultant)\b/i.test(value)));

    // Copied fields before the first sentence describe this message. A second
    // header block below the prose introduces history, even without a divider.
    const field = /^(?:from|to|cc|bcc|reply[- ]to|sender|subject|mailed-by|signed-by)\s*:/i;
    const detail = /^(?:date|sent(?: on)?|security|attachments?)\s*:/i;
    let opening = 0;
    while (opening < values.length && (utilityLine(values[opening]) || !/[\p{L}\p{N}]/u.test(values[opening])))
      ignored.add(opening++);
    // "Date: Friday" by itself can be a meeting detail.
    let headerEnd = opening, hasField = false;
    while (headerEnd < values.length && (field.test(values[headerEnd]) || detail.test(values[headerEnd]))) {
      if (field.test(values[headerEnd])) hasField = true;
      headerEnd++;
    }
    if (hasField) while (opening < headerEnd) ignored.add(opening++);
    // A quoted message has its own P.S. and signature. Stop at its header
    // before considering any postscript in the sender's own message.
    const quote = values.findIndex((value, i) =>
      /^(?:-+\s*(?:original message|forwarded message)\s*-+|begin forwarded message:|on .{3,300} wrote:)$/i.test(value) ||
      (i > opening && /^from\s*:/i.test(value) && (field.test(values[i + 1]) || detail.test(values[i + 1]) ||
        /\s(?:sent|date|to|subject)\s*:/i.test(value))));
    // Fine print can span many paragraphs after a signature. Find its start
    // before looking backwards for the sender's contact block.
    const notes = values.findIndex((v,i) => i > opening && (/^(?:(?:footnotes|endnotes)\s*:?$|[†‡]|(?:confidentiality|legal|privacy) (?:notice|statement|disclaimer)\b|disclaimer\s*:|this (?:e-?mail|message)\b.{0,100}\b(?:confidential|intended (?:only|solely) for)\b)/i.test(v) ||
      (/^\*\S/.test(v) && values.slice(Math.max(0,i-8),i).some(line => signoff.test(line) || contact(line)))));
    const end = Math.min(quote < 0 ? values.length : quote, notes < 0 ? values.length : notes);
    for (let i = end; i < values.length; i++) ignored.add(i);
    let start = opening;
    // Each P.S. starts fresh prose, including when it follows a signature block.
    for (let next = start; next <= end; next++) {
      if (next < end && !postscript.test(values[next])) continue;
      for (let i = start; i < next; i++) {
        const line = values[i];
        if (legal.test(line) || mobile.test(line) || utilityLine(line) || /^>\s?/.test(line)) ignored.add(i);
      }
      let contacts = 0, identities = 0, closing = false, first = next;
      // Infer an unmarked signature only from a cluster of contact details
      // beside a name/title, or a recognized closing. Never drop lone prose by keyword.
      for (let i = next - 1; i >= start; i--) {
        if (ignored.has(i)) continue;
        if (i > start && (/^(?:https?:\/\/|www\.)\S+$/i.test(values[i]) ||
            values[i].split(/\s*[|•·]\s*/u).every(part =>
              /^(?:follow us(?: on)?|facebook|instagram|linkedin|twitter|youtube)$/i.test(part)))) {
          ignored.add(i);
          continue;
        }
        const inline = values[i].match(/^([^,]{1,32}), (.{1,75})$/);
        if (signoff.test(values[i]) || values[i] === '--' ||
            (inline && signoff.test(inline[1]) && identity(inline[2]))) {
          closing = true;
          first = i;
          break;
        }
        // A linked domain or credential can occupy its own line in Gmail.
        if (contact(values[i]) || /^[a-z] [+\d(][\d(). x-]{6,}\d$/i.test(values[i]) ||
            /^(?:.{1,55}\s[|·]\s)?[\w.-]+\.[a-z]{2,}$/i.test(values[i])) {
          contacts++; first = i; continue;
        }
        if (contacts && /^, *[A-Z]{2,6}$/.test(values[i])) { first = i; continue; }
        if (identity(values[i]) && !postscript.test(values[i])) { identities++; first = i; continue; }
        break;
      }
      // "Send the check to:" and the address underneath are part of the request.
      const lead = values[first - 1] || '';
      const introduced = /:\s*$/.test(lead) ||
        /\b(?:call|contact|reach|e-?mail|send|ship|mail|deliver|visit|meet|write)\b.*\b(?:at|to|via|below|here|address|number)\s*[.:]?$/i.test(lead);
      const signedName = identities === 1 && /^(?:thanks|thank you)\b/i.test(lead) && /\s/.test(values[first]);
      if (!introduced && (closing && (first > start || contacts || identities) || signedName || contacts && (identities || contacts > 1)))
        for (let i = first; i < next; i++) ignored.add(i);
      start = next;
    }
    return {ignored,opening};
  }

  // Project the retained spans back to their original text nodes. Each added
  // space replaces an ellipsis, and each line break keeps the original paragraph.
  function filterNarration(original, sourceSegments, site, automatic) {
    const lines = [...original.matchAll(/[^\n]+/g)];
    const mail = automatic && site === 'gmail';
    // Match displayed addresses across inline DOM nodes. Keep the original offsets
    // for highlighting, and leave descriptive links and deliberate selections alone.
    const pauses = /(?:\.{3,}|…)+|(?:\.\s+){2,}\.(?=\s|$)|(?<!\S)[-—=_*·•]{3,}(?!\S)/gu;
    const mailUrl = /(?<![\p{L}\p{N}_@])(?:[-–—|·•] *)?[(<\[]?(?:https?:\/\/|www\.)[^\s<>]+>?/iu;
    const omissions = mail ? new RegExp(mailUrl.source + '|' + pauses.source, 'giu') : pauses;
    const {ignored,opening} = mail ? mailOmissions(lines) : {ignored:new Set(),opening:-1};
    const segments = [], snapshots = new Map();
    let text = '', cursor = 0;
    function appendField(field, sourceOffset, gap) {
      let linePos = 0;
      function keep(until) {
        const raw = field.slice(linePos, until);
        const trimmed = raw.trim();
        if (!trimmed) return;
        const from = sourceOffset + linePos + raw.indexOf(trimmed), to = from + trimmed.length;
        if (text) text += gap;
        gap = ' ';
        const base = text.length;
        text += trimmed;
        while (cursor < sourceSegments.length && sourceSegments[cursor].end <= from) cursor++;
        for (let j = cursor; j < sourceSegments.length && sourceSegments[j].at < to; j++) {
          const src = sourceSegments[j], lo = Math.max(src.at, from), hi = Math.min(src.end, to);
          segments.push({at:base + lo - from, end:base + hi - from, node:src.node, offset:src.offset + lo - src.at});
          snapshots.set(src.node, src.node.data);
        }
      }
      for (const pause of field.matchAll(omissions)) {
        keep(pause.index);
        linePos = pause.index + pause[0].length;
      }
      keep(field.length);
    }
    for (const [i, line] of lines.entries()) {
      if (ignored.has(i)) continue;
      let gap = '\n';
      const skip = i === opening ? mailGreetingLength(line[0]) : 0;
      for (const field of line[0].slice(skip).matchAll(/[^\t]+/g)) {
        if (!/[\p{L}\p{N}]/u.test(field[0])) continue;
        appendField(field[0], line.index + skip + field.index, gap);
        gap = '\t';
      }
    }
    return {text, segments, snapshots};
  }

  let lastRouteUrl, lastRoute;
  function currentRoute() {
    // Pointer movement can ask several times per frame. A same-tab navigation changes href.
    if (location.href !== lastRouteUrl) {
      lastRouteUrl = location.href;
      lastRoute = classifyReplyReaderRoute(lastRouteUrl) ?? {source:'web', draft:false};
    }
    return lastRoute;
  }

  function token() {
    if (typeof crypto.randomUUID === 'function') return crypto.randomUUID();
    // HTTP pages can use getRandomValues even when randomUUID requires HTTPS.
    const bytes = crypto.getRandomValues(new Uint8Array(16));
    bytes[6] = (bytes[6] & 0x0f) | 0x40;
    bytes[8] = (bytes[8] & 0x3f) | 0x80;
    const hex = Array.from(bytes, b => b.toString(16).padStart(2,'0')).join('');
    return [hex.slice(0,8),hex.slice(8,12),hex.slice(12,16),hex.slice(16,20),hex.slice(20)].join('-');
  }

  function rendered(el) {
    if (!el || !el.isConnected || el.closest('[hidden],[inert],[aria-hidden="true"]')) return false;
    return el.checkVisibility({ checkVisibilityCSS: true, checkOpacity: true }) &&
      [...el.getClientRects()].some(r => r.width > 0 && r.height > 0);
  }

  function onscreen(el) {
    if (!rendered(el)) return false;
    const box = el.getBoundingClientRect();
    return box.bottom > 0 && box.right > 0 && box.top < innerHeight && box.left < innerWidth;
  }

  function visibleSelectionEndpoint(el) {
    // A display:contents wrapper can own visible text without a box of its own.
    while (el && getComputedStyle(el).display === 'contents') el = el.parentElement;
    if (!rendered(el)) return false;
    const mask = getComputedStyle(el).webkitTextSecurity;
    return !mask || mask === 'none';
  }

  function uniqueRoots(elements) {
    const roots = [...new Set(elements)];
    return roots.filter(el => !roots.some(other => other !== el && other.contains(el)));
  }

  function gmailBodyOpen(body) {
    return body.matches(GMAIL_BODY) && body.closest(GMAIL_MESSAGE) && rendered(body) &&
      !body.closest(EDITOR + ',[role="dialog"],[aria-modal="true"],nav,aside,[role="navigation"]');
  }

  function gmailBodies() {
    return uniqueRoots([...document.querySelectorAll(GMAIL_BODY)].filter(gmailBodyOpen));
  }

  // The header can be a sibling of Gmail's message-ID wrapper. Bind that
  // interaction to its one expanded body, never to its position in the thread.
  function gmailIdentity(element) {
    const owner = element.closest(GMAIL_ID) || element.closest('.adn');
    return {owner, key:JSON.stringify([owner?.dataset.messageId, owner?.dataset.legacyMessageId])};
  }

  function sameGmailIdentity(element, saved) {
    const {owner,key} = gmailIdentity(element);
    return owner === saved.owner && key === saved.key;
  }

  function rememberGmailMessage(element) {
    const shell = element.closest(GMAIL_MESSAGE);
    if (!shell) return;
    const bodies = gmailBodies().filter(body => shell.contains(body));
    // A trusted press on a collapsed header can precede the body mounting.
    const body = bodies.find(body => body.contains(element)) || (bodies.length === 1 ? bodies[0] : null);
    const target = body || shell;
    lastGmailMessage = {target, url:location.href, ...gmailIdentity(target)};
    if (passage && body !== passage.roots[0]) stale();
    scheduleToolbarPresence();
  }

  function chosenGmailBody(bodies) {
    const saved = lastGmailMessage;
    if (saved && saved.url === location.href && sameGmailIdentity(saved.target, saved)) {
      const matches = bodies.filter(body => saved.target.contains(body));
      if (matches.length === 1) {
        const body = matches[0];
        if (saved.target !== body) lastGmailMessage = {target:body, url:location.href, ...gmailIdentity(body)};
        return body;
      }
    }
    lastGmailMessage = null;
    return bodies.length === 1 ? bodies[0] : null;
  }

  function jiraDescriptions() {
    const dialogs = [...document.querySelectorAll('[role="dialog"],[aria-modal="true"]')].filter(rendered);
    const container = dialogs.at(-1) || document;
    let fields = uniqueRoots([...container.querySelectorAll(JIRA_DESCRIPTION)].filter(rendered));
    // Alternate issue layouts expose a Description heading followed by a rich-text renderer.
    if (!fields.length && (/\/browse\/[a-z][\w]*-\d+/i.test(location.pathname) ||
        /[?&](selectedIssue|issueKey)=[a-z][\w]*-\d+/i.test(location.search))) {
      const headings = [...container.querySelectorAll('h2,h3,h4,[role="heading"]')]
        .filter(el => el.textContent.trim() === 'Description' && rendered(el));
      if (headings.length === 1) {
        const heading = headings[0];
        for (let p = heading.parentElement, i = 0; p && i < 3; p = p.parentElement, i++) {
          const candidates = [...p.querySelectorAll(JIRA_CONTENT)].filter(el => rendered(el) &&
            (heading.compareDocumentPosition(el) & Node.DOCUMENT_POSITION_FOLLOWING));
          if (candidates.length) {
            if (candidates.length === 1 && !candidates[0].closest(JIRA_COMMENT)) fields = candidates;
            break;
          }
        }
      }
    }
    return uniqueRoots(fields.flatMap(field => {
      const inner = uniqueRoots([...field.querySelectorAll(JIRA_CONTENT)].filter(rendered));
      return inner.length ? inner : [field];
    }));
  }

  function confluenceDraft() {
    const editors = [...document.querySelectorAll(CONFLUENCE_EDITOR)].filter(el =>
      rendered(el) && el.closest('main,[role="main"]') && !el.closest(CONFLUENCE_EXTRA + ',nav,aside'));
    return editors.length === 1 ? editors[0] : null;
  }

  function confluenceRoots() {
    const eligible = el => rendered(el) && !el.closest(OFF_LIMITS + ',' + CONFLUENCE_EXTRA);
    const candidates = [...document.querySelectorAll(CONFLUENCE_BODY)].filter(eligible);
    // A renderer can itself contain nested renderers for individual macros.
    const renderers = candidates.filter(el => el.matches('.ak-renderer-document') &&
      !el.closest('.wiki-content,[data-testid="page-content"]'));
    const namedBodies = candidates.filter(el => el.matches('.wiki-content,[data-testid="page-content"]'));
    const bodies = uniqueRoots(namedBodies.length ? namedBodies : renderers.length ? renderers : candidates);
    if (bodies.length !== 1) return [];
    const body = bodies[0];
    const titles = uniqueRoots([...document.querySelectorAll(CONFLUENCE_TITLE)].filter(el =>
      eligible(el) && !body.contains(el) && !el.contains(body) &&
      (el.compareDocumentPosition(body) & Node.DOCUMENT_POSITION_FOLLOWING)));
    return titles.length === 1 ? [titles[0], body] : [body];
  }

  // Work in the displayed document, so every narrated word retains a real text
  // node for highlighting. An overflow-hidden preview can lay out an entire
  // story below its cutoff; getClientRects alone doesn't establish visibility.
  const unbounded = {top:-Infinity,bottom:Infinity,left:-Infinity,right:Infinity,hidden:false};
  function articleLimits(el, layout) {
    if (!el) return unbounded;
    if (layout.has(el)) return layout.get(el);
    const parent = articleLimits(el.parentElement,layout);
    const style = getComputedStyle(el);
    const hidden = parent.hidden || style.contentVisibility === 'hidden' || /blur\((?!0px\))/.test(style.filter) ||
      style.clipPath === 'inset(50%)' || style.clip === 'rect(0px, 0px, 0px, 0px)';
    const child = el !== document.body && el !== document.documentElement;
    const clipY = child && /^(hidden|clip)$/.test(style.overflowY) && el.scrollHeight > el.clientHeight + 1;
    const clipX = child && /^(hidden|clip)$/.test(style.overflowX) && el.scrollWidth > el.clientWidth + 1;
    let limits = parent;
    if (hidden !== parent.hidden || clipY || clipX) {
      const rect = el.getBoundingClientRect();
      limits = {hidden, top:clipY ? Math.max(parent.top,rect.top + el.clientTop) : parent.top,
        bottom:clipY ? Math.min(parent.bottom,rect.top + el.clientTop + el.clientHeight) : parent.bottom,
        left:clipX ? Math.max(parent.left,rect.left + el.clientLeft) : parent.left,
        right:clipX ? Math.min(parent.right,rect.left + el.clientLeft + el.clientWidth) : parent.right};
    }
    layout.set(el,limits);
    return limits;
  }

  function articleVisible(node, layout) {
    const isText = node.nodeType === Node.TEXT_NODE;
    const el = isText ? node.parentElement : node;
    const limits = articleLimits(el,layout);
    if (limits.hidden || (!isText && !rendered(el))) return false;
    if (limits === unbounded) return true;
    let geometry = el;
    if (isText) {
      geometry = document.createRange();
      geometry.selectNodeContents(node);
    }
    const rect = geometry.getBoundingClientRect();
    return rect.top >= limits.top - 1 && rect.bottom <= limits.bottom + 1 &&
      rect.left >= limits.left - 1 && rect.right <= limits.right + 1;
  }

  function titleBelongsToBody(title,body) {
    if (body.contains(title)) return true;
    if (!(title.compareDocumentPosition(body) & Node.DOCUMENT_POSITION_FOLLOWING)) return false;
    const owner = title.closest(ARTICLE_OWNER), bodyOwner = body.closest(ARTICLE_OWNER);
    if (owner && bodyOwner) {
      if (owner === bodyOwner) return true;
      if (!owner.contains(bodyOwner) && !bodyOwner.contains(owner)) return false;
    }
    const intro = title.closest(ARTICLE_HEADER) || title;
    return intro.parentElement === body.parentElement;
  }

  function isStoryTeaser(el) {
    const label = el.querySelector('h2,h3');
    return label && (label.closest('a[href]') || label.querySelector('a[href]')) &&
      !el.querySelector('h1,table,blockquote,' + ARTICLE_BODY) && el.querySelectorAll('p').length <= 1;
  }

  function blockingPrompt() {
    return [...document.querySelectorAll(ARTICLE_MODAL + ',' + ARTICLE_GATE)].find(el => {
      if (!rendered(el)) return false;
      if (el.matches(ARTICLE_MODAL)) return true;
      const rect = el.getBoundingClientRect();
      return /^(fixed|sticky)$/.test(getComputedStyle(el).position) &&
        rect.width >= innerWidth / 2 && rect.height >= innerHeight / 3 && onscreen(el);
    });
  }

  function webPageAvailable() {
    let focused = document.activeElement;
    while (focused?.shadowRoot?.activeElement) focused = focused.shadowRoot.activeElement;
    return !currentRoute().selectionOnly && document.designMode !== 'on' && !focused?.closest(EDITOR) &&
      ![...document.querySelectorAll('input[type="password"]')].some(rendered);
  }

  function linkedHeadline(el) {
    // A documentation heading often links to its own fragment. News cards
    // instead send the reader to a different story.
    const link = el.closest('a[href]') || el.querySelector('a[href]');
    return link && !link.getAttribute('href').startsWith('#') &&
      link.href.split('#')[0] !== location.href.split('#')[0] &&
      (link.contains(el) || link.innerText.trim() === el.innerText.trim());
  }

  function endMatter(el, text) {
    if (el.matches('h2,h3,h4,[role="heading"],p.rubric'))
      return /^(?:external links|footnotes|further reading|references|related articles|was this (?:page )?helpful\?|see also|help improve MDN)$/i.test(text);
    return text.length < 100 && /^(?:last (?:revised|updated|modified)|this page was last modified)\b/i.test(text);
  }

  function plainPageBlock(el) {
    // The same leaf-block test applies to full-page discovery and paragraph
    // Play when the page contains several independent stories.
    return el.matches('div,section') &&
      [...el.childNodes].some(n => n.nodeType === Node.TEXT_NODE && /\S/.test(n.data)) &&
      !el.querySelector(PAGE_BLOCK + ',div,section,' + TABLE);
  }

  // Ordinary documentation and help pages often have no <article> or headline.
  // Require one continuous body of prose. Keep the actual nodes so that toolbar
  // identity, paragraph offsets, validation and highlights use the same source.
  function pageRoots(scope) {
    if (!scope || scope.closest(PAGE_OMIT) || blockingPrompt()) return [];
    const candidates = scope.querySelectorAll(PAGE_BLOCK + ',div,section');
    // Bound passive discovery on large books, feeds and application shells.
    if (candidates.length > 2400) return [];
    const blocks = [], layout = new Map();
    let prose = 0, size = 0, titles = 0, linkedHeadings = 0;
    for (const el of candidates) {
      if (blocks.at(-1)?.contains(el)) continue;
      // Div-based paragraphs must own text directly and have no child blocks.
      const plain = el.matches('div,section') && !el.matches('[role="paragraph"],[role="heading"]');
      if (plain && !plainPageBlock(el)) continue;
      const heading = el.matches('h1,h2,h3,h4,h5,h6,[role="heading"]');
      if (el.closest(PAGE_OMIT) || (!heading && el.closest('header')) || !articleVisible(el,layout)) continue;
      const text = el.innerText.trim();
      if (!text) continue;
      if (endMatter(el,text)) break;
      if (el.matches('h1')) {
        if (++titles > 1) return [];
        // Discard global offers or navigation before the page title.
        blocks.length = prose = size = 0;
      }
      if (heading && linkedHeadline(el) && ++linkedHeadings > 1) return [];
      const links = heading ? [] : [...el.querySelectorAll('a[href]')];
      if (el.closest('a[href]') || (links.length &&
          links.map(a => a.innerText.trim()).join('').replace(/\s/g,'') === text.replace(/\s/g,''))) continue;
      if (plain && text.length < 24) continue;
      if (!heading && (!el.matches('pre') || document.contentType === 'text/plain') &&
          !el.querySelector(EDITOR + ',[role="button"],button')) prose += text.length;
      size += text.length + 1;
      if (size > MAX_CHARS || blocks.length >= 640) return [];
      blocks.push(el);
    }
    return prose >= 75 || (titles === 1 && prose >= 30) ? blocks : [];
  }

  function articleRoots() {
    if (!webPageAvailable()) return [];
    const mains = [...document.querySelectorAll(MAIN)].filter(rendered);
    if (mains.length > 16 || uniqueRoots(mains).length > 1) return [];
    const primary = mains[0] || document.querySelector('#main-content') || document;
    const eligible = el => !el.closest(ARTICLE_OMIT) && rendered(el);
    const namedBodies = primary.matches?.(ARTICLE_BODY) ? [primary] : primary.querySelectorAll(ARTICLE_BODY);
    if (namedBodies.length > 64) return []; // A long listing of post excerpts.
    const bodies = [...namedBodies].filter(eligible);
    // Establish a positive title/body match before discounting generic linked
    // teaser cards. On a feed, two independent stories still end discovery.
    const pageTitles = bodies.length ? [...primary.querySelectorAll('h1')].filter(eligible) : [];
    const editorialTitle = pageTitles.length === 1 && bodies.some(body => titleBelongsToBody(pageTitles[0],body)) ?
      pageTitles[0] : null;
    let story = primary.matches?.(ARTICLE) && eligible(primary) ? primary : null;
    for (const candidate of primary.querySelectorAll(ARTICLE)) {
      if (story?.contains(candidate) || !eligible(candidate)) continue;
      if (editorialTitle && !candidate.contains(editorialTitle) &&
          !bodies.some(body => candidate.contains(body) && titleBelongsToBody(editorialTitle,body))) {
        if (bodies.some(body => body.contains(candidate) && titleBelongsToBody(editorialTitle,body))) continue;
        if (isStoryTeaser(candidate)) continue;
        return [];
      }
      if (story) return []; // An independent second story identifies a feed.
      story = candidate;
    }
    const markedMain = primary !== document && document.querySelector('meta[property="og:type" i][content="article" i]');
    if (!story && !bodies.length && !markedMain) {
      if (primary !== document) return pageRoots(primary);
      const regions = [...document.querySelectorAll(PAGE_BODY)].filter(rendered);
      if (regions.length > 16 || uniqueRoots(regions).length > 1) return [];
      // A fragment named #content may be just one section of a much longer
      // reference book. Do not advertise that section as the whole document.
      if (regions.length && document.querySelectorAll('p').length > 640) return [];
      return pageRoots(regions[0] || document.body);
    }
    const scope = story || primary;
    const titles = editorialTitle ? [editorialTitle] : [...scope.querySelectorAll('h1,[itemprop~="headline"]')].filter(el =>
      (!story || el.closest(ARTICLE) === story) && eligible(el));
    // Some publications put the headline immediately before <article>.
    if (!titles.length && scope !== primary) titles.push(...[...primary.querySelectorAll('h1')].filter(eligible));
    const headings = uniqueRoots(titles);
    if (!headings.length && !bodies.length && !isStoryTeaser(scope)) {
      if (story && [...primary.querySelectorAll('p')].some(p => !story.contains(p) && eligible(p))) return [];
      return pageRoots(scope);
    }
    if (headings.length !== 1) return [];
    const title = headings[0];
    const candidates = bodies.length ? bodies.filter(el => scope.contains(el) && (!story || el.closest(ARTICLE) === story)) : [scope];
    if (!candidates.some(body => titleBelongsToBody(title,body))) return [];
    const layout = new Map();
    if (!articleVisible(title,layout) || title.closest('a[href]')) return [];
    const header = title.closest(ARTICLE_HEADER);
    const intro = header || title.parentElement;
    const sibling = title.nextElementSibling;
    const simpleDeck = header && sibling?.matches('p') && !sibling.querySelector('time,[rel~="author"]') &&
      !/^(?:by\s|updated\b|published\b|\d)/i.test(sibling.innerText.trim()) && sibling;
    const deck = intro.querySelector('[itemprop~="alternativeHeadline"],.subtitle,.subheadline,.dek,.deck,.standfirst,.subheading') || simpleDeck;
    const lead = [title];
    if (deck && !title.contains(deck) && !deck.contains(title) && eligible(deck) && articleVisible(deck,layout)) lead.push(deck);

    const modal = blockingPrompt();
    if (modal) {
      // Every's public access prompt has a full-screen backdrop and a bottom
      // sheet. Only the intro painted above the visible sheet is available.
      const gate = modal.querySelector('#ai-level-regwall-title');
      if (!gate || !rendered(gate)) return [];
      const top = gate.getBoundingClientRect().top;
      return lead.filter(el => onscreen(el) && el.getBoundingClientRect().bottom <= top);
    }
    let content = null;
    for (const body of uniqueRoots(candidates)) {
      const blocks = [];
      const semanticOwner = body.closest?.(ARTICLE) || null;
      let prose = 0, linkedHeadings = 0, size = lead.reduce((sum,el) => sum + el.innerText.length + 1,0);
      for (const el of body.querySelectorAll('p,h2,h3,h4,h5,h6,blockquote,ol,ul,table,[role="table"],pre,dl')) {
        if (blocks.length > 640) return [];
        if (el.closest(ARTICLE) !== semanticOwner || lead.some(root => root === el || root.contains(el)) ||
            el.closest(PAGE_OMIT + ',header') ||
            (blocks.length && blocks.at(-1).contains(el)) || !articleVisible(el,layout)) continue;
        if (el.matches('h2,h3,h4,h5,h6') && linkedHeadline(el) && ++linkedHeadings > 1) return [];
        if (el.matches('p,ul,ol') && el.querySelector('a') && ![...el.childNodes].some(node =>
          node.nodeType === Node.TEXT_NODE && /[\p{L}\p{N}]/u.test(node.data)) &&
          el.innerText.trim() === [...el.querySelectorAll('a')].map(a => a.innerText.trim()).join('\n')) continue;
        const text = el.innerText.trim();
        if (prose && endMatter(el,text)) break;
        if (!text || /^(?:was this newsletter forwarded to you\?|subscribe to (?:our|this) newsletter\b|sign (?:in|up) to (?:read|continue)\b)/i.test(text)) continue;
        size += text.length + 1;
        if (size > MAX_CHARS) return [];
        if (el.matches('p,blockquote')) prose += text.length;
        blocks.push(el);
      }
      if (prose < 75 || !blocks.length) continue;
      if (content || !titleBelongsToBody(title,body)) return []; // Competing story bodies on a feed.
      content = blocks;
    }
    return content ? [...lead, ...content] : [];
  }

  function articleStructureChanged(records) {
    return records.some(record => {
      if (record.type === 'attributes') return record.target.matches(ARTICLE_STRUCTURE);
      if (record.type !== 'childList') return false;
      return [...record.addedNodes,...record.removedNodes].some(node => node.nodeType === Node.ELEMENT_NODE &&
        (node.matches(ARTICLE_STRUCTURE) || node.querySelector(ARTICLE_STRUCTURE)));
    });
  }

  function standaloneParagraph(block) {
    return webPageAvailable() && !blockingPrompt() && !block.closest(PAGE_OMIT + ',header') &&
      articleVisible(block,new Map()) ? block : null;
  }

  function articleStillVisible(read) {
    const allowed = new Set(read.singleParagraph ? [standaloneParagraph(read.roots[0])] : articleRoots()), layout = new Map();
    return read.roots.every(root => allowed.has(root)) &&
      [...read.snapshots.keys()].every(node => node.isConnected && !node.parentElement.closest(PAGE_OMIT) &&
        visibleSelectionEndpoint(node.parentElement) && articleVisible(node,layout));
  }

  function choosePassage(selection) {
    const {source:site, draft} = currentRoute();
    const hasSelection = !!selection && selection.rangeCount === 1 && !selection.isCollapsed;
    if (selection?.rangeCount > 1) throw Error('Select one continuous passage.');
    const range = hasSelection ? selection.getRangeAt(0).cloneRange() : null;
    const active = document.activeElement;
    let focused = active;
    while (focused?.shadowRoot?.activeElement) focused = focused.shadowRoot.activeElement;
    const editor = draft ? confluenceDraft() : null;
    const focusedField = focused?.closest(EDITOR);
    if (site === 'docs') {
      const root = globalThis.__replyReaderGoogleDocs?.readyRoot();
      if (!root || focusedField || (focused?.matches('iframe') &&
          !focused.matches('.docs-texteventtarget-iframe')))
        throw Error('Click inside the Google document you want to read.');
      if (range) throw Error('This Google Docs selection could not be located on the page. Clear it or use the paragraph Play button.');
      return {roots:[root],range:null,mode:'document'};
    }
    if (document.designMode === 'on' || (focusedField && focusedField !== editor) || (draft && focused?.matches('iframe')))
      throw Error('Click inside the document or passage you want to read.');
    if (editor && (!range || [range.startContainer, range.endContainer].every(node => editor.contains(node)))) {
      if (range) for (const node of [range.startContainer, range.endContainer]) {
        const el = node.nodeType === Node.ELEMENT_NODE ? node : node.parentElement;
        if (el.closest(EDITOR) !== editor || el.closest(CONFLUENCE_EXTRA) || el.closest(OMIT) !== editor || !visibleSelectionEndpoint(el))
          throw Error('Select visible text in the Confluence document body.');
      }
      return { roots: [editor], range, editor, mode: range ? 'selection' : 'page' };
    }
    if (draft) throw Error('Click or select text inside the Confluence draft body.');
    if (site === 'confluence' && !range) {
      const roots = confluenceRoots();
      if (!roots.length) throw Error('Open a Confluence page, or select the passage you want to read.');
      return {roots, range, mode:'page'};
    }
    if (site === 'gmail') {
      const bodies = gmailBodies();
      if (range) {
        const body = bodies.find(el => el.contains(range.commonAncestorContainer));
        if (!body || [range.startContainer,range.endContainer].some(node => {
          const el = node.nodeType === Node.ELEMENT_NODE ? node : node.parentElement;
          return el.closest(EDITOR) || !visibleSelectionEndpoint(el);
        })) throw Error('Select text inside just one expanded email message.');
        return { roots:[body], range, mode: 'selection' };
      }
      const body = chosenGmailBody(bodies);
      if (!body && bodies.length > 1) throw Error('Click inside the email you want to read, then press Read.');
      if (!body) throw Error('Open or expand the email you want to read.');
      return { roots: [body], range, mode: 'message' };
    }
    if (site === 'jira') {
      const descriptions = jiraDescriptions();
      if (range) {
        const roots = uniqueRoots([...descriptions, ...document.querySelectorAll(JIRA_COMMENT + ',.ak-renderer-document')])
          .filter(el => rendered(el) && range.intersectsNode(el));
        if (!roots.length) throw Error('Select text inside an issue description or comment.');
        return { roots, range, mode: 'selection' };
      }
      if (descriptions.length !== 1) throw Error('Open one issue with a description, or select a comment.');
      return { roots: descriptions, range, mode: 'description' };
    }
    if (!range || range.collapsed) {
      const roots = articleRoots();
      if (roots.length) return {roots,range:null,mode:'article'};
      throw Error('Select the passage you want to read on this page.');
    }
    for (const node of [range.startContainer,range.endContainer]) {
      const element = node.nodeType === Node.ELEMENT_NODE ? node : node.parentElement;
      if (!element || element.getRootNode() !== document || element.closest(EDITOR) || !visibleSelectionEndpoint(element))
        throw Error('Select text on the page outside editable fields.');
    }
    const common = range.commonAncestorContainer;
    const root = common.nodeType === Node.TEXT_NODE ? common.parentElement : common;
    if (!(root instanceof Element) || root.closest(OMIT))
      throw Error('Select visible page text outside controls.');
    return { roots: [root], range, mode: 'selection', selectedWebText: true };
  }

  function readingScope(el) {
    const {source:site, draft} = currentRoute();
    if (site === 'docs' || !(el instanceof Element) || !el.isConnected) return null;
    if (site === 'web') {
      if (!toolbarTarget) {
        if (currentRoute().selectionOnly || el.closest(PAGE_OMIT + ',header')) return null;
        const semantic = el.closest('p,li,dd,blockquote,pre,[role="paragraph"]');
        if (semantic) return semantic;
        const plain = el.closest('div,section');
        return plain && plainPageBlock(plain) && plain.innerText.trim().length >= 24 ? plain : null;
      }
      if (toolbarTarget.source !== 'article' || toolbarTarget.url !== location.href || el.closest(PAGE_OMIT)) return null;
      // Pointer movement uses the last identified target, never a new page scan.
      for (let node = el; node; node = node.parentElement)
        if (toolbarTarget.articleBlocks.has(node)) return node;
      return null;
    }
    if (site === 'confluence') {
      // Keep ordinary caret placement, selections and clicks available in the editor.
      if (draft || el.closest(OFF_LIMITS + ',' + CONFLUENCE_EXTRA)) return null;
      return confluenceRoots().find(root => root.contains(el)) || null;
    }
    if (site === 'gmail') {
      const body = el.closest(GMAIL_BODY);
      return body && !el.closest(GMAIL_EXTRAS) && gmailBodyOpen(body) ? body : null;
    }
    const field = el.closest(JIRA_DESCRIPTION);
    if (field) {
      const content = el.closest(JIRA_CONTENT);
      if (content && field.contains(content)) return rendered(content) ? content : null;
      return !field.querySelector(JIRA_CONTENT) && rendered(field) ? field : null;
    }
    const renderer = el.closest(JIRA_CONTENT);
    if (renderer && site === 'jira') {
      const descriptions = jiraDescriptions();
      if (descriptions.length === 1 && descriptions[0].contains(renderer)) return descriptions[0];
    }
    return null;
  }

  function eligibleParagraph(el) {
    const scope = readingScope(el);
    if (!scope || el.closest('a,button,input,select,textarea,[role="button"],[role="textbox"],[contenteditable]:not([contenteditable="false"]),[hidden],[inert],[aria-hidden="true"]')) return null;
    for (let p = el; p && scope.contains(p); p = p.parentElement) {
      if (readingBlock(p) && rendered(p) && p.textContent.trim()) return p;
    }
    return null;
  }

  function retainsLineBreaks(node) {
    return /^(pre|break-spaces)/.test(getComputedStyle(node.parentElement).whiteSpace);
  }

  // A single Gmail DIV can hold several paragraphs separated by BRs. Find the first
  // text on the hovered line group without changing the user's caret or selection.
  function paragraphAnchor(block, node, offset) {
    if (!block || node?.nodeType !== Node.TEXT_NODE || !block.contains(node)) return null;
    let anchor = null, at = node;
    const walker = document.createTreeWalker(block, NodeFilter.SHOW_ELEMENT | NodeFilter.SHOW_TEXT, {
      acceptNode(el) {
        if (el.nodeType === Node.ELEMENT_NODE &&
            (el.matches(OFF_LIMITS) || el.matches(GMAIL_EXTRAS) || getComputedStyle(el).display === 'none'))
          return NodeFilter.FILTER_REJECT;
        return NodeFilter.FILTER_ACCEPT;
      }
    });
    walker.currentNode = node;
    while (at && at !== block) {
      if (at.nodeType === Node.ELEMENT_NODE) {
        if (readingBlock(at)) break;
      } else {
        // TreeWalker visits the last text inside a preceding sibling block before the block.
        let parent = at.parentElement;
        while (parent && parent !== block && !readingBlock(parent)) parent = parent.parentElement;
        if (parent !== block) break;
        const limit = at === node ? Math.max(0, Math.min(at.length, offset)) : at.length;
        const lineBreak = retainsLineBreaks(at) ? at.data.lastIndexOf('\n', limit - 1) : -1;
        const start = lineBreak + 1;
        const firstWord = at.data.slice(start).search(/\S/u);
        if (firstWord >= 0) anchor = { node: at, offset: start + firstWord };
        if (lineBreak >= 0) break;
      }
      at = walker.previousNode();
    }
    // A greeting can share a paragraph with prose and use a separate styled
    // span. Anchor Play to the first retained word in this visual paragraph.
    if (anchor && currentRoute().source === 'gmail' && !readableHover(block,anchor.node,anchor.offset)) {
      walker.currentNode = anchor.node;
      for (let part = anchor.node; part; part = walker.nextNode()) {
        const min = part === anchor.node ? anchor.offset : 0;
        const word = hoverScope?.byNode.get(part)?.find(([from]) => from >= min);
        if (word) return {node:part,offset:word[0]};
        if (part === node) break;
      }
    }
    return anchor;
  }

  function extract(chosen, site) {
    const { roots, range, editor, selectedWebText } = chosen;
    const omit = site === 'article' ? PAGE_OMIT : selectedWebText || site === 'web' ? OMIT :
      site === 'confluence' ? OFF_LIMITS + ',' + CONFLUENCE_EXTRA : OFF_LIMITS;
    const segments = [];
    const articleLayout = site === 'article' ? new Map() : null;
    let text = '', gap = '';
    function space(line = false) { if (line || !gap) gap = line ? '\n' : ' '; }
    // A selection inside one marked signature/quotation is deliberate. A selection extending
    // out of that element excludes it, as does the default "read this email" action.
    const container = range?.commonAncestorContainer;
    const selectedExtra = site === 'gmail' && container &&
      (container.parentElement && (container.nodeType === Node.ELEMENT_NODE ? container : container.parentElement).closest(GMAIL_EXTRAS));
    function visit(node, root) {
      if (range && !range.intersectsNode(node)) return;
      if (node.nodeType === Node.TEXT_NODE) {
        if (articleLayout && !articleVisible(node,articleLayout)) return;
        let start = range?.startContainer === node ? range.startOffset : 0;
        const end = range?.endContainer === node ? range.endOffset : node.length;
        const raw = node.data;
        for (const part of raw.slice(start, end).matchAll(/\s+|\S+/gu)) {
          const chunk = part[0];
          if (/^\s/u.test(chunk)) { space(chunk.includes('\n') && retainsLineBreaks(node)); continue; }
          if (text && gap) text += gap;
          gap = '';
          const offset = start + part.index;
          segments.push({ at: text.length, end: text.length + chunk.length, node, offset });
          text += chunk;
          if (text.length > MAX_CHARS * 8) throw Error('That passage is too long. Select a shorter excerpt.');
        }
        return;
      }
      if (node.nodeType !== Node.ELEMENT_NODE) return;
      const el = node;
      if ((el !== editor && el.matches(omit)) || (articleLayout && el !== root && el.matches(ARTICLE)) ||
          (site === 'gmail' && el.matches(GMAIL_EXTRAS) &&
          el !== selectedExtra && !el.contains(selectedExtra || null))) { space(); return; }
      if (el.matches(TABLE) && dataTable(el)) { space(true); return; }
      if (site === 'jira' && el !== root && (el.matches('[role="heading"],h1,h2,h3,h4') &&
          el.textContent.trim() === 'Description' && roots.includes(el.closest(JIRA_DESCRIPTION)))) return;
      const style = getComputedStyle(el);
      if (style.display === 'none' || style.visibility !== 'visible' || style.opacity === '0' ||
          (style.webkitTextSecurity && style.webkitTextSecurity !== 'none') || style.contentVisibility === 'hidden' ||
          style.clipPath === 'inset(50%)' || style.clip === 'rect(0px, 0px, 0px, 0px)') return;
      const block = readingBlock(el, style);
      if (block) space(true);
      for (const child of el.childNodes) visit(child, root);
      if (block) space(true);
    }
    for (const root of roots) {
      const ancestors = root === editor ? root.parentElement : root;
      if (ancestors?.closest(site === 'confluence' || site === 'web' || site === 'article' ? omit :
          'input,textarea,[hidden],[aria-hidden="true"],[contenteditable]:not([contenteditable="false"]),[role="textbox"],nav,aside')) continue;
      space(true);
      // A generic selection may have its common ancestor inside a table.
      // Gmail/Jira start inside their own message/issue, even if the app wraps it in a grid.
      if (site === 'web' || site === 'article' || selectedWebText) {
        let ancestor = root.parentElement?.closest(TABLE);
        while (ancestor && !dataTable(ancestor)) ancestor = ancestor.parentElement?.closest(TABLE);
        if (ancestor) continue;
      }
      visit(root, root);
    }
    const result = filterNarration(text, segments, site, !range);
    if (result.text.length > MAX_CHARS) throw Error('That passage is too long. Select a shorter excerpt.');
    if (!result.text || (site === 'jira' && !range && /^(?:add (?:a )?description[.\s…]*|none)$/i.test(result.text)))
      throw Error('There is no readable text in that passage.');
    return result;
  }

  // Only ask about the exact hovered glyph after it is close enough to show
  // Play. Cache offsets, never page text; invalidate when this body changes.
  function readableHover(block, node, offset) {
    const scope = readingScope(block);
    if (!scope || node?.nodeType !== Node.TEXT_NODE) return false;
    if (hoverScope?.scope !== scope || hoverScope.observer.takeRecords().length) {
      hoverScope?.observer.disconnect();
      hoverScope = null;
      if (currentRoute().source === 'web' && !toolbarTarget && !standaloneParagraph(scope)) return false;
      const byNode = new WeakMap();
      try {
        const result = extract({roots:[scope], range:null}, currentRoute().source === 'web' ? 'article' : currentRoute().source);
        for (const part of result.segments) {
          if (!byNode.has(part.node)) byNode.set(part.node, []);
          byNode.get(part.node).push([part.offset, part.offset + part.end - part.at]);
        }
      } catch {} // A fully omitted or unavailable passage has no hover controls.
      const observer = new MutationObserver(() => {
        observer.disconnect();
        if (hoverScope?.observer === observer) hoverScope = null;
      });
      observer.observe(scope, {subtree:true, childList:true, characterData:true, attributes:true});
      hoverScope = {scope, byNode, observer};
    }
    return hoverScope.byNode.get(node)?.some(([start,end]) => start <= offset && offset < end) || false;
  }

  function clearMarks() {
    clearRectPaint();
    CSS.highlights.delete(WORD);
    CSS.highlights.delete(SENTENCE);
    document.documentElement.removeAttribute(DRAFT_SELECTION_MARK);
  }

  function sameSelection(a, b) {
    return a && b && a.startContainer === b.startContainer && a.endContainer === b.endContainer &&
      a.startOffset === b.startOffset && a.endOffset === b.endOffset;
  }

  function playerState() {
    return {...playbackState, ready:Boolean(announcedTarget), target:announcedTarget,
      source:passage?.source || toolbarTarget?.source || currentRoute().source,
      renderedOnly:Boolean(passage?.docs?.partial), session:passage?.session || null, desktopPlayerVisible:desktopPlayerVisible()};
  }

  function desktopPlayerVisible() {
    return passage?.desktopPlayerVisible ?? offeredDesktopVisible ?? Boolean(waitForDesktop && !passage);
  }

  function updatePlayerVisibility() {
    globalThis.__replyReaderPagePlayer?.update({desktopPlayerVisible:desktopPlayerVisible()});
  }

  function updatePlayer() {
    globalThis.__replyReaderPagePlayer?.update(playerState());
  }

  // Keep a live anchor beside the final spoken line for the page's contextual
  // Replay button. The desktop Read button continues to mean "read what's ready".
  function replayAnchor() {
    const index = passage.playerOffset ?? passage.startOffset ?? 0;
    const docs = passage.docs;
    const range = docs ? null : domRanges(index,index + 1)?.[0];
    const surface = docs?.root || range?.startContainer.parentElement;
    if (!surface) return null;
    const block = surface.closest('p,li,td,th,blockquote,[role="paragraph"]') || surface;
    return () => {
      if (!surface.isConnected) return null;
      const word = docs ? docs.rects(index,index+1)[0] : range.getBoundingClientRect();
      const clip = viewportClip(surface,docs?.clip());
      if (!word?.width || !word.height || word.bottom <= clip.top || word.top >= clip.bottom ||
          word.right <= clip.left || word.left >= clip.right) return null;
      const bounds = block.getBoundingClientRect();
      return {left:Math.max(2,Math.min(innerWidth-30,bounds.left >= 33 ? bounds.left-32 : clip.right-30)),
        top:Math.max(2,Math.min(innerHeight-30,(word.top+word.bottom)/2-14))};
    };
  }

  function finish(restore = true, ended = false) {
    captureGeneration++;
    clearMarks();
    observer?.disconnect();
    observer = null;
    if (restore && passage?.removedSelection && !passage.userChangedSelection && document.getSelection()?.isCollapsed &&
        passage.url === location.href && passage.range.startContainer.isConnected && passage.range.endContainer.isConnected) {
      document.getSelection().removeAllRanges();
      document.getSelection().addRange(passage.range);
    }
    const previous = passage;
    const anchor = ended && previous?.initialTarget ? replayAnchor() : null;
    previous?.docs?.clear?.();
    passage = null;
    completedRead = null;
    if (ended && previous?.initialTarget) {
      const start = previous.initialTarget, current = currentToolbarTarget();
      if (current && previous.url === current.url && start.url === current.url && start.mode === current.mode &&
          previous.mode === current.mode && previous.roots.length === current.roots.length &&
          previous.roots.every((root,i) => root === current.roots[i] && root === start.roots[i]) &&
          start.owners.every((owner,i) => owner === current.owners[i] && start.keys[i] === current.keys[i]) &&
          (!previous.range || (current.range && start.range && sameSelection(previous.range,current.range) &&
            sameSelection(start.range,current.range)))) {
        // Kept only in this document. Re-extraction must still match exactly, including in a virtualized editor.
        completedRead = {target:current.target, text:previous.text, offset:previous.startOffset || 0, anchor};
      }
    }
    playbackState = completedRead ? {state:'ended',replayTarget:completedRead.target} : {state:'idle'};
    updatePlayer();
  }

  function stale() {
    const session = passage?.session;
    finish(false);
    if (session && globalThis.chrome?.runtime?.id) {
      chrome.runtime.sendMessage({ type: 'rr.stale', session }).catch(() => {});
    }
  }

  async function beginDocs(chosen, anchor) {
    const generation = ++captureGeneration, url = location.href;
    completedRead = null;
    const initialTarget = currentToolbarTarget();
    const doc = await globalThis.__replyReaderGoogleDocs.capture();
    if (generation !== captureGeneration || url !== location.href || !chosen.roots[0].isConnected) {
      doc?.clear?.();
      return {ok:false,reason:'The Google document changed. Press Read again.'};
    }
    if (!doc?.ok || !doc.text?.trim() || doc.text.length > MAX_CHARS) {
      doc?.clear?.();
      return {ok:false,reason:doc?.reason || (doc?.text?.length > MAX_CHARS ? 'This document is too long for one read.' : 'No readable Google Docs text is available.')};
    }
    const offset = anchor ? doc.offsetForAnchor?.(anchor) : 0;
    if (!Number.isInteger(offset) || offset < 0 || offset >= doc.text.length) { doc.clear?.(); return {ok:false,reason:'This paragraph moved. Try Play again.'}; }
    passage = {...chosen,docs:doc,text:doc.text,session:token(),url,playing:false,playerOffset:offset,startOffset:offset,initialTarget};
    playbackState = {state:'preparing'};
    updatePlayer();
    return {ok:true,text:doc.text,session:passage.session,source:'docs',mode:chosen.mode,offset};
  }

  function begin(chosen, site) {
    if (site === 'docs') return beginDocs(chosen);
    if (chosen.mode === 'article') site = 'article';
    completedRead = null;
    const initialTarget = currentToolbarTarget();
    const extracted = extract(chosen, site);
    passage = { ...chosen, ...extracted, source:site, session: token(), url: location.href, playing: false, initialTarget };
    if (site === 'gmail') passage.message = gmailIdentity(chosen.roots[0]);
    playbackState = {state:'preparing'};
    updatePlayer();
    observer = new MutationObserver(records => {
      if (!passage) return;
      if (passage.url !== location.href || passage.roots.some(root => !root.isConnected)) { stale(); return; }
      if (passage.message) {
        const body = passage.roots[0];
        if (records.some(record => record.target.contains(body) || body.contains(record.target)) &&
            (!sameGmailIdentity(body, passage.message) || !gmailBodyOpen(body) ||
             records.some(record => record.type === 'childList' && body.contains(record.target)))) {
          stale(); return;
        }
      }
      if (chosen.mode === 'article' && (articleStructureChanged(records) || records.some(record =>
          record.type === 'attributes' && chosen.roots.some(root => root.contains(record.target) || record.target.contains(root)))) &&
          !articleStillVisible(passage)) { stale(); return; }
      const changed = records.some(record => record.type === 'characterData' ? passage.snapshots.has(record.target) :
        record.removedNodes.length && passage.roots.some(root => root.contains(record.target)));
      if (changed && [...passage.snapshots].some(([node, value]) => !node.isConnected || node.data !== value)) stale();
    });
    const changes = {subtree:true,childList:true,characterData:true};
    if (site === 'gmail') changes.attributeFilter = ['data-message-id','data-legacy-message-id','data-message-body',
      'class','style','hidden','inert','aria-hidden','aria-modal','contenteditable','role'];
    if (chosen.mode === 'article') changes.attributeFilter = ['class','style','hidden','inert','aria-hidden','aria-modal','open','role','contenteditable','type'];
    observer.observe(document.documentElement,changes);
    return { ok: true, session: passage.session, text: passage.text, source: site, mode: chosen.mode };
  }

  function capture() {
    if (passage) finish();
    return begin(choosePassage(document.getSelection()), currentRoute().source);
  }

  // Keep the identity in this document. The Windows tile only learns a random
  // token and which application it represents, never the URL, selection or text.
  function forgetToolbarTarget() {
    completedRead = null;
    toolbarChanges?.disconnect();
    toolbarChanges = null;
    toolbarTarget = null;
  }

  function currentToolbarTarget() {
    if (document.visibilityState !== 'visible' || !document.hasFocus()) {
      forgetToolbarTarget();
      return null;
    }
    const site = currentRoute().source;
    let chosen;
    try { chosen = choosePassage(document.getSelection()); }
    catch { forgetToolbarTarget(); return null; }
    const old = toolbarTarget, range = chosen.range;
    // Some split panes reuse the same rendered node and URL when another message opens.
    const owners = site !== 'gmail' && site !== 'jira' ? [] : chosen.roots.map(root => root.closest(site === 'gmail' ?
      GMAIL_ID : '[data-issue-key],[data-issue-id]'));
    const keys = owners.map(owner => owner && JSON.stringify(site === 'gmail' ?
      [owner.dataset.messageId, owner.dataset.legacyMessageId] : [owner.dataset.issueKey, owner.dataset.issueId]));
    if (old && old.url === location.href && old.mode === chosen.mode &&
        old.roots.length === chosen.roots.length && chosen.roots.every((root, i) => root === old.roots[i]) &&
        owners.every((owner, i) => owner === old.owners[i] && keys[i] === old.keys[i]) &&
        ((!range && !old.range) || sameSelection(range, old.range)) && !toolbarEdited(old, toolbarChanges.takeRecords())) return old;
    forgetToolbarTarget();
    // Ranges adjust when the page changes. Pin endpoints as plain values.
    const endpoints = range && {startContainer:range.startContainer, startOffset:range.startOffset,
      endContainer:range.endContainer, endOffset:range.endOffset};
    toolbarTarget = {target:token(), source:chosen.mode === 'article' ? 'article' : site,
      articleBlocks:chosen.mode === 'article' ? new Set(chosen.roots) : null, url:location.href, roots:chosen.roots, owners, keys,
      mode:chosen.mode, range:endpoints, watchRange:site === 'web' || site === 'confluence' ? range : null};
    toolbarChanges = new MutationObserver(records => {
      if (!toolbarEdited(toolbarTarget, records)) return;
      forgetToolbarTarget();
      scheduleToolbarPresence();
    });
    const attributes = ['data-message-id','data-legacy-message-id','data-issue-key','data-issue-id','hidden','aria-hidden','inert','contenteditable'];
    for (const owner of owners) if (owner) toolbarChanges.observe(owner, {attributeFilter:attributes});
    for (const root of chosen.roots) toolbarChanges.observe(root,
      {subtree:true, childList:true, characterData:true, attributeFilter:attributes});
    return toolbarTarget;
  }

  function toolbarEdited(candidate, records) {
    // Docs recycles canvases and blinks its caret within the same document.
    // Identity is the editor and route; capture reads the current rendered rows.
    if (candidate?.source === 'docs') return false;
    const range = candidate?.watchRange;
    if (!range) return records.length > 0;
    return records.some(record => {
      if (!range.intersectsNode(record.target)) return false;
      if (record.type !== 'childList') return true;
      if (Array.from(record.addedNodes).some(node => range.intersectsNode(node))) return true;
      if (!record.removedNodes.length) return false;
      // A removed node is disconnected. Test its old insertion point inside the
      // still-live range, so an unrelated ticker elsewhere in the same article
      // cannot continually change the toolbar's target.
      const next = record.nextSibling;
      if (next && next.parentNode !== record.target) return true;
      const offset = next ? Array.prototype.indexOf.call(record.target.childNodes, next) : record.target.childNodes.length;
      return range.comparePoint(record.target, offset) === 0;
    });
  }

  function scheduleToolbarPresence() {
    if (!toolbarTimer) toolbarTimer = setTimeout(() => {
      toolbarTimer = 0;
      announceToolbarPresence();
    }, 90);
  }

  function announceToolbarPresence() {
    clearTimeout(toolbarHeartbeat);
    toolbarHeartbeat = 0;
    if (!globalThis.chrome?.runtime?.id) return;
    const previous = announcedTarget;
    const current = currentToolbarTarget();
    const target = current?.target || null;
    // Rediscovery also covers content mounting after navigation, without observing the entire mail or issue application.
    const generic = currentRoute().source === 'web';
    if ((!generic || target || performance.now() < articleDiscoveryUntil) && document.visibilityState === 'visible' && document.hasFocus())
      toolbarHeartbeat = setTimeout(announceToolbarPresence, generic && target ? 3000 : 1000);
    if (previous === target && (!target || performance.now() - lastAnnouncement < 2750)) return;
    announcedTarget = target;
    if (previous !== target) {
      clearTimeout(waitForDesktop);
      offeredDesktopVisible = null;
      // Give the resident player a moment to answer before showing a fallback on each app switch.
      waitForDesktop = target ? setTimeout(() => { waitForDesktop = 0; updatePlayerVisibility(); }, 400) : 0;
      updatePlayer();
    }
    lastAnnouncement = performance.now();
    chrome.runtime.sendMessage({type:'rr.toolbarPresence', target, previous, source:current?.source}).catch(() => {});
  }

  function toolbarCommand(message) {
    const current = currentToolbarTarget();
    if (message.type === 'rr.toolbarTarget') return current ?
      {ok:true, target:current.target, source:current.source} : {ok:false};
    if (!current || current.target !== message.target) return {ok:false};
    const chosen = choosePassage(document.getSelection());
    if (message.replay === true) return captureReplay(current,chosen);
    if (passage) finish(false);
    return begin(chosen, current.source);
  }

  async function captureReplay(current, chosen) {
    const prior = completedRead;
    if (passage || !prior || prior.target !== current.target) return {ok:false,reason:'This passage changed. Press Play to read it.'};
    const result = await begin(chosen,current.source);
    if (!result?.ok) return result;
    if (result.session !== passage?.session || result.text !== prior.text || currentToolbarTarget()?.target !== prior.target) {
      if (passage?.session === result.session) finish();
      return {ok:false,reason:'This passage changed. Press Play to read it.'};
    }
    passage.startOffset = prior.offset;
    return {...result,offset:prior.offset};
  }

  function captureParagraph(paragraph, anchor = null) {
    try {
      const scope = readingScope(paragraph);
      if (!scope || eligibleParagraph(paragraph) !== paragraph) return { ok: false, reason: 'That paragraph is no longer readable.' };
      if (passage) finish(false);
      const site = currentRoute().source;
      if (site === 'gmail') rememberGmailMessage(scope);
      if (site === 'web' && !toolbarTarget && !standaloneParagraph(scope))
        return {ok:false,reason:'That paragraph is no longer readable.'};
      const chosen = site === 'web' && !toolbarTarget ?
        {roots:[scope],range:null,mode:'article',singleParagraph:true} :
        site === 'confluence' || site === 'web' ? choosePassage(null) :
        {roots:[scope], range:null, mode:site === 'gmail' ? 'message' : 'description'};
      const result = begin(chosen, site);
      const first = passage.segments.find(part => paragraph.contains(part.node) &&
        (!anchor || (part.node === anchor.node && part.offset + part.end - part.at > anchor.offset)));
      if (!first) { finish(false); return { ok: false, reason: 'This paragraph has no readable text.' }; }
      passage.startOffset = first.at;
      return { ...result, offset: first.at };
    } catch (error) { return { ok: false, reason: error.message.slice(0, 150) }; }
  }

  function docsHover(x,y) {
    return currentRoute().source === 'docs' ? globalThis.__replyReaderGoogleDocs?.hoverAt?.(x,y) : null;
  }

  async function captureDocsParagraph(anchor) {
    if (currentRoute().source !== 'docs') return {ok:false};
    try {
      const chosen = choosePassage(null);
      finish(false);
      return await beginDocs(chosen,anchor);
    } catch (err) { return {ok:false,reason:String(err.message || err).slice(0,150)}; }
  }

  function seekOffset(node, offset) {
    if (!passage?.playing || passage.docs || passage.url !== location.href || !node?.isConnected ||
        !passage.snapshots.has(node) || node.data !== passage.snapshots.get(node)) return -1;
    // A caret may fall just after a word or in its following whitespace.
    const parts = passage.segments.filter(s => s.node === node);
    const part = parts.find(s => s.offset <= offset && offset < s.offset + s.end - s.at);
    if (!part) return -1;
    const index = part.at + Math.max(0, Math.min(part.end - part.at - 1, offset - part.offset));
    return sentenceOffset(index);
  }

  function docsSeekOffset(x,y) {
    if (!passage?.docs || playbackState.state !== 'reading' || passage.url !== location.href) return -1;
    const index = passage.docs.seekOffsetAtPoint(x,y);
    return index < 0 ? -1 : sentenceOffset(index);
  }

  function sentenceOffset(index) {
    const paraStart = Math.max(passage.text.lastIndexOf('\n', index - 1), passage.text.lastIndexOf('\t', index - 1)) + 1;
    const distance = passage.text.slice(index).search(/[\n\t]/);
    const line = passage.text.slice(paraStart, distance < 0 ? undefined : index + distance);
    const sentence = new Intl.Segmenter(undefined, { granularity: 'sentence' })
      .segment(line).containing(index - paraStart);
    return sentence ? paraStart + sentence.index + sentence.segment.search(/\S/u) : -1;
  }

  function domRanges(start, end) {
    const { segments, snapshots } = passage;
    if (!Number.isInteger(start) || !Number.isInteger(end) || start < 0 || end <= start || end > passage.text.length)
      return [];
    let lo = 0, hi = segments.length;
    while (lo < hi) {
      const mid = (lo + hi) >>> 1;
      if (segments[mid].end <= start) lo = mid + 1; else hi = mid;
    }
    const ranges = [];
    for (let i = lo; i < segments.length && segments[i].at < end; i++) {
      const s = segments[i];
      if (!s.node.isConnected || s.node.data !== snapshots.get(s.node)) return null;
      const a = s.offset + Math.max(0, start - s.at);
      const b = s.offset + Math.min(s.end, end) - s.at;
      const last = ranges.at(-1);
      if (last && last.endContainer === s.node && !/\S/u.test(s.node.data.slice(last.endOffset, a))) {
        last.setEnd(s.node, b);
        continue;
      }
      const range = new Range();
      range.setStart(s.node, a);
      range.setEnd(s.node, b);
      ranges.push(range);
    }
    return ranges;
  }

  let paintGeometry = null, paintCanvas = null, paintFrame = 0, paintSurface = null, paintSize = null;
  let returnChip = null, returnToCue = null, lastWordBox = null, wordSlide = null;
  const pendingScroll = new WeakMap();

  function viewportClip(surface, provided) {
    const clip = {left:0,top:0,right:innerWidth,bottom:innerHeight};
    function intersect(box, x, y) {
      if (x) { clip.left = Math.max(clip.left,box.left); clip.right = Math.min(clip.right,box.right); }
      if (y) { clip.top = Math.max(clip.top,box.top); clip.bottom = Math.min(clip.bottom,box.bottom); }
    }
    if (provided) intersect(provided,true,true);
    for (let el = surface; el && el !== document.scrollingElement; el = el.parentElement) {
      const style = getComputedStyle(el);
      const x = /auto|scroll|hidden|clip|overlay/.test(style.overflowX);
      const y = /auto|scroll|hidden|clip|overlay/.test(style.overflowY);
      if (!x && !y) continue;
      const bounds = el.getBoundingClientRect(), left = bounds.left + el.clientLeft, top = bounds.top + el.clientTop;
      intersect({left,top,right:left + el.clientWidth,bottom:top + el.clientHeight},x,y);
    }
    return clip;
  }

  function lineBoxes(rects, clip) {
    const boxes = [];
    for (const r of rects || []) {
      const left = Math.max(clip.left, r.left - 1), top = Math.max(clip.top,r.top);
      const right = Math.min(clip.right,r.right + 1), bottom = Math.min(clip.bottom,r.bottom);
      if (right <= left || bottom <= top) continue;
      boxes.push({left,top,right,bottom});
    }
    boxes.sort((a,b) => a.top - b.top || a.left - b.left);
    const bands = [];
    for (const box of boxes) {
      const last = bands.at(-1);
      // Ranges supplied by inline elements often each describe a single word.
      // Join neighbouring words on the same visual line, never across a cell gutter.
      if (last && Math.abs(last.top-box.top) < 2 && Math.abs(last.bottom-box.bottom) < 2 &&
          box.left <= last.right + Math.min(8,(box.bottom-box.top)*.35) && box.right >= last.left) {
        last.left = Math.min(last.left,box.left); last.right = Math.max(last.right,box.right);
      } else bands.push(box);
    }
    return bands;
  }

  function darkBackground(surface) {
    for (let el=surface; el; el=el.parentElement) {
      const match = getComputedStyle(el).backgroundColor.match(/^rgba?\(([\d.]+),\s*([\d.]+),\s*([\d.]+)(?:,\s*([\d.]+))?\)/);
      if (match && (match[4] == null || Number(match[4]) > .8))
        return Number(match[1])*.213 + Number(match[2])*.715 + Number(match[3])*.072 < 110;
    }
    const scheme = getComputedStyle(document.documentElement).colorScheme;
    return scheme === 'dark' || (scheme.includes('dark') && matchMedia('(prefers-color-scheme: dark)').matches);
  }

  function hideRectPaint() {
    paintCanvas?.remove();
    paintCanvas = null;
    document.documentElement.removeAttribute(PAINT_MARK);
  }

  function hideReturnChip() {
    returnChip?.remove();
    returnChip = returnToCue = null;
  }

  function followSetting() { return globalThis.__replyReaderPagePlayer?.followsOnPage?.() !== false; }

  function followChanged(enabled) {
    if (!enabled || !passage) return;
    passage.manualScroll = false;
    returnToCue?.();
    queueRectPaint();
  }

  function updateReturnChip(data,clip) {
    if (!data?.returnTo || !data.label) return;
    const box = data.wordRects?.[0];
    const direction = box ? (box.bottom <= clip.top ? 'above' : box.top >= clip.bottom ? 'below' : null) : data.direction?.();
    if (!direction || clip.right - clip.left < 50 || clip.bottom - clip.top < 38) { hideReturnChip(); return; }
    if (!returnChip) {
      returnChip = document.createElement('button');
      returnChip.type = 'button';
      returnChip.setAttribute('data-rr-return-word','');
      returnChip.setAttribute('aria-label','Return to spoken word');
      returnChip.append(document.createElement('span'),document.createElement('span'));
      returnChip.addEventListener('pointerdown',event => { if (event.button === 0) event.preventDefault(); });
      returnChip.addEventListener('click',event => {
        if (!event.isTrusted || !returnToCue) return;
        event.preventDefault(); event.stopPropagation();
        const player = globalThis.__replyReaderPagePlayer;
        if (player?.setFollowsOnPage) player.setFollowsOnPage(true);
        else followChanged(true);
      });
      document.documentElement.append(returnChip);
    }
    returnToCue = data.returnTo;
    const arrow = direction === 'above' ? '↑' : '↓';
    if (returnChip.firstChild.textContent !== arrow) returnChip.firstChild.textContent = arrow;
    if (returnChip.lastChild.textContent !== data.label) returnChip.lastChild.textContent = data.label;
    Object.assign(returnChip.style,{left:(clip.left+clip.right)/2+'px',bottom:Math.max(8,innerHeight-clip.bottom+12)+'px',
      maxWidth:Math.max(50,Math.min(260,clip.right-clip.left-12))+'px'});
  }

  function userScroll(event) {
    if (!event.isTrusted || !passage || !paintSurface) return;
    if (event.type === 'keydown' && (event.ctrlKey || event.metaKey || event.altKey ||
        !['PageDown','PageUp','Home','End','ArrowDown','ArrowUp',' '].includes(event.key))) return;
    let target = event.target instanceof Element ? event.target : document.scrollingElement;
    if (event.type === 'pointerdown' && event.button !== 1) {
      const windowBar = target === document.documentElement && event.clientX >= document.documentElement.clientWidth;
      const bounds = target.getBoundingClientRect();
      const localBar = target.offsetWidth > target.clientWidth + 2 && target.scrollHeight > target.clientHeight &&
        event.clientX >= bounds.left + target.clientLeft + target.clientWidth;
      if (!windowBar && !localBar) return;
    }
    while (target && target !== document.scrollingElement && (target.scrollHeight <= target.clientHeight + 1 ||
        !/auto|scroll|overlay/.test(getComputedStyle(target).overflowY))) target = target.parentElement;
    if (!target || target === document.scrollingElement || target.contains(paintSurface) || paintSurface.contains(target))
      passage.manualScroll = true;
  }

  function wordMotion(parts,data) {
    const target = parts.length === 1 ? parts[0] : null;
    const previous = lastWordBox, now = performance.now();
    if (!target || !data.wordKey) { wordSlide = null; return parts; }
    if (data.wordKey !== previous?.key) {
      const from = previous?.box;
      const width = target.right-target.left;
      const adjacent = from && Math.abs(target.top-from.top) < 2 && Math.abs(target.bottom-from.bottom) < 2 &&
        Math.min(Math.abs(target.left-from.right),Math.abs(target.right-from.left)) < Math.max(20,width*.3);
      wordSlide = adjacent && data.motionMs && !matchMedia('(prefers-reduced-motion: reduce)').matches ?
        {from,to:target,at:now,ms:data.motionMs} : null;
    } else if (wordSlide && (Math.abs(wordSlide.to.top-target.top) > 1 || Math.abs(wordSlide.to.left-target.left) > 1)) wordSlide = null;
    lastWordBox = {key:data.wordKey,box:target};
    if (!wordSlide) return parts;
    const progress = Math.min(1,(now-wordSlide.at)/wordSlide.ms);
    if (progress === 1) { wordSlide = null; return parts; }
    const amount = 1-(1-progress)**2, from = wordSlide.from;
    queueRectPaint();
    return [{left:from.left+(target.left-from.left)*amount,right:from.right+(target.right-from.right)*amount,
      top:target.top,bottom:target.bottom}];
  }

  function drawRectPaint() {
    paintFrame = 0;
    let data;
    try { data = paintGeometry?.(); } catch { clearRectPaint(); return; }
    const surface = data?.surface;
    if (!surface?.isConnected) { hideRectPaint(); hideReturnChip(); return; }
    if (surface !== paintSurface) {
      paintSize?.disconnect(); paintSurface = surface;
      paintSize = new ResizeObserver(queueRectPaint); paintSize.observe(surface);
    }
    const dark = darkBackground(surface);
    const clip = viewportClip(surface,data.clip);
    updateReturnChip(data,clip);
    // Native range paint remains visible even on a dark or forced-color document.
    if (data.native && (dark || matchMedia('(forced-colors: active)').matches)) { hideRectPaint(); return; }
    const sentence = lineBoxes(data.sentenceRects,clip), word = wordMotion(lineBoxes(data.wordRects,clip),data);
    const boxes = sentence.concat(word);
    if (!boxes.length) { hideRectPaint(); return; }
    const left = Math.floor(Math.min(...boxes.map(r=>r.left))), top = Math.floor(Math.min(...boxes.map(r=>r.top)));
    const width = Math.ceil(Math.max(...boxes.map(r=>r.right))) - left;
    const height = Math.ceil(Math.max(...boxes.map(r=>r.bottom))) - top;
    if (!paintCanvas) {
      paintCanvas = document.createElement('canvas');
      paintCanvas.setAttribute('data-rr-rounded-overlay','');
      paintCanvas.setAttribute('aria-hidden','true');
      document.documentElement.append(paintCanvas);
    }
    const canvas = paintCanvas;
    if (getComputedStyle(canvas).position !== 'fixed') { hideRectPaint(); return; }
    Object.assign(canvas.style,{left:left+'px',top:top+'px',width:width+'px',height:height+'px',
      mixBlendMode:dark?'screen':'multiply'});
    const scale = Math.min(2,window.devicePixelRatio || 1);
    const w = Math.ceil(width*scale), h = Math.ceil(height*scale);
    if (canvas.width !== w) canvas.width = w;
    if (canvas.height !== h) canvas.height = h;
    const ctx = canvas.getContext('2d');
    if (!ctx) { hideRectPaint(); return; }
    ctx.setTransform(scale,0,0,scale,0,0);
    ctx.clearRect(0,0,width,height);
    const colors = getComputedStyle(document.documentElement);
    for (const [parts,property,defaultColor] of [[sentence,'--rr-sentence-fill','#e0dffe'],[word,'--rr-word-fill','#aaadfa']]) {
      ctx.fillStyle = colors.getPropertyValue(property).trim() || defaultColor;
      for (const box of parts) {
        const bw = box.right-box.left, bh = box.bottom-box.top;
        ctx.beginPath(); ctx.roundRect(box.left-left,box.top-top,bw,bh,Math.min(7,bh*.23,bw/2)); ctx.fill();
      }
    }
    document.documentElement.toggleAttribute(PAINT_MARK,!!data.native);
  }

  function queueRectPaint() {
    if (paintGeometry && !paintFrame) paintFrame = requestAnimationFrame(drawRectPaint);
  }

  function setRectPaint(resolve) {
    if (typeof resolve !== 'function') { clearRectPaint(); return; }
    if (!paintGeometry) {
      addEventListener('scroll',queueRectPaint,true); addEventListener('resize',queueRectPaint);
      visualViewport?.addEventListener('scroll',queueRectPaint); visualViewport?.addEventListener('resize',queueRectPaint);
      document.fonts?.addEventListener('loadingdone',queueRectPaint);
      for (const name of ['wheel','touchmove','pointerdown','keydown']) addEventListener(name,userScroll,{capture:true,passive:true});
    }
    if (paintFrame) cancelAnimationFrame(paintFrame);
    paintGeometry = resolve;
    drawRectPaint();
  }

  function clearRectPaint() {
    paintGeometry = null;
    if (paintFrame) cancelAnimationFrame(paintFrame);
    paintFrame = 0;
    removeEventListener('scroll',queueRectPaint,true); removeEventListener('resize',queueRectPaint);
    visualViewport?.removeEventListener('scroll',queueRectPaint); visualViewport?.removeEventListener('resize',queueRectPaint);
    document.fonts?.removeEventListener('loadingdone',queueRectPaint);
    for (const name of ['wheel','touchmove','pointerdown','keydown']) removeEventListener(name,userScroll,true);
    paintSize?.disconnect(); paintSize = paintSurface = null;
    lastWordBox = wordSlide = null;
    hideReturnChip();
    hideRectPaint();
  }

  function keepVisible(surface, getWord, jump = false) {
    if (!jump && (!followSetting() || passage?.manualScroll)) return;
    for (let el = surface; el; el = el.parentElement) {
      const page = el === document.scrollingElement;
      if (!page && (el.scrollHeight <= el.clientHeight + 1 || !/auto|scroll|overlay/.test(getComputedStyle(el).overflowY))) continue;
      const top = page ? 0 : el.getBoundingClientRect().top + el.clientTop;
      const height = page ? innerHeight : el.clientHeight;
      if (height < 1) continue;
      const word = getWord();
      if (!word) continue;
      const pad = Math.min(48, height*.12);
      const low = word.bottom > top + height - pad, high = word.top < top + pad;
      if (!jump && !low && !high) continue;
      const clipped = word.bottom > top + height || word.top < top;
      if (!jump && !clipped && (pendingScroll.get(el) || 0) > performance.now()) continue;
      const advance = Math.min(240,height*.28);
      const distance = jump ? (word.top+word.bottom)/2 - top - height*.5 :
        low ? word.bottom - (top + height - pad - advance) : word.top - (top + pad + advance);
      const smooth = !jump && !clipped && !matchMedia('(prefers-reduced-motion: reduce)').matches;
      el.scrollBy({top:distance,behavior:smooth?'smooth':'instant'});
      pendingScroll.set(el,smooth ? performance.now()+360 : 0);
    }
  }

  function highlight(ranges, priority) {
    const mark = new Highlight(...ranges);
    mark.priority = priority;
    return mark;
  }

  function cue(message) {
    if (message.start === -1 && message.end === -1) {
      CSS.highlights.delete(WORD);
      const same = passage.lastSentence && passage.lastSentence.start === message.sentenceStart &&
        passage.lastSentence.end === message.sentenceEnd;
      if (!same) { CSS.highlights.delete(SENTENCE); clearRectPaint(); }
      else if (passage.sentenceGeometry) setRectPaint(passage.sentenceGeometry);
      return { ok: true };
    }
    const current = passage;
    const {start,end,sentenceStart,sentenceEnd} = message;
    if (!Number.isInteger(start) || !Number.isInteger(end) || start < 0 || start >= end || end > current.text.length)
      return {ok:false,reason:'The word is outside the reading passage.'};
    const now = performance.now(), prior = current.lastCue;
    const motionMs = prior && start >= prior.end && start-prior.end <= 8 && now-prior.at <= 450 ?
      Math.min(80,Math.max(0,(now-prior.at)*.42)) : 0;
    current.lastCue = {end,at:now};
    const label = current.text.slice(start,end);
    if (current.docs) {
      const docs = current.docs;
      if (!docs.validate()) { stale(); return {ok:false,reason:'The document changed.'}; }
      const surface = docs.surface || docs.root || current.roots[0];
      const getWord = () => docs.rects(start,end)?.[0];
      if (!getWord() && followSetting() && !current.manualScroll) docs.reveal?.(start,end);
      const returnTo = () => {
        if (current !== passage) return;
        if (!getWord()) docs.reveal?.(start,end);
        keepVisible(surface,getWord,true);
      };
      const getGeometry = (withWord) => () => passage === current && ({
        surface,clip:docs.clip?.(),wordRects:withWord ? docs.rects(start,end) : [],
        label:withWord ? label : '',wordKey:withWord ? start+1 : 0,motionMs,returnTo,direction:()=>docs.direction?.(start),
        sentenceRects:sentenceStart >= 0 && sentenceEnd > sentenceStart ? docs.rects(sentenceStart,sentenceEnd) : []
      });
      keepVisible(surface,getWord);
      current.sentenceGeometry = getGeometry(false);
      setRectPaint(getGeometry(true));
      current.lastSentence = {start:sentenceStart,end:sentenceEnd};
      current.playerOffset = start;
      current.playing = true;
      return {ok:true};
    }
    const word = domRanges(message.start, message.end);
    const sentence = domRanges(message.sentenceStart, message.sentenceEnd);
    if (!word || !sentence || !word.length || !word.some(r => r.getClientRects().length)) {
      stale();
      return { ok: false, reason: 'The passage changed or is no longer visible.' };
    }
    const selection = document.getSelection();
    if (passage.range && !passage.removedSelection && selection?.rangeCount === 1 && sameSelection(selection.getRangeAt(0), passage.range)) {
      if (passage.editor) {
        // Native ::selection covers CSS highlights. Keep the editor selection and paint through it.
        document.documentElement.toggleAttribute(DRAFT_SELECTION_MARK, true);
      } else {
        passage.removedSelection = true;
        selection.removeAllRanges();
      }
    }
    if (sentence.length) CSS.highlights.set(SENTENCE, highlight(sentence, 0));
    else CSS.highlights.delete(SENTENCE);
    passage.lastSentence = sentence.length ? { start: message.sentenceStart, end: message.sentenceEnd } : null;
    CSS.highlights.set(WORD, highlight(word, 1));
    passage.playerOffset = message.start;
    passage.playing = true;
    const surface = word[0].startContainer.parentElement;
    const getWord = () => word[0].getBoundingClientRect();
    keepVisible(surface,getWord);
    const rects = ranges => ranges.flatMap(range => Array.from(range.getClientRects()));
    const getGeometry = (withWord) => () => passage === current && ({
      surface,native:true,wordRects:withWord ? rects(word) : [],sentenceRects:rects(sentence),
      label:withWord ? label : '',wordKey:withWord ? start+1 : 0,motionMs,
      returnTo:()=>{ if (current === passage) keepVisible(surface,getWord,true); }
    });
    passage.sentenceGeometry = getGeometry(false);
    setRectPaint(getGeometry(true));
    return { ok: true };
  }

  function handle(message) {
    try {
      if (message?.type === 'rr.bindings') {
        scheduleToolbarPresence();
        const site = currentRoute().source;
        return {version, ready:globalThis.__replyReaderPagePlayer?.version === version &&
          globalThis.__replyReaderParagraphControls?.version === version &&
          (site !== 'docs' || Boolean(globalThis.__replyReaderGoogleDocs))};
      }
      if (message?.type === 'rr.toolbarTarget' || message?.type === 'rr.toolbarCapture') return toolbarCommand(message);
      if (message?.type === 'rr.desktopPlayer') {
        if (message.target && message.target === announcedTarget && (typeof message.visible === 'boolean' || message.visible === null)) {
          clearTimeout(waitForDesktop);
          waitForDesktop = 0;
          offeredDesktopVisible = message.visible;
        } else if (passage && message.session === passage.session && typeof message.visible === 'boolean') {
          passage.desktopPlayerVisible = message.visible;
        } else return {ok:false};
        updatePlayerVisibility();
        return {ok:true};
      }
      if (message?.type === 'rr.capture') return capture();
      if (!passage || message?.session !== passage.session) return { ok: false, reason: 'This passage has ended.' };
      if (message.type === 'rr.clear') { finish(true,Boolean(message.ended)); return { ok: true }; }
      if (location.href !== passage.url || passage.roots.some(el => !el.isConnected) ||
          (passage.message && !sameGmailIdentity(passage.roots[0],passage.message))) {
        stale(); return { ok: false, reason: 'The page changed.' };
      }
      if (message.type === 'rr.cue') return cue(message);
      if (message.type === 'rr.playback') {
        if (typeof message.desktopPlayerVisible === 'boolean') passage.desktopPlayerVisible = message.desktopPlayerVisible;
        passage.playing = message.state === 'reading' || message.state === 'paused';
        const {state,speed,remainingSeconds,remainingEstimated,voice} = message;
        playbackState = {state,speed,remainingSeconds,remainingEstimated,voice};
        updatePlayer();
        return { ok: true };
      }
      if (message.type === 'rr.validate') {
        if ((passage.mode === 'article' && !articleStillVisible(passage)) ||
            passage.roots.some(root => passage.range ? !visibleSelectionEndpoint(root) : !rendered(root)) ||
            (passage.docs ? !passage.docs.validate() : [...passage.snapshots].some(([node, value]) => !node.isConnected || node.data !== value))) {
          stale(); return { ok: false, reason: 'The passage is no longer available.' };
        }
        return { ok: true };
      }
      return { ok: false, reason: 'Unknown reading command.' };
    } catch (error) {
      return { ok: false, reason: error instanceof Error ? error.message.slice(0, 150) : 'The passage could not be read.' };
    }
  }

  // The service worker installs the colors with scripting.insertCSS on the invoked tab.
  globalThis.__replyReaderSelection = Object.freeze({
    setRectPaint, clearRectPaint, followChanged,
    docsHover, captureDocsParagraph, docsSeekOffset, playerState, playerOffset:() => passage?.playerOffset ?? null,
    replayPosition:target => completedRead?.target === target ? completedRead?.anchor?.() : null,
    version, connected:() => Boolean(runtime.id), handle, eligibleParagraph, paragraphAnchor, readableHover, captureParagraph, seekOffset,
    sessionId: () => passage?.session || null,
    isReading: () => Boolean(passage?.playing)
  });
  chrome.runtime.onMessage.addListener((message, sender, respond) => {
    if (sender.id === chrome.runtime.id &&
        ['rr.bindings', 'rr.capture', 'rr.clear', 'rr.validate', 'rr.cue', 'rr.playback', 'rr.desktopPlayer', 'rr.toolbarTarget', 'rr.toolbarCapture'].includes(message?.type)) {
      const result = handle(message);
      if (result?.then) {
        result.then(respond,err => respond({ok:false,reason:String(err.message || err).slice(0,150)}));
        return true;
      }
      respond(result);
    }
  });
  for (const event of ['pagehide', 'hashchange', 'popstate']) addEventListener(event, () => { if (passage) stale(); });
  document.addEventListener('input', event => {
    if (passage?.editor?.contains(event.target)) stale();
  }, true);
  document.addEventListener('selectionchange', () => {
    if (passage?.removedSelection && !document.getSelection()?.isCollapsed) passage.userChangedSelection = true;
    if (passage?.editor && passage.range) {
      const selection = document.getSelection();
      if (!selection?.rangeCount || !sameSelection(selection.getRangeAt(0), passage.range))
        document.documentElement.removeAttribute(DRAFT_SELECTION_MARK);
    }
  });
  for (const name of ['pointerdown', 'keydown']) document.addEventListener(name, event => {
    if (event.isTrusted && passage?.removedSelection && !event.target?.closest?.('[data-reply-reader-player]'))
      passage.userChangedSelection = true;
  }, true);
  if (currentRoute().source === 'gmail') {
    for (const event of ['pagehide','popstate','hashchange']) addEventListener(event, () => { lastGmailMessage = null; });
    const interact = event => {
      if (!event.isTrusted || !(event.target instanceof Element) || event.target.closest(EDITOR)) return;
      if (event.type === 'pointerdown' ? event.button !== 0 : !['Tab','Enter',' '].includes(event.key)) return;
      rememberGmailMessage(event.target);
    };
    document.addEventListener('pointerdown', interact, {capture:true,passive:true});
    document.addEventListener('keyup', interact, true);
    document.addEventListener('focusin', event => {
      if (passage?.message && event.target.closest?.(EDITOR)) stale();
    }, true);
  }
  if (window === top && (location.protocol === 'https:' || location.protocol === 'http:')) {
    // A client-rendered story may mount long after document_idle on a tab that
    // previously had no target. Only structural landmarks restart discovery.
    if (currentRoute().source === 'web') {
      const discovery = new MutationObserver(records => {
        if (!globalThis.chrome?.runtime?.id) { discovery.disconnect(); return; }
        if (!articleStructureChanged(records)) return;
        articleDiscoveryUntil = performance.now() + 10000;
        scheduleToolbarPresence();
      });
      discovery.observe(document.documentElement,{subtree:true,childList:true,
        attributeFilter:['aria-modal','open','hidden','inert','aria-hidden']});
    }
    for (const event of ['focus','blur','hashchange','popstate','pageshow']) addEventListener(event, scheduleToolbarPresence);
    for (const event of ['selectionchange','visibilitychange','focusin','focusout'])
      document.addEventListener(event, scheduleToolbarPresence, true);
    if (currentRoute().source !== 'web') document.addEventListener('pointerup', scheduleToolbarPresence, true);
    addEventListener('pagehide', () => {
      clearTimeout(toolbarHeartbeat);
      clearTimeout(toolbarTimer);
      toolbarHeartbeat = toolbarTimer = 0;
      if (announcedTarget && globalThis.chrome?.runtime?.id)
        chrome.runtime.sendMessage({type:'rr.toolbarPresence', target:null, previous:announcedTarget}).catch(() => {});
      announcedTarget = null;
      clearTimeout(waitForDesktop);
      waitForDesktop = 0;
      offeredDesktopVisible = null;
      forgetToolbarTarget();
    });
    scheduleToolbarPresence();
  }
})();
