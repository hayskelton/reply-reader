// Isolated Playwright browser with a silent native host for optional public page checks.
const assert = require('node:assert/strict');
const fs = require('node:fs/promises');
const os = require('node:os');
const path = require('node:path');
const {setTimeout: delay} = require('node:timers/promises');
const {chromium} = require('playwright');
const {copyChromePackage} = require('./chrome-package.cjs');
function silentNativeHost() {
    const ports = [];
    const messages = [];
    Object.defineProperty(chrome.runtime, 'connectNative', {value() {
        let receive;
        const port = {target: null, session: null, closed: false, emit(message) { receive(message); }};
        ports.push(port);
        return {
            onMessage: {addListener(fn) { receive = fn; }},
            onDisconnect: {addListener() {}},
            postMessage(message) {
                if (port.closed) throw Error('Test port already closed');
                if (message.type === 'presence') port.target = message.target;
                if (message.type === 'read') port.session = message.session;
                messages.push(message);
            },
            disconnect() { port.closed = true; }
        };
    }});
    globalThis.publicProbe = {
        messages,
        get target() { return ports.findLast(p => !p.closed && p.target)?.target; },
        press(target) {
            const requestId = crypto.randomUUID();
            ports.findLast(p => !p.closed && p.target === target).emit({type: 'toolbarRead', target, requestId});
            return requestId;
        },
        send(message) { ports.findLast(p => !p.closed && p.session === message.session).emit(message); }
    };
}

async function until(run, what) {
    const end = Date.now() + 8000;
    do {
        const result = await run();
        if (result) return result;
        await delay(50);
    } while (Date.now() < end);
    throw Error('Timed out waiting for ' + what);
}

async function withPublicBrowser(check) {
    const tmp = await fs.mkdtemp(path.join(os.tmpdir(), 'rr-public-selection-'));
    const extension = path.join(tmp,'extension');
    let context;
    try {
        const source = path.resolve(__dirname, '../chrome');
        const manifest = await copyChromePackage(source, extension);
        const background = path.join(extension,manifest.background.service_worker);
        await fs.writeFile(background,'(' + silentNativeHost.toString() + ')();\n' + await fs.readFile(background,'utf8'));
        context = await chromium.launchPersistentContext(path.join(tmp,'profile'), {
            channel:'chromium',headless:true,
            ...(process.env.RR_TEST_CHROMIUM ? {executablePath:process.env.RR_TEST_CHROMIUM} : {}),
            args:['--disable-extensions-except=' + extension,'--load-extension=' + extension]
        });
        const worker = context.serviceWorkers()[0] || await context.waitForEvent('serviceworker');
        await check(context,worker);
    } finally {
        try { if (context) await context.close(); }
        finally {
            assert.equal(path.dirname(path.resolve(tmp)), path.resolve(os.tmpdir()));
            assert.ok(path.basename(tmp).startsWith('rr-public-selection-'));
            await fs.rm(tmp,{recursive:true,force:true,maxRetries:4,retryDelay:100});
        }
    }
}
module.exports = {withPublicBrowser, until};
