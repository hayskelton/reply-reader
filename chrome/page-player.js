// In-page transport for the passage owned by this document's selection binding.
(() => {
  const page = globalThis.__replyReaderSelection;
  if (!page || window !== top || globalThis.__replyReaderPagePlayer?.page === page) return;
  const old = document.querySelector(':root > [data-reply-reader-player]');
  if (old?.shadowRoot?.querySelector('[role="toolbar"][aria-label="Reply Reader"]')) old.remove();

  const speeds = [0.75, 1, 1.35, 1.65, 2, 2.25, 2.5, 3];
  const host = document.createElement('div');
  host.dataset.replyReaderPlayer = '';
  const shadow = host.attachShadow({mode:'open'});
  const style = new CSSStyleSheet();
  style.replaceSync(`
    :host { all:initial !important; display:block !important; position:fixed !important; right:12px !important;
      top:clamp(6px,23vh,200px) !important; z-index:2147483645 !important; width:38px !important; height:auto !important;
      margin:0 !important; padding:0 !important; border:0 !important; pointer-events:none !important; color-scheme:light; }
    *,*::before,*::after { box-sizing:border-box; }
    [hidden] { display:none !important; }
    .rail { position:relative; display:flex; flex-direction:column; align-items:stretch; gap:6px; pointer-events:auto;
      color:#18242e; font:500 14px/1.25 system-ui,sans-serif; }
    .capsule,.panel,.note { background:#fff; border:1px solid #dce0e4; box-shadow:0 3px 12px #18243028; }
    .capsule { display:grid; padding:3px 0; border-radius:20px; justify-items:center; }
    button { margin:0; border:0; padding:0; background:transparent; color:inherit; font:inherit; cursor:pointer; touch-action:manipulation; }
    .capsule button { display:grid; place-items:center; width:32px; height:34px; border-radius:15px; }
    button:hover { background:#eef1f4; }
    button:focus-visible,input:focus-visible { outline:2px solid #653f98; outline-offset:-2px; }
    button:disabled { color:#71808b; cursor:wait; }
    .extra { position:absolute; inset:calc(100% + 6px) 0 auto; opacity:0; visibility:hidden; pointer-events:none;
      transform:translateY(-3px); transition:opacity 110ms ease,transform 110ms ease,visibility 0s 110ms; }
    .extra::before { content:''; position:absolute; inset:-8px 0 auto; height:8px; }
    .rail:is(:hover,:focus-within,.open) .extra { visibility:visible; opacity:1; pointer-events:auto;
      transform:none; transition-delay:0s; }
    @media (prefers-reduced-motion:reduce) { .extra { transition:none; transform:none; } }
    .time { position:absolute; bottom:calc(100% + 3px); right:0; padding:1px 3px; border-radius:4px; background:#fffffff2;
      color:#17212a; font:600 12px/1.4 system-ui,sans-serif; font-variant-numeric:tabular-nums; }
    .scope { position:absolute; right:calc(100% + 6px); top:0; white-space:nowrap; padding:3px 6px; border-radius:5px;
      background:#fffffff5; color:#354350; font:500 12px/1.25 system-ui,sans-serif; pointer-events:none; }
    .play { width:0; height:0; margin-left:2px; border-block:7px solid transparent; border-left:11px solid currentColor; }
    .pause { width:12px; height:14px; border-inline:4px solid currentColor; border-radius:1px; }
    .replay::before { content:'⟳'; font:23px/1 system-ui,sans-serif; }
    .passage-replay { position:fixed; display:grid; place-items:center; width:28px; height:28px;
      border:1px solid #dce0e4; border-radius:50%; background:#fff; color:#18242e; box-shadow:0 2px 6px #18243025;
      pointer-events:auto; font:20px/1 system-ui,sans-serif; }
    .stop { width:11px; height:11px; background:currentColor; border-radius:1px; }
    .waiting { width:14px; height:14px; border-radius:100%; border:2px dotted currentColor; }
    .ribbon { width:12px; height:15px; background:currentColor; clip-path:polygon(0 0,100% 0,100% 100%,50% 77%,0 100%,0 0,2px 2px,2px 77%,50% 61%,calc(100% - 2px) 77%,calc(100% - 2px) 2px,2px 2px); }
    .saved .ribbon { color:#6e4196; clip-path:polygon(0 0,100% 0,100% 100%,50% 77%,0 100%); }
    .locator { display:grid; place-items:center; width:15px; height:15px; border:2px solid currentColor; border-radius:50%; }
    .locator::before { content:''; width:5px; height:5px; border-radius:50%; background:currentColor; }
    [aria-pressed=true] .locator { color:#654080; }
    [aria-pressed=false] .locator { border-style:dashed; }
    [aria-pressed=false] .locator::before { display:none; }
    .voice-badge { display:grid; place-items:center; width:23px; height:23px; background:linear-gradient(145deg,#665994,#673751);
      color:white; border-radius:50%; font:700 13px/1 Georgia,serif; }
    .skip { position:relative; display:grid; place-items:end center; width:22px; height:23px;
      padding-bottom:1px; font:700 9px/1 system-ui,sans-serif; }
    .skip::before { content:'↶'; position:absolute; top:-4px; left:0; width:100%; font:24px/1 system-ui,sans-serif; }
    .forward::before { content:'↷'; }
    .panel,.note { position:absolute; right:calc(100% + 8px); top:0; width:max-content; max-width:min(250px,75vw);
      max-height:65vh; overflow:auto; border-radius:12px; padding:6px; }
    .panel button,.panel label,.voice { display:block; width:100%; padding:6px 9px; text-align:left; border-radius:6px; white-space:nowrap; }
    .panel [aria-checked=true] { background:#efe8f6; font-weight:700; }
    .panel label { display:flex; align-items:center; gap:7px; cursor:pointer; }
    .panel input { margin:0; }
    .voice { color:#475561; }
    .note { width:max-content; max-width:min(260px,70vw); padding:9px 12px; }
    @media (max-height:460px) { :host { top:10px !important; } .capsule button { height:28px; } .time { bottom:auto; right:calc(100% + 4px); top:3px; } }
    @media (max-height:360px) {
      .extra { inset:0 calc(100% + 6px) auto auto; width:100%; }
      .extra::before { inset:0 -8px 0 auto; width:8px; height:auto; }
      .panel,.note,.time { right:calc(200% + 14px); }
      .scope { right:calc(200% + 14px); top:24px; }
    }
    @media (forced-colors:active) { .capsule,.panel,.note { border:1px solid ButtonText; } .ribbon,.stop { background:ButtonText; } }
`);
  shadow.adoptedStyleSheets = [style];

  function element(tag, parent, className) {
    const el = document.createElement(tag);
    if (className) el.className = className;
    parent.append(el);
    return el;
  }
  const rail = element('div', shadow, 'rail');
  rail.setAttribute('role', 'toolbar');
  rail.setAttribute('aria-label', 'Reply Reader');
  rail.setAttribute('aria-orientation', 'vertical');

  const timer = element('span', rail, 'time');
  timer.setAttribute('role', 'timer');
  timer.setAttribute('aria-label', 'Time remaining');
  const scope = element('span', shadow, 'scope');
  scope.setAttribute('role', 'note');
  scope.setAttribute('aria-label', 'Reading currently rendered pages');
  scope.textContent = 'Rendered pages';
  scope.hidden = true;
  const primary = element('div', rail, 'capsule');
  const secondary = element('div', rail, 'capsule extra');
  const speedMenu = element('div', rail, 'panel');
  speedMenu.id = 'speeds';
  speedMenu.hidden = true;
  speedMenu.setAttribute('role', 'menu');
  speedMenu.setAttribute('aria-label', 'Reading speed');
  const settings = element('div', rail, 'panel');
  settings.id = 'settings';
  settings.hidden = true;
  settings.setAttribute('role', 'group');
  settings.setAttribute('aria-label', 'Player settings');
  const notice = element('div', rail, 'note');
  notice.hidden = true;
  notice.setAttribute('role', 'status');

  let state = 'idle', session = null, ready = false, speed = null, voice = '', bookmark = null;
  let remaining = null, estimated = false, clockAt = 0, tick = 0, noteTimeout = 0;
  let follows = true, starting = false, expanded = null, replayTarget = null, renderedOnly = false;
  let desktopPlayerVisible = false;

  function button(parent, name, glyph, run) {
    const el = element('button', parent);
    el.type = 'button';
    el.setAttribute('aria-label', name);
    const icon = element('span', el);
    icon.setAttribute('aria-hidden', 'true');
    icon.textContent = glyph;
    el.addEventListener('click', event => {
      if (!event.isTrusted || event.button !== 0 || !page.connected()) return;
      event.stopPropagation();
      void run();
    });
    return el;
  }

  function showNotice(message) {
    clearTimeout(noteTimeout);
    notice.textContent = String(message || 'Reply Reader could not complete that action.').slice(0, 180);
    notice.hidden = false;
    noteTimeout = setTimeout(() => { notice.hidden = true; }, 4500);
  }
  async function send(message) {
    try {
      const reply = await chrome.runtime.sendMessage(message);
      if (!reply?.ok) throw new Error(reply?.reason || 'Reply Reader could not complete that action.');
    } catch (error) {
      if (page.connected() && (!message.session || message.session === session)) showNotice(error.message);
    }
  }
  function control(action, values = {}) {
    if (session) return send({type:'rr.playerControl', session, action, ...values});
  }
  async function start() {
    if (!ready || starting || session) return;
    starting = true;
    render();
    try { await send(replayTarget ? {type:'rr.playerStart',replayTarget} : {type:'rr.playerStart'}); }
    finally { starting = false; render(); }
  }
  const transport = button(primary, 'Play', '', () => state === 'reading' || state === 'paused'
    ? control(state === 'reading' ? 'pause' : 'resume') : start());
  const passageReplay = button(shadow, 'Replay last passage', '⟳', () => replayTarget && start());
  passageReplay.className = 'passage-replay';
  passageReplay.hidden = true;
  passageReplay.addEventListener('mousedown', event => event.preventDefault());
  const mark = button(primary, 'Bookmark position', '', () => {
    if (!session) return;
    if (bookmark !== null) return control('seek', {offset:bookmark});
    const offset = page.playerOffset?.();
    if (!Number.isSafeInteger(offset) || offset < 0) return showNotice('Wait for the first spoken word to bookmark it.');
    bookmark = offset;
    render();
  });
  mark.firstChild.className = 'ribbon';
  const quickFollow = button(primary, 'Follow on page', '', () => setFollowsOnPage(!follows));
  quickFollow.firstChild.className = 'locator';
  quickFollow.setAttribute('aria-pressed', 'true');
  const stop = button(primary, 'Stop', '', () => control('stop'));
  stop.firstChild.className = 'stop';
  const back = button(secondary, 'Back 10 seconds', '10', () => control('skipBack'));
  const forward = button(secondary, 'Forward 10 seconds', '10', () => control('skipForward'));
  back.firstChild.className = 'skip back';
  forward.firstChild.className = 'skip forward';
  const voiceButton = button(secondary, 'Voice', '', () => togglePanel('voice'));
  voiceButton.setAttribute('aria-controls', 'settings');
  voiceButton.firstChild.className = 'voice-badge';
  const pace = button(secondary, 'Reading speed', '×', () => togglePanel('speeds'));
  pace.setAttribute('aria-haspopup', 'menu');
  pace.setAttribute('aria-controls', 'speeds');
  const gear = button(secondary, 'Settings', '⚙', () => togglePanel('settings'));
  gear.setAttribute('aria-controls', 'settings');

  const rateButtons = speeds.map(rate => {
    const label = rate + '×';
    const option = button(speedMenu, label, label, () => {
      closePanel();
      void control('setSpeed', {speed:rate});
    });
    option.setAttribute('role', 'menuitemradio');
    return option;
  });
  const followLabel = element('label', settings);
  const follow = element('input', followLabel);
  follow.type = 'checkbox';
  follow.checked = true;
  followLabel.append('Follow on page');
  function setFollowsOnPage(value) {
    follows = Boolean(value);
    follow.checked = follows;
    quickFollow.setAttribute('aria-pressed', String(follows));
    page.followChanged?.(follows);
  }
  follow.addEventListener('change', event => {
    if (event.isTrusted) setFollowsOnPage(follow.checked);
  });
  const voiceInfo = element('div', settings, 'voice');
  const clearMark = button(settings, 'Clear bookmark', 'Clear bookmark', () => {
    bookmark = null;
    render();
  });

  function closePanel() {
    expanded = null;
    speedMenu.hidden = settings.hidden = true;
    rail.classList.remove('open');
    pace.setAttribute('aria-expanded', 'false');
    gear.setAttribute('aria-expanded', 'false');
    voiceButton.setAttribute('aria-expanded', 'false');
    document.removeEventListener('pointerdown', outside, true);
  }
  function outside(event) {
    if (!event.composedPath().includes(host)) closePanel();
  }
  function togglePanel(which) {
    const open = which !== expanded;
    closePanel();
    if (!open) return;
    expanded = which;
    const isSpeed = which === 'speeds';
    const panel = isSpeed ? speedMenu : settings;
    panel.hidden = false;
    (isSpeed ? pace : which === 'voice' ? voiceButton : gear).setAttribute('aria-expanded', 'true');
    rail.classList.add('open');
    document.addEventListener('pointerdown', outside, {capture:true, passive:true});
    if (shadow.activeElement) {
      (isSpeed ? rateButtons.find(option => option.getAttribute('aria-checked') === 'true') || rateButtons[0] : follow)
        .focus({preventScroll:true});
    }
  }

  // Keep the actual document caret and selected range when the mouse operates the rail.
  rail.addEventListener('mousedown', event => { if (event.button === 0) event.preventDefault(); });
  rail.addEventListener('click', event => event.stopPropagation());
  rail.addEventListener('keydown', event => {
    if (event.key === 'Escape' && expanded) {
      const opener = expanded === 'speeds' ? pace : expanded === 'voice' ? voiceButton : gear;
      closePanel();
      opener.focus({preventScroll:true});
    } else if (expanded === 'speeds' && ['ArrowUp','ArrowDown','Home','End'].includes(event.key)) {
      const i = rateButtons.indexOf(shadow.activeElement);
      const next = event.key === 'Home' ? 0 : event.key === 'End' ? speeds.length - 1 :
        (i + speeds.length + (event.key === 'ArrowUp' ? -1 : 1)) % speeds.length;
      rateButtons[next].focus({preventScroll:true});
    } else {
      event.stopPropagation();
      return;
    }
    event.preventDefault();
    event.stopPropagation();
  });
  rail.addEventListener('focusout', event => {
    if (expanded && !rail.contains(event.relatedTarget)) closePanel();
  });

  function secondsLeft() {
    if (remaining === null) return null;
    return Math.max(0, remaining - (state === 'reading' ? (performance.now() - clockAt) / 1000 : 0));
  }
  function paintTime() {
    clearTimeout(tick);
    const left = secondsLeft();
    timer.hidden = left === null || !session;
    if (timer.hidden) return;
    const whole = Math.ceil(left);
    timer.textContent = (estimated ? '~' : '') + Math.floor(whole / 60) + ':' + String(whole % 60).padStart(2, '0');
    if (state === 'reading' && whole > 0) tick = setTimeout(paintTime, Math.max(40, (left - whole + 1) * 1000));
  }

  function render() {
    if (!page.connected()) return;
    scope.hidden = !session || !renderedOnly;
    rail.hidden = desktopPlayerVisible || (!ready && !session);
    positionReplay();
    if (rail.hidden) {
      closePanel();
      if (scope.hidden && passageReplay.hidden) host.remove();
      else if (!host.isConnected) document.documentElement.append(host);
      clearTimeout(tick);
      return;
    }
    if (!host.isConnected) document.documentElement.append(host);
    const active = state === 'reading' || state === 'paused';
    const waiting = state === 'preparing' || starting;
    transport.setAttribute('aria-label', state === 'reading' ? 'Pause' : state === 'paused' ? 'Resume' : replayTarget ? 'Replay' : 'Play');
    transport.firstChild.className = waiting ? 'waiting' : state === 'reading' ? 'pause' : replayTarget ? 'replay' : 'play';
    transport.disabled = waiting;
    mark.hidden = quickFollow.hidden = !active;
    mark.setAttribute('aria-label', bookmark === null ? 'Bookmark position' : 'Go to bookmark');
    mark.classList.toggle('saved', bookmark !== null);
    back.hidden = forward.hidden = pace.hidden = !active;
    voiceButton.hidden = !active || !voice;
    voiceButton.firstChild.textContent = voice.charAt(0).toUpperCase();
    stop.hidden = !session;
    pace.firstChild.textContent = speed === null ? '×' : speed + '×';
    rateButtons.forEach((option, index) => option.setAttribute('aria-checked', String(speeds[index] === speed)));
    clearMark.hidden = bookmark === null;
    voiceInfo.textContent = voice ? 'Voice: ' + voice.charAt(0).toUpperCase() + voice.slice(1) : '';
    voiceInfo.hidden = !voiceInfo.textContent;
    paintTime();
  }

  function update(change = {}) {
    if (!page.connected()) return;
    if (typeof change.ready === 'boolean') ready = change.ready;
    if (typeof change.desktopPlayerVisible === 'boolean') desktopPlayerVisible = change.desktopPlayerVisible;
    if (change.state) {
      const nextSession = change.session || null;
      const finished = change.state === 'ended' || change.state === 'idle';
      if (finished && nextSession && session && session !== nextSession) return;
      if (!finished && nextSession && page.sessionId() !== nextSession) return;
      replayTarget = change.state === 'ended' && change.target === change.replayTarget ? change.replayTarget : null;
      if ((finished && session) || (!finished && nextSession && nextSession !== session)) {
        bookmark = null;
        remaining = null;
        speed = null;
        voice = '';
        estimated = false;
        renderedOnly = false;
        closePanel();
      } else if (remaining !== null) {
        remaining = secondsLeft();
      }
      state = change.state;
      session = finished ? null : nextSession || session;
      clockAt = performance.now();
    }
    if (session && speeds.includes(change.speed)) speed = change.speed;
    if (session && typeof change.renderedOnly === 'boolean') renderedOnly = change.renderedOnly;
    if (session && typeof change.voice === 'string' && /^[a-z0-9][a-z0-9_.:-]{0,127}$/i.test(change.voice))
      voice = change.voice;
    if (session && Number.isFinite(change.remainingSeconds) && change.remainingSeconds >= 0) {
      remaining = change.remainingSeconds;
      estimated = Boolean(change.remainingEstimated);
      clockAt = performance.now();
    }
    render();
  }

  function positionReplay() {
    const anchor = desktopPlayerVisible && !starting && !session && ready && replayTarget && page.replayPosition(replayTarget);
    passageReplay.hidden = !anchor;
    if (!anchor) return;
    passageReplay.style.left = anchor.left + 'px';
    passageReplay.style.top = anchor.top + 'px';
    if (!host.isConnected) document.documentElement.append(host);
  }
  for (const event of ['scroll','resize']) addEventListener(event,() => {
    if (page.connected() && desktopPlayerVisible && replayTarget) positionReplay();
  },{capture:true,passive:true});

  closePanel();
  globalThis.__replyReaderPagePlayer = Object.freeze({
    page, version:page.version, update, followsOnPage:() => follows, setFollowsOnPage
  });
  update(page.playerState?.() || {});
})();
