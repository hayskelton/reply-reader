// Hosted Windows only. Run through Test-CloudWindowsToolbar.ps1 -HostedDesktop.
const assert = require('node:assert/strict');
const {spawn, execFile} = require('node:child_process');
const {promisify} = require('node:util');
const fs = require('node:fs/promises');
const path = require('node:path');
const {setTimeout: delay} = require('node:timers/promises');
const {chromium} = require('playwright');

const execute = promisify(execFile);
const [reader, driver, extension, scratch, settings] = process.argv.slice(2);
const switchTest = process.argv.includes('--switch');
const host = 'com.replyreader.chrome';
const extensionId = 'ajkdkageimbgbfbcfpjpajlebbejdcek';
const cases = [
    {source:'gmail', label:'Gmail message', url:'https://mail.google.com/mail/u/0/#inbox/fixture',
     body:'This synthetic message contains just the email body.'},
    {source:'jira', label:'Jira issue', url:'https://jira-fixture.atlassian.net/browse/RR-1',
     body:'Review this synthetic issue description and confirm the result.'},
    {source:'confluence', label:'Confluence page', url:'https://reader-fixture.atlassian.net/wiki/spaces/RR/pages/314159/Synthetic-brief',
     heading:'Published operations brief', body:'Confirm the published checklist with the field team.'},
    {source:'article', label:'Web article', url:'https://example.test/field-notes/river-walk',
     heading:'A walk along the river',
     paragraphs:[
         'The walking trail follows the south bank of the river. Each morning the survey team counts the birds resting on the quiet stretches of water.',
         'By early summer, the willows shade most of the gravel path. Visitors can watch the nesting birds from the footbridge without disturbing them.'
     ]},
    {source:'web', label:'Chrome selection', url:'https://reader.example.test/how-it-works'}
];

const articleHeading = 'HOW IT WORKS';
const articleIntro = 'Follow these four steps in the practice exercise.';
const cards = [
    ['01', 'PICK', 'Choose a sample plan from the practice board.'],
    ['02', 'TRADE', 'Record a simulated move in the journal.'],
    ['03', 'PASS', 'Compare the result with the practice goal.'],
    ['04', 'GET PAID', 'Finish the exercise and review the example payout.']
];
const articleText = [articleHeading, articleIntro, ...cards.flat()].join(' ');

function articleFixture() {
    return '<!doctype html><meta charset="utf-8"><title>RR cloud web</title>' +
        '<style>.steps{display:grid;grid-template-columns:repeat(4,1fr);gap:12px}</style>' +
        '<nav>Home Help</nav><main><p>Introduction before the selection.</p>' +
        '<section id="how-it-works"><h2>' + articleHeading + '</h2><p>' + articleIntro + '</p>' +
        '<div class="steps">' + cards.map(([number, heading, sentence]) =>
            '<article><div>' + number + '</div><h3>' + heading + '</h3><p>' + sentence + '</p></article>'
        ).join('') + '</div></section><section><h2>Challenge plans</h2>' +
        '<p>Comparison details after the selection.</p></section></main><footer>Example footer</footer>';
}

async function selectArticle(page) {
    await page.evaluate(() => {
        const section = document.getElementById('how-it-works');
        const range = document.createRange();
        const start = section.querySelector('h2').firstChild;
        const end = section.querySelector('article:last-child p').firstChild;
        range.setStart(start, 0);
        range.setEnd(end, end.length);
        const selection = getSelection();
        selection.removeAllRanges();
        selection.addRange(range);
    });
}

async function events() {
    const result = [];
    for (const file of await fs.readdir(settings)) {
        if (!/^events-\d{4}-\d{2}\.jsonl$/.test(file)) continue;
        const content = await fs.readFile(path.join(settings, file), 'utf8');
        for (const line of content.trimEnd().split('\n')) {
            try { result.push(JSON.parse(line.replace(/^\uFEFF/, ''))); }
            catch { /* The resident may be appending a line; read again on the next poll. */ }
        }
    }
    return result;
}

async function waitFor(check, message, timeout = 15000) {
    const end = Date.now() + timeout;
    while (Date.now() < end) {
        const result = await check();
        if (result) return result;
        await delay(120);
    }
    throw Error(message);
}

async function verifySelectionChanges(context, page, url, session) {
    async function waitForState(state, after = 0) {
        return waitFor(async () => {
            const last = (await events()).filter(e => e.event === 'target' && e.session === session).at(-1);
            return last?.seq > after && last.state === state &&
                (state !== 'Ready' || last.app === 'web') && last;
        }, 'Native toolbar did not reach ' + state + ' for the article selection.');
    }
    // Once the failed speech attempt has released the tile, change only the browser selection.
    await selectArticle(page);
    const ready = await waitForState('Ready');
    await page.evaluate(() => getSelection().removeAllRanges());
    const cleared = await waitForState('NoBrowserPassage', ready.seq);
    await selectArticle(page);
    const restored = await waitForState('Ready', cleared.seq);
    const other = await context.newPage();
    try {
        await other.goto(url);
        await other.bringToFront();
        assert.equal(await other.evaluate(() => getSelection().toString()), '');
        const switched = await waitForState('NoBrowserPassage', restored.seq);
        await page.bringToFront();
        await waitForState('Ready', switched.seq);
    } finally {
        await other.close();
    }
    console.log('Chrome selection cleared and returned on deselection, reselection and tab switching.');
}

// This read-only probe does not announce the target to the resident.
async function documentTarget(worker) {
    return worker.evaluate(async () => {
        const [tab] = await chrome.tabs.query({active:true, lastFocusedWindow:true});
        const state = await chrome.tabs.sendMessage(tab.id, {type:'rr.toolbarTarget'});
        return state?.target;
    }).catch(() => null);
}

function html(item, inbox) {
    if (item.source === 'web') return articleFixture();
    if (item.source === 'article') {
        return '<!doctype html><meta charset="utf-8"><title>RR cloud article</title><nav>Latest news and events</nav>' +
            '<main><article><h1>' + item.heading + '</h1>' + item.paragraphs.map(p => '<p>' + p + '</p>').join('') +
            '</article><aside>Other walks nearby</aside></main><footer>Privacy and terms</footer>';
    }
    if (item.source === 'confluence') {
        return '<!doctype html><meta charset="utf-8"><title>RR cloud confluence</title>' +
            '<nav>Spaces and recent activity</nav><main id="ak-main-content"><h1 id="title-text">' + item.heading + '</h1>' +
            '<div class="ak-renderer-document"><p>' + item.body + '</p></div>' +
            '<section aria-label="Comments"><p>Separate discussion of the checklist.</p></section>' +
            '</main><aside>Related pages</aside>';
    }
    const figures = '<table><thead><tr><th>Code<button>Sort codes</button></th><th>Amount</th></tr></thead>' +
        '<tbody><tr><td><a href="#private-code">EXAMPLE</a></td><td>−$27.50</td></tr>' +
        '<tr hidden><td>Old row</td><td>$999</td></tr></tbody></table>';
    const body = inbox ? '<main>No message is open.</main>' : item.source === 'gmail'
        ? '<div role="main"><h2>Inbox subject</h2><div class="adn" data-message-id="fixture">' +
          '<div>From Sample Sender</div><div class="a3s"><table role="presentation"><tr><td><p>' +
          item.body + '</p></td></tr></table><p>…</p>' + (switchTest ? '' : figures) +
          '<div>Best regards,</div><div>Alex Morgan</div><div>Example Company</div>' +
          '<div><a href="mailto:alex@example.test">alex@example.test</a></div>' +
          '<footer><a href="#preferences">Manage email preferences</a></footer>' +
          '<div class="gmail_quote">Old quoted text</div></div></div></div>'
        : '<main><h1>RR-1 issue title</h1><section data-testid="issue.views.field.rich-text.description">' +
          '<h2>Description</h2><div class="ak-renderer-document"><p>...</p>' + figures +
          '<p>' + item.body + '</p></div></section>' +
          '<aside>Assignee, priority, and filters</aside></main>';
    return '<!doctype html><meta charset="utf-8"><title>RR cloud ' + item.source +
        '</title><nav>Inbox Projects Settings</nav>' + body;
}

async function test(item) {
    const marker = 'RR cloud ' + item.source;
    const resident = spawn(reader, ['--quiet'], {stdio:'ignore', cwd:scratch});
    let context, page, worker;
    const tile = async (op, label = '') => {
        const {stdout} = await execute(driver, [op, String(resident.pid), marker, label], {
            windowsHide:true, timeout:32000
        });
        console.log(stdout.trim());
    };
    try {
        const before = new Set((await events()).filter(row => row.event === 'read_summary').map(row => row.read_id));
        context = await chromium.launchPersistentContext(path.join(scratch, 'profile-' + (switchTest ? 'switch' : item.source)), {
            channel:'chromium', headless:false, viewport:null, ignoreDefaultArgs:['--disable-extensions'],
            args:['--enable-unsafe-extension-debugging', '--disable-background-networking', '--mute-audio']
        });
        page = context.pages()[0] || await context.newPage();
        await page.goto('chrome://extensions/');
        const developerMode = page.locator('cr-toggle#devMode');
        if (!await developerMode.evaluate(control => control.checked)) await developerMode.click();
        await page.locator('#loadUnpacked').waitFor({state:'visible'});
        const fixtureURL = new URL(item.url);
        // Fragments are client-side. All page requests stay inside the synthetic fixtures.
        await context.route('**/*', route => {
            const url = new URL(route.request().url());
            return url.origin === fixtureURL.origin && url.pathname === fixtureURL.pathname
                ? route.fulfill({contentType:'text/html', body:html(item, item.source === 'gmail')}) : route.abort();
        });
        await page.goto(item.url);
        await page.bringToFront();
        await tile('front');
        if (item.source === 'web') await selectArticle(page);
        const cdp = await context.browser().newBrowserCDPSession();
        const unpacked = await cdp.send('Extensions.loadUnpacked', {path:extension});
        assert.equal(unpacked.id, extensionId, 'Normal unpacked install must retain the production ID.');
        await cdp.detach();
        worker = context.serviceWorkers()[0] || await context.waitForEvent('serviceworker', {timeout:15000});
        assert.equal(new URL(worker.url()).hostname, extensionId, 'Installed production extension ID');
        const ping = await worker.evaluate(host => new Promise(resolve => {
            const timer = setTimeout(() => resolve({error:'Native ping timed out'}), 10000);
            chrome.runtime.sendNativeMessage(host, {type:'ping'}, value => {
                clearTimeout(timer);
                const error = chrome.runtime.lastError?.message;
                resolve(error ? {error} : value);
            });
        }), host);
        assert.equal(ping?.type, 'pong', 'Chrome could not launch and exchange frames with the installed host: ' + JSON.stringify(ping));
        console.log(item.source + ': Chrome-launched native host returned pong.');
        if (item.source === 'gmail') {
            await waitFor(async () => (await events()).some(e => e.event === 'target' && e.state === 'NoBrowserPassage'),
                'The empty inbox never reached NoBrowserPassage.');
            await page.evaluate(markup => {
                document.body.innerHTML = new DOMParser().parseFromString(markup, 'text/html').body.innerHTML;
            }, html(item, false));
        } else if (item.source === 'jira') {
            const original = await waitFor(() => documentTarget(worker), 'Original issue document has no target.');
            const marker = await page.evaluate(() => window.cloudDocument = crypto.randomUUID());
            await worker.evaluate(() => { setTimeout(() => chrome.runtime.reload(), 100); });
            await waitFor(async () => {
                for (const current of context.serviceWorkers()) {
                    if (new URL(current.url()).hostname !== extensionId) continue;
                    const restored = await documentTarget(current);
                    if (restored && restored !== original) {
                        worker = current;
                        return true;
                    }
                }
                return false;
            }, 'The open Jira document did not recover after extension reload.', 25000);
            assert.equal(await page.evaluate(() => window.cloudDocument), marker, 'Reload discarded the open issue document.');
            console.log('Jira content scripts recovered in the original document after an extension reload.');
        }
        if (item.source === 'web') {
            assert.equal(await page.evaluate(() => getSelection().toString().replace(/\s+/gu, ' ').trim()),
                articleText, 'The user selection must survive enabling the extension on an open article.');
        } else {
            assert.equal(await page.evaluate(() => getSelection().toString()), '', 'The app must start without a text selection.');
        }
        // Observe the actual capture reply to the tile command without modifying the capture,
        // native port, or promise returned to the production worker.
        await worker.evaluate(() => {
            const send = chrome.tabs.sendMessage.bind(chrome.tabs);
            Object.defineProperty(chrome.tabs, 'sendMessage', {value:(...args) => {
                const delivery = send(...args);
                if (args[1]?.type === 'rr.toolbarCapture')
                    delivery.then(passage => { globalThis.cloudTileCapture = passage; }, () => {});
                return delivery;
            }});
        });
        await tile('click', item.label);
        if (switchTest) {
            await fs.writeFile(path.join(scratch, 'switch-read-clicked'), 'ok');
            const report = await waitFor(() => fs.readFile(path.join(scratch, 'switch-result.txt'), 'utf8').catch(() => ''),
                'No desktop source-switch test result.', 55000);
            assert.match(report, /^PASS /, report);
            console.log(report);
            const captured = await worker.evaluate(() => globalThis.cloudTileCapture);
            assert.equal(captured?.text.trim(), item.body);
            return;
        }
        const receipt = await waitFor(async () => (await events()).find(e =>
            e.event === 'read_summary' && !before.has(e.read_id) && e.source === 'chrome-' + item.source && e.trigger === 'tile'),
            'No resident receipt for this surface and the real tile click.');
        const captured = await worker.evaluate(() => globalThis.cloudTileCapture);
        assert.equal(captured?.source, item.source);
        if (item.source === 'web') assert.equal(captured.mode, 'selection');
        if (item.source === 'confluence' || item.source === 'article') {
            assert.equal(captured.mode, item.source === 'article' ? 'article' : 'page');
            const targets = (await events()).filter(row => row.session === receipt.session && row.event === 'target' &&
                row.app === item.source && row.seq < receipt.seq);
            const ready = targets.find(row => row.state === 'Ready');
            assert.ok(ready && targets.some(row => row.seq > ready.seq && row.state === 'Reading'),
                'The resident must report Ready and then Reading for ' + item.label + '.');
        }
        const cells = 'Code Amount EXAMPLE −$27.50';
        const expected = {
            web:[articleText], gmail:[item.body, cells], jira:[cells, item.body], confluence:[item.heading, item.body],
            article:[item.heading, ...(item.paragraphs || [])]
        }[item.source].join(' ');
        assert.equal(captured?.text.replace(/\s+/gu, ' ').trim(), expected,
            'The real tile must receive exactly the expected visible passage in order.');
        // With no key the reader makes it to its first speech passage. The captured frame above covers every row.
        const firstPassage = captured.text.trim().split(/\r?\n/u)[0].trim();
        assert.equal(receipt.chars, firstPassage.length, 'First captured passage failed to reach the speech boundary.');
        assert.equal(receipt.pace, 1);
        assert.equal(receipt.generated_s, 0);
        assert.equal(receipt.played_s, 0);
        // The executable lives alone in a new temp folder with no speech key. The pipeline
        // must reach its normal missing-key result before it would contact the voice provider.
        const closed = (await events()).find(e => e.event === 'read_ended' && e.read_id === receipt.read_id);
        assert.equal(closed?.speech_error, 'MissingApiKey', 'Unexpected stop before the local speech boundary: ' + JSON.stringify(closed));
        console.log(item.source + ': verified the complete tile capture; first passage characters=' + receipt.chars +
            ', source=' + receipt.source + ', trigger=' + receipt.trigger + ', missing test key confirmed; zero audio.');
        if (item.source === 'web') await verifySelectionChanges(context, page, item.url, receipt.session);
        if (item.source === 'jira') await tile('keyboard');
    } catch (error) {
        if (worker && page) {
            const state = await worker.evaluate(async () => {
                const [tab] = await chrome.tabs.query({active:true, lastFocusedWindow:true});
                if (!tab) return {tab:false};
                const win = await chrome.windows.get(tab.windowId);
                const target = await chrome.tabs.sendMessage(tab.id, {type:'rr.toolbarTarget'}).catch(e => ({error:e.message}));
                return {windowFocused:win.focused, source:target?.source, hasDocumentTarget:!!target?.target, error:target?.error};
            }).catch(() => null);
            console.error('Focused window and content-script diagnostics:', state);
        }
        const rows = await events().catch(() => []);
        console.error('Recent native target states:', rows.filter(e => e.event === 'target').slice(-8).map(e => [e.state, e.app]));
        throw error;
    } finally {
        try { if (context) await context.close(); }
        finally {
            if (resident.exitCode === null && resident.signalCode === null) {
                const closed = new Promise(resolve => resident.once('exit', resolve));
                resident.kill();
                await Promise.race([closed, delay(3000)]);
            }
        }
    }
}

async function main() {
    if (process.env.GITHUB_ACTIONS !== 'true' || process.env.RUNNER_ENVIRONMENT !== 'github-hosted' ||
        process.platform !== 'win32') throw Error('Requires a disposable GitHub-hosted Windows desktop.');
    for (const item of (switchTest ? cases.slice(0, 1) : cases)) await test(item);
}

main().catch(error => { console.error(error); process.exitCode = 1; });
