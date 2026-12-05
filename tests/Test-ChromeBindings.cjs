// Run with node. The real Chromium reload + native transport test lives in Test-ChromeNativeLinux.cjs.
const assert = require('node:assert/strict');
const fs = require('node:fs');
const path = require('node:path');
const vm = require('node:vm');
const manifest = require('../chrome/manifest.json');
const paragraphScripts = ['routes.js','selection.js','paragraph-controls.js','page-player.js'];
const docsScripts = ['routes.js','google-docs.js','selection.js','paragraph-controls.js','page-player.js'];

function loadScript(name, context) {
    const code = fs.readFileSync(path.join(__dirname, '../chrome', name), 'utf8');
    vm.runInContext(code, context, {filename:name});
}

function isolatedProbe(func, href) {
    // Like chrome.scripting.executeScript({func}): serialize only the function,
    // then call it without arguments in a page where no extension file has run.
    return vm.runInNewContext('(' + func.toString() + ')()', {URL,location:{href}});
}

function checkRoutes(worker, wiki) {
    const page = vm.createContext({URL,location:{href:''}});
    loadScript('routes.js',page);
    loadScript('routes.js',page); // A supported site can match both manifest registrations.
    function check(href, source, draft = false, selectionOnly = false) {
        const expected = source === null ? null : {source,draft};
        if (selectionOnly) expected.selectionOnly = true;
        page.location.href = href;
        assert.equal(worker.siteOf(href),source,href);
        for (const result of [worker.classifyReplyReaderRoute(href),page.classifyReplyReaderRoute(),
            isolatedProbe(worker.classifyReplyReaderRoute,href)]) {
            assert.deepEqual(result === null ? null : {...result},expected,href);
        }
    }
    for (const host of [wiki,'https://example.atlassian.net']) {
        for (const route of ['/wiki/spaces/TEAM/pages/3821','/wiki/spaces/TEAM/pages/3821/Plan+today',
            '/wiki/spaces/TEAM/blog/3821/Updates','/wiki/spaces/TEAM/live/3821','/wiki/pages/viewpage.action?pageId=3821']) {
            check(host + route,'confluence');
        }
        check(host + '/wiki/spaces/TEAM/pages/edit-v2/3821?draftShareId=fixture','confluence',true);
        for (const route of ['/wiki','/wiki/spaces/TEAM/overview','/wiki/spaces/TEAM/pages',
            '/wiki/spaces/TEAM/pages/edit-v2/new','/wiki/spaces/TEAM/live/notes',
            '/wiki/pages/viewpage.action','/wiki/pages/viewpage.action?pageId=unknown']) {
            check(host + route,'web',false,true);
        }
    }
    for (const host of ['http://wiki-fixture.atlassian.net','https://wiki-fixture.atlassian.net.example',
        'https://example.atlassian.net.invalid']) {
        check(host + '/wiki/spaces/TEAM/pages/3821','web');
        check(host + '/wiki/spaces/TEAM/pages/edit-v2/3821','web');
    }
    check('https://mail.google.com/mail/u/0/','gmail');
    for (const route of ['/document/d/fixture/edit','/document/u/2/d/example-id/view','/document/d/example_1/preview'])
        check('https://docs.google.com' + route,'docs');
    for (const address of ['https://docs.google.com/document/u/0/','https://docs.google.com/spreadsheets/d/fixture/edit',
        'https://docs.google.com/document/d/e/published/pub'])
        check(address,'web',false,true);
    check('https://docs.google.com.invalid/document/d/x/edit','web');
    check('https://jira-fixture.atlassian.net/browse/RR-1','jira');
    for (const route of ['/browse/RR-1','/jira/software','/issues/RR-1','/secure/Dashboard.jspa'])
        check('https://example.atlassian.net' + route,'jira');
    check('https://ordinary.example/','web');
    check('http://ordinary.example/','web');
    for (const address of ['not a URL','','chrome://settings','file:///document.html','about:blank'])
        check(address,null);
}

function event() {
    const listeners = [];
    return {addListener:cb => listeners.push(cb), emit:(...args) => listeners.map(cb => cb(...args))};
}
const drain = () => new Promise(resolve => setImmediate(resolve));

async function run() {
    const tab = {id:5, windowId:3, url:'https://mail.google.com/mail/u/0/', status:'complete', active:true};
    let focused = true, granted = true, ready = false, documentId = 'initial', replaceOnProbe = false;
    let source = 'gmail';
    let holdBindings = false, releaseBindings;
    let holdNextLookup, holdNextClear;
    const updateAlarm = 'rr.checkStagedUpdate';
    let scheduledAlarm, staged = manifest, reloads = 0, manifestFetches = 0;
    let senderUrl;
    let native, nativeOpens = 0;
    const injections = [], styles = [], warnings = [], frames = [], desktopReports = [];
    const target = '0d4a590c-3ae1-4eba-a9a1-35907eba499f';
    const runtime = {
        id:'fixture', getManifest:() => manifest, onInstalled:event(), onStartup:event(), onMessage:event(),
        getURL:file => 'chrome-extension://fixture/' + file, reload:() => { reloads++; },
        connectNative:() => {
            nativeOpens++;
            native = {onMessage:event(), onDisconnect:event(), postMessage:value => frames.push(value), disconnect:() => {}};
            return native;
        }
    };
    const chrome = {
        runtime,
        alarms:{
            onAlarm:event(), get:async name => scheduledAlarm?.name === name && scheduledAlarm,
            create:async (name, details) => { scheduledAlarm = {name,...details}; }
        },
        action:{onClicked:event(), setTitle:async value => warnings.push(value.title),
            setBadgeText:async () => {}, setBadgeBackgroundColor:async () => {}},
        tabs:{
            onActivated:event(), onUpdated:event(), onReplaced:event(), onRemoved:event(),
            query:async opts => {
                if (holdNextLookup) await holdNextLookup;
                if (opts.url) {
                    assert.deepEqual(Array.from(opts.url), manifest.content_scripts[0].matches);
                    assert.ok(opts.active && opts.lastFocusedWindow);
                    if (!granted) return [];
                }
                return [tab];
            },
            sendMessage:async (_id, msg, to) => {
                assert.equal(to.documentId, documentId);
                if (msg.type === 'rr.desktopPlayer') { desktopReports.push(msg); return {ok:true}; }
                if (msg.type === 'rr.toolbarTarget') return {ok:true, target, source};
                if (msg.type === 'rr.toolbarCapture') {
                    assert.equal(msg.target,target);
                    return {ok:true,session:'fixture-player',source,mode:'page',text:'Synthetic player body.',offset:0};
                }
                if (msg.type === 'rr.clear' && holdNextClear) await holdNextClear;
                if (['rr.validate','rr.clear','rr.playback'].includes(msg.type)) return {ok:true};
                assert.equal(msg.type, 'rr.bindings');
                if (holdBindings) {
                    holdBindings = false;
                    await new Promise(resolve => { releaseBindings = resolve; });
                    return {version:manifest.version, ready:true};
                }
                if (replaceOnProbe) { replaceOnProbe = false; documentId = 'next'; }
                if (!ready) throw Error('No receiving end');
                return {version:manifest.version, ready:true};
            }
        },
        windows:{onFocusChanged:event(), WINDOW_ID_NONE:-1, get:async () => ({focused,state:'normal'})},
        scripting:{
            executeScript:async ({target:to, files, func}) => {
                if (func) return [{documentId, result:isolatedProbe(func,tab.url)}];
                assert.deepEqual(Array.from(to.documentIds), [documentId]);
                assert.deepEqual(Array.from(files), source === 'docs' ? docsScripts : paragraphScripts);
                injections.push(documentId);
                ready = true;
            },
            insertCSS:async ({target:to, files, origin}) => {
                if (to.documentIds[0] !== documentId) throw Error('No matching document');
                assert.equal(origin, 'AUTHOR', 'Repaired tabs need a paintable custom-highlight stylesheet.');
                assert.deepEqual(Array.from(files), ['highlight.css']);
                styles.push(documentId);
            }
        }
    };
    const worker = vm.createContext({chrome, URL, location:new URL('chrome-extension://fixture/background.js'),
        fetch:async (url, options) => {
            assert.equal(url,runtime.getURL('manifest.json'));
            assert.equal(options.cache,'no-store');
            manifestFetches++;
            return {ok:true,json:async () => { if (staged instanceof Error) throw staged; return staged; }};
        }});
    worker.importScripts = name => {
        assert.equal(name,'routes.js');
        loadScript(name,worker);
    };
    loadScript('background.js',worker);
    const wiki = 'https://wiki-fixture.atlassian.net';
    checkRoutes(worker,wiki);
    runtime.onInstalled.emit({reason:'update'});
    chrome.tabs.onActivated.emit({tabId:5,windowId:3});
    chrome.windows.onFocusChanged.emit(3);
    await drain();
    assert.deepEqual(scheduledAlarm,{name:updateAlarm,periodInMinutes:1});
    assert.equal(manifestFetches,1,'Worker startup and simultaneous focus events must share a check.');
    assert.deepEqual(injections, ['initial'], 'Concurrent lifecycle events must attach exactly once.');
    runtime.onStartup.emit();
    await drain();
    assert.equal(injections.length, 1, 'Already-bound page was reinjected.');
    ready = false;
    replaceOnProbe = true;
    runtime.onInstalled.emit({reason:'update'});
    await drain();
    assert.equal(injections.length, 1, 'The document that replaced a probed document received its scripts.');
    focused = false;
    chrome.tabs.onUpdated.emit(5, {status:'complete'}, tab);
    await drain();
    focused = true;
    granted = false;
    chrome.windows.onFocusChanged.emit(3);
    await drain();
    granted = true;
    tab.discarded = true;
    chrome.tabs.onActivated.emit({tabId:5,windowId:3});
    await drain();
    assert.equal(injections.length, 1, 'An unavailable, ungranted, or discarded tab received scripts.');
    tab.discarded = false;
    chrome.windows.onFocusChanged.emit(3);
    await drain();
    assert.deepEqual(injections, ['initial','next']);
    assert.deepEqual(styles, injections);
    assert.equal(nativeOpens, 0, 'Reattachment alone must never start a native process.');
    const pageMessage = message => new Promise(resolve => runtime.onMessage.emit(message,
        {id:runtime.id, frameId:0, documentId, tab:{...tab,url:senderUrl || tab.url}, url:senderUrl || tab.url}, resolve));
    const announce = (values = {}) => pageMessage({type:'rr.toolbarPresence',target,source,...values});
    source = 'web';
    for (const scheme of ['http','https']) {
        tab.url = scheme + '://article.example/field-notes#article';
        documentId = scheme + '-article';
        ready = false;
        runtime.onInstalled.emit({reason:'update'});
        await drain();
        assert.equal(injections.at(-1), documentId, 'An already-open ordinary page was not bound on extension reload.');
        const count = injections.length;
        chrome.windows.onFocusChanged.emit(3);
        await drain();
        assert.equal(injections.length, count, 'A ready selection-only tab was repeatedly reinjected.');
    }
    assert.equal(nativeOpens, 0, 'An ordinary page without a reported selection opened the native host.');
    // The wiki shell starts with a valid selection-only binding. A route change
    // during its probe must still attach controls to the draft without a reload.
    tab.url = wiki + '/wiki/spaces/TEAM/overview';
    documentId = 'wiki-document';
    holdBindings = true;
    chrome.tabs.onActivated.emit({tabId:5,windowId:3});
    await drain();
    assert.equal(typeof releaseBindings, 'function');
    source = 'confluence';
    tab.url = wiki + '/wiki/spaces/TEAM/pages/edit-v2/3821?draftShareId=fixture';
    ready = false;
    const beforeDraft = injections.length;
    senderUrl = wiki + '/wiki/spaces/TEAM/overview'; // The extension context was created on that route.
    chrome.tabs.onUpdated.emit(5, {url:tab.url}, tab);
    releaseBindings();
    await drain();
    assert.deepEqual(injections.slice(beforeDraft), [documentId], 'An in-place draft transition lost its controls.');
    assert.equal(nativeOpens, 0, 'Attaching controls alone opened the native host.');
    await announce();
    assert.deepEqual({...frames.at(-1)}, {type:'presence',target,source:'confluence'});
    const initialPresence = native;
    initialPresence.onMessage.emit({type:'desktopPlayer',target:'wrong-target',visible:true});
    initialPresence.onMessage.emit({type:'desktopPlayer',target,visible:'true'});
    assert.equal(desktopReports.length,0,'Unverified desktop visibility must never suppress the fallback.');
    initialPresence.onMessage.emit({type:'desktopPlayer',target,visible:true});
    assert.equal(desktopReports.at(-1).visible,true);
    const play = {type:'rr.play', source:'confluence', session:'fixture-passage', mode:'page', text:'Page content.', offset:0};
    const seek = {type:'rr.seek',session:play.session,offset:5};
    assert.equal((await pageMessage(play)).ok,true,'Same-document paragraph Play was rejected.');
    assert.equal(frames.at(-1).type,'read');
    assert.equal((await pageMessage(seek)).ok,true,'Same-document sentence navigation was rejected.');
    assert.equal(frames.at(-1).type,'seek');
    assert.equal((await pageMessage({type:'rr.playerStart'})).ok,true);
    assert.deepEqual({...frames.at(-1)}, {type:'read',session:'fixture-player',source,text:'Synthetic player body.',offset:0});
    const control = (action,fields={}) => pageMessage({type:'rr.playerControl',session:'fixture-player',action,...fields});
    for (const action of ['pause','resume','skipBack','skipForward']) {
        assert.equal((await control(action)).ok,true);
        assert.deepEqual({...frames.at(-1)},{type:'control',session:'fixture-player',action});
    }
    assert.equal((await control('setSpeed',{speed:2.5})).ok,true);
    assert.deepEqual({...frames.at(-1)},{type:'control',session:'fixture-player',action:'setSpeed',speed:2.5});
    const beforeStale = frames.length;
    assert.equal((await control('setSpeed',{speed:9})).ok,false);
    assert.equal((await control('pause',{session:play.session})).ok,false);
    assert.equal(frames.length,beforeStale,'Stale sessions and unsupported speeds must not reach native playback.');
    assert.equal((await control('stop')).ok,true);
    assert.deepEqual({...frames.at(-1)},{type:'cancel',session:'fixture-player'});
    assert.equal((await control('resume')).ok,false);
    await announce({target:null,previous:target});
    assert.equal(desktopReports.at(-1).visible,null,'Withdrawing the only visibility report must restore fallback.');
    const wikiPage = tab.url;
    tab.url = 'https://publisher.example/story';
    source = 'article';
    const beforeArticle = frames.length;
    await announce();
    assert.deepEqual({...frames[beforeArticle]}, {type:'presence',target,source}, 'An article must advertise readiness before Read.');
    const articlePort = native;
    articlePort.onMessage.emit({type:'toolbarRead',target,requestId:'article-read'});
    await drain();
    assert.equal(frames.at(-1).source,'article');
    assert.equal(frames.at(-1).type,'read');
    assert.equal((await control('stop')).ok,true);
    assert.equal((await pageMessage({...play,source,mode:'article'})).ok,true);
    assert.equal((await pageMessage(seek)).ok,true);
    assert.equal((await pageMessage({type:'rr.playerStart'})).ok,true);
    assert.equal((await control('pause')).ok,true);
    assert.equal((await control('stop')).ok,true);
    await announce({target:null,previous:target});
    tab.url = wikiPage;
    source = 'web';
    senderUrl = tab.url; // A page-created sender cannot use that old page route on the overview.
    tab.url = wiki + '/wiki/spaces/TEAM/overview';
    chrome.tabs.onUpdated.emit(5, {url:tab.url}, tab);
    const beforeWeb = nativeOpens;
    await announce({source:'confluence'});
    assert.equal(nativeOpens, beforeWeb, 'A space overview advertised itself as a Confluence page.');
    await announce({source:'article'});
    assert.equal(nativeOpens, beforeWeb, 'A space overview advertised itself as a web article.');
    assert.equal((await pageMessage(play)).ok,false);
    assert.equal((await pageMessage(seek)).ok,false);
    senderUrl = undefined;
    await announce({source:'jira'});
    assert.equal(nativeOpens, beforeWeb, 'An ordinary page was allowed to impersonate an automatic app read.');
    await announce();
    assert.equal(nativeOpens, beforeWeb + 1);
    assert.deepEqual({...frames.at(-1)}, {type:'presence',target,source:'web'}, 'The native host should receive only readiness metadata.');
    await announce({target:null,previous:target});
    await announce();
    assert.equal(nativeOpens, beforeWeb + 2, 'Withdrawing a selection did not release the old native port.');
    const beforeOldReport = desktopReports.length;
    initialPresence.onMessage.emit({type:'desktopPlayer',target,visible:true});
    assert.equal(desktopReports.length,beforeOldReport,'An obsolete port must not affect visibility.');
    native.onMessage.emit({type:'desktopPlayer',target,visible:true});
    runtime.lastError = {message:'Access to the specified native messaging host is forbidden.'};
    native.onDisconnect.emit();
    assert.equal(desktopReports.at(-1).visible,null,'A lost resident must release the browser transport.');
    delete runtime.lastError;
    await announce();
    assert.equal(nativeOpens, beforeWeb + 2, 'An immediate heartbeat respawned the failed host.');
    assert.match(warnings.at(-1), /Chrome blocked the Reply Reader bridge/);
    assert.deepEqual(manifest.host_permissions, ['http://*/*','https://*/*']);
    assert.deepEqual(manifest.content_scripts[0].js, paragraphScripts);
    assert.deepEqual(manifest.content_scripts[1].js, docsScripts);
    const canvasBinding = manifest.content_scripts.find(binding=>binding.world==='MAIN');
    assert.deepEqual(canvasBinding?.matches,['https://docs.google.com/document/*']);
    assert.deepEqual(canvasBinding.js,['docs-canvas.js']);
    assert.equal(canvasBinding.run_at,'document_start');
    assert.ok(manifest.content_scripts.every(script => !script.all_frames && !script.match_about_blank));
    const alarm = () => chrome.alarms.onAlarm.emit({name:updateAlarm});
    const [major,minor] = manifest.version.split('.').map(Number);
    const newer = {...manifest, version:`${major}.${minor+10}.0`};
    for (const invalid of [manifest, {...manifest,version:'0.10'}, {...manifest,version:'1.65536'},
        {...newer,version:newer.version+'.0.1'}, {...newer,key:'unrelated'}, {...newer,name:'other'},
        new SyntaxError('partial stage')]) {
        staged = invalid;
        alarm();
        await drain();
        assert.equal(reloads,0,'An invalid or already-loaded package triggered a reload.');
    }
    // Start from an idle worker. Suspend a click at the first Chrome API call,
    // before begin() creates a session, then deliver a newer stage twice.
    let finishLookup;
    holdNextLookup = new Promise(resolve => { finishLookup = resolve; });
    const pendingPlay = pageMessage({type:'rr.playerStart'});
    staged = newer;
    const beforeUpdate = manifestFetches;
    alarm(); alarm();
    await drain();
    assert.equal(manifestFetches,beforeUpdate+1);
    assert.equal(reloads,0,'Update interrupted an accepted Play gesture.');
    holdNextLookup = null;
    finishLookup();
    assert.equal((await pendingPlay).ok,true);
    native.onMessage.emit({type:'status',session:'fixture-player',state:'paused'});
    alarm();
    await drain();
    assert.equal(reloads,0,'Update interrupted a paused session.');
    // A rolled-back stage must be re-checked before activation.
    staged = manifest;
    native.onMessage.emit({type:'clear',session:'fixture-player',completed:true});
    await drain();
    assert.equal(reloads,0,'A withdrawn stage was activated after the read.');
    assert.equal((await pageMessage({type:'rr.playerStart'})).ok,true);
    staged = newer;
    alarm();
    await drain();
    assert.equal(reloads,0);
    let finishClear;
    holdNextClear = new Promise(resolve => { finishClear = resolve; });
    native.onMessage.emit({type:'clear',session:'fixture-player',completed:true});
    await drain();
    assert.equal(reloads,0,'Reload discarded the final message to the page.');
    finishClear();
    await drain();
    assert.equal(reloads,1,'Completed work must release the deferred update.');
    alarm();
    assert.equal((await pageMessage({type:'rr.playerStart'})).ok,false);
    await drain();
    assert.equal(reloads,1);
    // If Chrome starts the staged JS under an older manifest before the first
    // upgrade, the worker must survive its still-missing alarms permission.
    let bootstrapReloads = 0;
    const oldRuntime = {...runtime, getManifest:() => ({...manifest, version:'1.6.0'}),
        reload:() => { bootstrapReloads++; }};
    const bootstrap = vm.createContext({chrome:{...chrome,runtime:oldRuntime,alarms:undefined},fetch:worker.fetch});
    bootstrap.importScripts = name => loadScript(name,bootstrap);
    staged = manifest;
    loadScript('background.js',bootstrap);
    await drain();
    assert.equal(bootstrapReloads,1);
    console.log('Chrome binding recovery, route handling, native readiness, and deferred automatic update checks passed.');
}
run().catch(error => { console.error(error); process.exitCode = 1; });
