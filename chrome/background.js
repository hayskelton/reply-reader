importScripts('routes.js');

const [pageBinding, docsBinding, docsCanvasBinding] = chrome.runtime.getManifest().content_scripts;
const hostName = "com.replyreader.chrome";
const defaultTitle = "Read with Reply Reader";
const styledDocument = new Map();
const attaching = new Map();
let active = null;
let lastPlayRequest = 0;
let toolbar = null;
let focusVersion = 0;
let retryToolbarAfter = 0;
let toolbarBackoff = 3000;
let bridgeWarningTab = null;
const updateAlarm = "rr.checkStagedUpdate";
let checkingUpdate = false;
let lastUpdateCheck = 0;
let deferredUpdate = false;
let reloading = false;
let playbackOperations = 0;

function newerVersion(candidate, loaded) {
  // Chrome compares up to four unsigned 16-bit components, padding with zeros.
  if (typeof candidate !== "string" || !/^(0|[1-9]\d{0,4})(\.(0|[1-9]\d{0,4})){0,3}$/.test(candidate)) return false;
  const next = candidate.split(".").map(Number);
  if (next.some(part => part > 65535)) return false;
  const current = loaded.split(".").map(Number);
  for (let i = 0; i < 4; i++) {
    const difference = (next[i] || 0) - (current[i] || 0);
    if (difference) return difference > 0;
  }
  return false;
}

async function checkStagedUpdate(force = false) {
  if (checkingUpdate || reloading || (!force && Date.now() - lastUpdateCheck < 15000)) return;
  checkingUpdate = true;
  lastUpdateCheck = Date.now();
  try {
    // The installer publishes this file last. getManifest describes the running
    // extension, while this fetch reads the current file in its unpacked folder.
    const loaded = chrome.runtime.getManifest();
    const response = await fetch(chrome.runtime.getURL("manifest.json"), {cache:"no-store"});
    const staged = response.ok && await response.json();
    deferredUpdate = staged?.key === loaded.key && staged.name === loaded.name &&
      staged.manifest_version === loaded.manifest_version && newerVersion(staged.version, loaded.version);
    if (!deferredUpdate || active || playbackOperations) return;
    reloading = true;
    chrome.runtime.reload();
  } catch {
    deferredUpdate = false;
    reloading = false; // An unreadable or incomplete stage can be checked again on the next alarm.
  } finally {
    checkingUpdate = false;
  }
}

// Capture and focus checks start before begin() owns a session. Keep an update
// from cutting off accepted gestures or the last clear/response of a finished read.
async function withPlayback(operation) {
  if (reloading) return {ok:false, reason:"Reply Reader is updating. Press Play again."};
  playbackOperations++;
  try { return await operation(); }
  finally {
    playbackOperations--;
    if (deferredUpdate && !active && !playbackOperations) void checkStagedUpdate(true);
  }
}

function badge(tabId, text, title, color) {
  return Promise.all([
    chrome.action.setBadgeText({tabId, text}),
    chrome.action.setBadgeBackgroundColor({tabId, color}),
    chrome.action.setTitle({tabId, title})
  ]).catch(() => {}); // A tab may have closed before Chrome receives the update.
}

function page(read, type, values = {}) {
  return chrome.tabs.sendMessage(read.tabId, {type, session: read.session, ...values}, {
    documentId: read.documentId
  });
}

function end(read, error = "", cancel = false, completed = false) {
  if (read !== active) return;
  active = null;
  if (read.port) {
    if (cancel) {
      try { read.port.postMessage({type: "cancel", session: read.session}); } catch {}
    }
    try { read.port.disconnect(); } catch {}
  }
  void withPlayback(() => Promise.all([
    read.session && page(read, "rr.clear", {ended:completed}).catch(() => {}),
    badge(read.tabId, error ? "!" : "", error || defaultTitle, error ? "#a52e22" : "#384e64"),
    error && read.documentId && showError(read, error)
  ]));
}

async function showError(read, error) {
    try {
      if ((await page(read, "rr.notice", {message: error}))?.ok) return;
    } catch {} // An ordinary page has no persistent paragraph controls.
    return chrome.scripting.executeScript({
      target: {tabId: read.tabId, documentIds: [read.documentId]},
      func: (message) => {
        const note = document.createElement("div");
        note.setAttribute("role", "status");
        note.textContent = message;
        Object.assign(note.style, {
          position: "fixed", right: "16px", top: "16px", zIndex: "2147483647",
          background: "#202c37", color: "white", padding: "10px 14px",
          borderRadius: "6px", font: "14px/1.4 system-ui", maxWidth: "340px",
          pointerEvents: "none"
        });
        document.documentElement.append(note);
        setTimeout(() => note.remove(), 6500);
      },
      args: [error]
    }).catch(() => {});
}

// Never queue old words behind a slow layout or background tab. The pending cue
// always represents the most recent playhead position supplied by the reader.
async function paint(read, cue) {
  read.pendingCue = cue;
  if (read.painting) return;
  read.painting = true;
  try {
    while (active === read && read.pendingCue) {
      const {start, end: stop, sentenceStart, sentenceEnd} = read.pendingCue;
      read.pendingCue = null;
      const response = await page(read, "rr.cue", {start, end: stop, sentenceStart, sentenceEnd});
      if (!response?.ok) {
        end(read, "The passage changed. Press Read to start again.", true);
        return;
      }
    }
  } catch {
    end(read, "", true);
  } finally {
    read.painting = false;
  }
}

function receive(read, message) {
  if (read !== active || message?.session !== read.session) return;
  if (message.type === "cue" && Number.isInteger(message.start) && Number.isInteger(message.end)) {
    void paint(read, message);
  } else if (message.type === "clear") {
    end(read, "", false, message.completed === true);
  } else if (message.type === "desktopPlayer" && typeof message.visible === "boolean") {
    page(read,"rr.desktopPlayer",{visible:message.visible}).catch(() => {});
  } else if (message.type === "status" && message.state === "error") {
    end(read, "Reply Reader could not start this passage. Check the reader tile.");
  } else if (message.type === "status" && ["preparing", "reading", "paused"].includes(message.state)) {
    const {state, speed, remainingSeconds, remainingEstimated, voice, desktopPlayerVisible} = message;
    page(read, "rr.playback", {state, speed, remainingSeconds, remainingEstimated, voice, desktopPlayerVisible}).catch(() => {});
    const paused = message.state === "paused";
    badge(read.tabId, paused ? "Ⅱ" : "▶", paused ? "Reply Reader paused. Click to stop." :
      "Reply Reader is active. Click to stop.", paused ? "#565e66" : "#216347");
  }
}

function begin(tabId, documentId = null) {
  if (active) end(active, "", true);
  const read = {tabId, documentId, session: null, port: null};
  active = read;
  badge(tabId, "…", "Finding the passage", "#384e64");
  return read;
}

async function activate(tab) {
  if (!Number.isInteger(tab.id)) return;
  lastPlayRequest++;
  if (active?.tabId === tab.id) {
    end(active, "", true);
    return;
  }
  const read = begin(tab.id);
  try {
    // The action may also have a temporary activeTab grant.
    const result = siteOf(tab.url) ? await attachSupportedTab(tab.id) :
      (await chrome.scripting.executeScript({target:{tabId:tab.id}, files:pageBinding.js}))[0];
    if (read !== active) return;
    if (!result?.documentId) throw new Error();
    read.documentId = result.documentId;
    const target = {tabId: tab.id, documentIds: [read.documentId]};
    if (styledDocument.get(tab.id) !== read.documentId) {
      await chrome.scripting.insertCSS({target, files:pageBinding.css, origin:"AUTHOR"});
      styledDocument.set(tab.id, read.documentId);
    }
    if (read !== active) return;
    const passage = await page(read, "rr.capture");
    if (read !== active) {
      if (passage?.ok) page({...read, session: passage.session}, "rr.clear").catch(() => {});
      return;
    }
    if (!passage?.ok) end(read, passage?.reason || "Open an article or document, or select the text you want to read.");
    else await startPassage(read, passage);
  } catch {
    end(read, read.session ? "Could not connect to Reply Reader. Check the Windows reader and Chrome bridge." :
      "Chrome could not read this page. Check Reply Reader’s access to this site.");
  }
}

function supportsOffset(offset, length) {
  return Number.isSafeInteger(offset) && offset >= 0 && offset < length;
}

async function startPassage(read, passage) {
  read.session = passage.session;
  if (!/^[A-Za-z0-9._:+-]{1,96}$/.test(read.session || "") ||
      !["gmail", "jira", "confluence", "docs", "web", "article"].includes(passage.source) ||
      typeof passage.text !== "string" || !passage.text.trim()) {
    end(read, "No readable passage was found on this page.");
    return false;
  }
  read.length = passage.text.length;
  read.source = passage.source;
  if (read.length > 64000) {
    end(read, "This passage is too long. Select a shorter section and press Read.");
    return false;
  }
  const offset = passage.offset ?? 0;
  if (!supportsOffset(offset, read.length)) {
    end(read, "The paragraph position changed. Press Read again.");
    return false;
  }
  const valid = await page(read, "rr.validate");
  if (read !== active) return false;
  if (!valid?.ok) {
    end(read, "The passage changed. Press Read again.");
    return false;
  }
  if (read.toolbar && !(await matchesToolbar(read.toolbar, read.requestId))) {
    end(read);
    return false;
  }
  if (read !== active) return false;
  const port = chrome.runtime.connectNative(hostName);
  read.port = port;
  port.onMessage.addListener(message => receive(read, message));
  port.onDisconnect.addListener(() => {
    const failure = chrome.runtime.lastError;
    end(read, failure ? bridgeFailure(failure) : "");
  });
  const command = {type: "read", session: read.session, source: passage.source, text: passage.text, offset};
  if (read.toolbar) Object.assign(command, {target:read.toolbar.target, requestId:read.requestId});
  port.postMessage(command);
  const name = passage.source === "article" ? "web article" : passage.source === "docs" ? "Google Doc" : passage.source === "confluence" && passage.mode !== "selection" ? "Confluence page" :
    passage.mode === "message" ? "Gmail message" :
    passage.mode === "description" ? "Jira description" : "selected passage";
  badge(read.tabId, "▶", "Reading " + name + ". Click to stop.", "#216347");
  return true;
}

function siteOf(address = location.href) {
  return classifyReplyReaderRoute(address)?.source ?? null;
}

// Ordinary URLs can supply either an explicit selection or an article recognized in the live document.
function acceptsSource(address, source) {
  const route = classifyReplyReaderRoute(address);
  return Boolean(route) && (route.source === source ||
    (route.source === "web" && !route.selectionOnly && source === "article"));
}

// A loaded document can outlive the extension world that initially ran its
// declarative scripts. Reattach in place, preserving drafts, selection and scroll.
function attachSupportedTab(tabId) {
  if (attaching.has(tabId)) return attaching.get(tabId);
  const task = (async () => {
    // Chrome supplies the actual document ID. Pin both the files and CSS to it
    // so navigating between the probe and injection cannot attach to another page.
    const [doc] = await chrome.scripting.executeScript({target:{tabId}, func:classifyReplyReaderRoute});
    if (!doc?.result || !doc.documentId) return null;
    const target = {tabId, documentIds:[doc.documentId]};
    let state;
    try { state = await chrome.tabs.sendMessage(tabId, {type:"rr.bindings"}, {documentId:doc.documentId}); }
    catch {} // No receiving end after an extension installation, disable/enable or reload.
    if (state?.version !== chrome.runtime.getManifest().version || !state.ready) {
      // Match manifest CSS. Chromium can compute a USER-origin ::highlight
      // color correctly while painting neither the word nor its sentence.
      await chrome.scripting.insertCSS({target, files:pageBinding.css, origin:"AUTHOR"});
      if (doc.result.source === "docs")
        await chrome.scripting.executeScript({target, files:docsCanvasBinding.js, world:"MAIN"});
      const files = doc.result.source === "docs" ? docsBinding.js : pageBinding.js;
      await chrome.scripting.executeScript({target, files});
      styledDocument.set(tabId, doc.documentId);
    }
    return doc;
  })().finally(() => attaching.delete(tabId));
  attaching.set(tabId, task);
  return task;
}

async function restoreFocusedTab() {
  try {
    // Never wake discarded tabs. Chrome enforces the user's per-site access
    // when showing matching tabs and when running the document-specific probe.
    const [tab] = await chrome.tabs.query({active:true, lastFocusedWindow:true,
      url:pageBinding.matches});
    if (!Number.isInteger(tab?.id) || tab.discarded || tab.status !== "complete" || !siteOf(tab.url)) return;
    const win = await chrome.windows.get(tab.windowId);
    if (win.focused && win.state !== "minimized") await attachSupportedTab(tab.id);
  } catch {} // Navigation, a closed tab or withheld site access can invalidate the probe.
}

function bridgeFailure(error) {
  const reason = error?.message || "";
  if (/not found|not registered/i.test(reason)) return "Chrome could not find the Reply Reader bridge. Reinstall the Chrome bridge.";
  if (/forbidden|not allowed|denied|disabled by/i.test(reason)) return "Chrome blocked the Reply Reader bridge. Check Chrome’s native messaging permissions.";
  return "Chrome lost its connection to Reply Reader. Open the Windows reader and try again.";
}

function clearToolbar(candidate = toolbar, disconnect = true) {
  if (!candidate || candidate !== toolbar) return;
  toolbar = null;
  if (candidate.desktopPlayerVisible === true)
    page(candidate,"rr.desktopPlayer",{target:candidate.target,visible:null}).catch(() => {});
  if (disconnect) try { candidate.port.disconnect(); } catch {}
}

async function focusedTab(tabId, windowId) {
  const [tab] = await chrome.tabs.query({active:true, lastFocusedWindow:true});
  if (tab?.id !== tabId || tab.windowId !== windowId) return null;
  const win = await chrome.windows.get(tab.windowId);
  return win.focused && win.state !== "minimized" ? tab : null;
}

async function matchesToolbar(candidate, requestId) {
  if (candidate !== toolbar || candidate.requestId !== requestId) return false;
  const [tab, state] = await Promise.all([focusedTab(candidate.tabId,candidate.windowId), page(candidate, "rr.toolbarTarget")]);
  return tab && acceptsSource(tab.url,candidate.source) && candidate === toolbar && candidate.requestId === requestId &&
    state?.target === candidate.target && state.source === candidate.source;
}

async function toolbarRead(candidate, command) {
  if (candidate !== toolbar || command?.type !== "toolbarRead" || command.target !== candidate.target ||
      !/^[A-Za-z0-9._:+-]{1,96}$/.test(command.requestId || "") || candidate.requestId === command.requestId) return;
  const requestId = candidate.requestId = command.requestId;
  const generation = ++lastPlayRequest;
  let started = false;
  let read = null;
  try {
    if (!(await matchesToolbar(candidate, requestId)) || generation !== lastPlayRequest) return;
    const passage = await page(candidate, "rr.toolbarCapture", {target:candidate.target});
    if (!passage?.ok || generation !== lastPlayRequest || candidate !== toolbar ||
        candidate.requestId !== requestId || passage.source !== candidate.source) {
      if (passage?.ok) page({...candidate, session:passage.session}, "rr.clear").catch(() => {});
      return;
    }
    read = begin(candidate.tabId, candidate.documentId);
    read.toolbar = candidate;
    read.requestId = requestId;
    started = await startPassage(read, passage);
  } catch {
    if (read) end(read);
  } finally {
    if (!started && candidate === toolbar && candidate.requestId === requestId)
      try { candidate.port.postMessage({type:"toolbarRejected", target:candidate.target, requestId}); } catch {}
  }
}

async function updateToolbar(message, sender) {
  if (sender.id !== chrome.runtime.id || sender.frameId !== 0 || !sender.documentId ||
      !Number.isInteger(sender.tab?.id)) return;
  const candidate = {tabId:sender.tab.id, windowId:sender.tab.windowId, documentId:sender.documentId,
    target:message.target};
  if (!message.target) {
    if (toolbar?.documentId === candidate.documentId && toolbar.target === message.previous) clearToolbar();
    return;
  }
  if (!/^[a-f0-9-]{36}$/i.test(message.target)) return;
  const version = focusVersion;
  // A content script can outlive its original URL across history.pushState().
  // Use Chrome's current foreground route, then confirm the exact originating document and target.
  const tab = await focusedTab(candidate.tabId,candidate.windowId);
  const source = message.source;
  if (!tab || !acceptsSource(tab.url,source) || version !== focusVersion) return;
  candidate.source = source;
  const same = toolbar?.documentId === candidate.documentId && toolbar.target === candidate.target;
  if (!same) {
    // Reject delayed announcements after a route or selection change in the same document.
    const state = await page(candidate, "rr.toolbarTarget");
    if (version !== focusVersion || state?.target !== candidate.target || state.source !== source) return;
    if (toolbar?.documentId === candidate.documentId && toolbar.target === candidate.target) return;
    clearToolbar();
    if (Date.now() < retryToolbarAfter) return;
    const port = chrome.runtime.connectNative(hostName);
    Object.assign(candidate, {port, startedAt:Date.now()});
    toolbar = candidate;
    port.onMessage.addListener(command => {
      if (command?.type !== "desktopPlayer") { void withPlayback(() => toolbarRead(candidate, command)); return; }
      if (candidate !== toolbar || command.target !== candidate.target || typeof command.visible !== "boolean" ||
          command.visible === candidate.desktopPlayerVisible) return;
      candidate.desktopPlayerVisible = command.visible;
      page(candidate,"rr.desktopPlayer",{target:candidate.target,visible:command.visible}).catch(() => {});
    });
    port.onDisconnect.addListener(() => {
      const reason = chrome.runtime.lastError;
      if (candidate !== toolbar) return;
      clearToolbar(candidate,false);
      if (reason && !active) {
        bridgeWarningTab = candidate.tabId;
        chrome.action.setTitle({tabId:candidate.tabId, title:bridgeFailure(reason)}).catch(() => {});
      }
      if (Date.now() - candidate.startedAt > 12000) toolbarBackoff = 3000;
      retryToolbarAfter = Date.now() + toolbarBackoff;
      toolbarBackoff = Math.min(60000, toolbarBackoff * 2);
    });
  }
  if (same && !active && bridgeWarningTab === candidate.tabId && Date.now() - toolbar.startedAt > 12000) {
    bridgeWarningTab = null;
    chrome.action.setTitle({tabId:candidate.tabId, title:defaultTitle}).catch(() => {});
  }
  toolbar.port.postMessage({type:"presence", target:candidate.target, source});
}

async function pressedInPage(message, sender) {
  if (sender.id !== chrome.runtime.id || sender.frameId !== 0 ||
      !sender.documentId || !Number.isInteger(sender.tab?.id)) return {ok: false};
  const starting = message.type === "rr.play";
  const request = starting ? ++lastPlayRequest : lastPlayRequest;
  const tab = await focusedTab(sender.tab.id,sender.tab.windowId);
  const site = tab && siteOf(tab.url);
  if (!site || request !== lastPlayRequest) return {ok:false};
  if (starting && (!acceptsSource(tab.url,message.source) || message.source === "web")) return {ok:false};
  if (message.type === "rr.seek") {
    const read = active;
    if (!read?.port || !acceptsSource(tab.url,read.source) || read.session !== message.session || read.tabId !== tab.id ||
        read.documentId !== sender.documentId || !supportsOffset(message.offset, read.length)) return {ok: false};
    read.pendingCue = null;
    read.port.postMessage({type: "seek", session: read.session, offset: message.offset});
    return {ok: true};
  }
  // A click from a document just replaced by navigation must not cancel a new read.
  const candidate = {tabId: tab.id, documentId: sender.documentId, session: message.session};
  if (!(await page(candidate, "rr.validate"))?.ok || request !== lastPlayRequest) return {ok: false};
  const read = begin(tab.id, sender.documentId);
  try {
    return {ok: await startPassage(read, message)};
  } catch {
    end(read, "Could not connect to Reply Reader. Check the Windows reader and Chrome bridge.");
    return {ok: false};
  }
}

async function playerCommand(message, sender) {
  if (sender.id !== chrome.runtime.id || sender.frameId !== 0 || !sender.documentId || !Number.isInteger(sender.tab?.id))
    return {ok:false};
  const target = {tabId:sender.tab.id, windowId:sender.tab.windowId, documentId:sender.documentId};
  const starting = message.type === "rr.playerStart";
  const request = starting ? ++lastPlayRequest : lastPlayRequest;
  const tab = await focusedTab(target.tabId, target.windowId);
  const site = tab && siteOf(tab.url);
  if (!site || request !== lastPlayRequest) return {ok:false};
  if (starting) {
    const ready = await page(target,"rr.toolbarTarget");
    if (!ready?.ok || !acceptsSource(tab.url,ready.source) || request !== lastPlayRequest)
      return {ok:false, reason:"Open a readable document or select a passage."};
    const replay = message.replayTarget !== undefined;
    if (replay && message.replayTarget !== ready.target) return {ok:false,reason:"This passage changed. Press Play to read it."};
    const passage = await page(target,"rr.toolbarCapture",replay ? {target:ready.target,replay:true} : {target:ready.target});
    if (!passage?.ok) return {ok:false, reason:passage?.reason || "The passage is no longer available."};
    const currentTab = await focusedTab(target.tabId,target.windowId);
    if (!currentTab || !acceptsSource(currentTab.url,ready.source) || request !== lastPlayRequest || passage.source !== ready.source) {
      page({...target,session:passage.session},"rr.clear").catch(() => {});
      return {ok:false};
    }
    const read = begin(target.tabId,target.documentId);
    try { return {ok:await startPassage(read,passage)}; }
    catch { end(read,"Could not connect to Reply Reader. Check the Windows reader and Chrome bridge."); return {ok:false}; }
  }
  const read = active;
  if (!read?.port || read.tabId !== target.tabId || read.documentId !== target.documentId ||
      !acceptsSource(tab.url,read.source) || read.session !== message.session) return {ok:false};
  const action = message.action;
  if (action === "stop") { end(read,"",true); return {ok:true}; }
  if (action === "seek") {
    if (!supportsOffset(message.offset, read.length)) return {ok:false};
    read.pendingCue = null;
    read.port.postMessage({type:"seek",session:read.session,offset:message.offset});
  } else {
    if (!["pause","resume","skipBack","skipForward","setSpeed"].includes(action)) return {ok:false};
    const command = {type:"control",session:read.session,action};
    if (action === "setSpeed") {
      if (![0.75,1,1.35,1.65,2,2.25,2.5,3].includes(message.speed)) return {ok:false};
      command.speed = message.speed;
    }
    read.port.postMessage(command);
  }
  return {ok:true};
}

// An older loaded manifest may not grant alarms yet. Startup and focus checks
// can still discover the first release that includes the updater.
if (chrome.alarms) {
  chrome.alarms.onAlarm.addListener(alarm => { if (alarm.name === updateAlarm) void checkStagedUpdate(true); });
  // Chrome can clear alarms on restart or update. Recreate a missing alarm on
  // worker startup without delaying an existing alarm on every wake-up.
  void chrome.alarms.get(updateAlarm).then(alarm => {
    if (!alarm) return chrome.alarms.create(updateAlarm, {periodInMinutes:1});
  }).catch(() => {});
}
void checkStagedUpdate();
chrome.action.onClicked.addListener(tab => { void withPlayback(() => activate(tab)); });
chrome.runtime.onInstalled.addListener(() => { void restoreFocusedTab(); });
chrome.runtime.onStartup.addListener(() => { void restoreFocusedTab(); });
chrome.runtime.onMessage.addListener((message, sender, respond) => {
  if (message?.type === "rr.playerStart" || message?.type === "rr.playerControl") {
    withPlayback(() => playerCommand(message,sender)).then(respond,() => respond({ok:false}));
    return true;
  }
  if (message?.type === "rr.toolbarPresence") {
    updateToolbar(message, sender).then(() => respond({ok:true}), () => respond({ok:false}));
    return true;
  }
  if (message?.type === "rr.play" || message?.type === "rr.seek") {
    withPlayback(() => pressedInPage(message, sender)).then(respond, () => respond({ok: false}));
    return true;
  }
  const read = active;
  if (read && message?.type === "rr.stale" && message.session === read.session &&
      sender.id === chrome.runtime.id && sender.tab?.id === read.tabId &&
      sender.documentId === read.documentId) {
    end(read, "The passage changed. Press Read to start again.", true);
  }
});

chrome.tabs.onUpdated.addListener((id, change, tab) => {
  if (tab?.active && change.url && tab.status === "complete" && ["confluence","docs"].includes(siteOf(change.url))) {
    // Entering a page from a wiki index can reuse the document and emit only
    // a URL change. Finish an older binding check before checking the new route.
    const pending = attaching.get(id);
    if (pending) void pending.then(restoreFocusedTab, restoreFocusedTab);
    else void restoreFocusedTab();
  } else if (change.status === "complete" && tab?.active && siteOf(tab.url)) void restoreFocusedTab();
  if (change.status !== "loading" && !change.url) return;
  styledDocument.delete(id);
  if (toolbar?.tabId === id) { focusVersion++; clearToolbar(); }
  if (active?.tabId === id) end(active, "", true);
});
function closeTab(id) {
  if (bridgeWarningTab === id) bridgeWarningTab = null;
  styledDocument.delete(id);
  if (toolbar?.tabId === id) { focusVersion++; clearToolbar(); }
  if (active?.tabId === id) end(active, "", true);
}
chrome.tabs.onRemoved.addListener(closeTab);
chrome.tabs.onReplaced.addListener((_added, removed) => closeTab(removed));
chrome.tabs.onActivated.addListener(info => {
  void checkStagedUpdate();
  focusVersion++;
  if (toolbar?.windowId === info.windowId && toolbar.tabId !== info.tabId) clearToolbar();
  void restoreFocusedTab();
});
chrome.windows.onFocusChanged.addListener(windowId => {
  if (windowId !== chrome.windows.WINDOW_ID_NONE) void checkStagedUpdate();
  focusVersion++;
  if (toolbar && toolbar.windowId !== windowId) clearToolbar();
  if (windowId !== chrome.windows.WINDOW_ID_NONE) void restoreFocusedTab();
});
