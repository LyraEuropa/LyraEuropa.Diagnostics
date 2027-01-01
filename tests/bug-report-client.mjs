// SPDX-License-Identifier: EUPL-1.2
// Runs the browser modules as they ship (wwwroot/lyra-bug-report.js, lyra-bug-report-mask.js and lyra-bug-report-inert.js, copied unchanged
// into a temporary folder beside a stand-in of the page rasterizer, which needs a real page) with the few browser
// objects it reads, and Node.js's own fetch against a real local HTTP server:
// - submit() announces a stored report only when the server answers with its id: a redirect to a sign-in page (what
//   cookie authentication does for a signed-out user) is not followed and reads as 401, a 200 HTML page is a failure,
//   a 401 stays a 401;
// - a screenshot the server refuses as too large (413) is dropped and the report sent again without it, once;
// - collectState() redacts the keys of a host state (a cache keyed by address or by token) and keeps them apart;
// - the capture's mask blanks passwords, one-time codes, card fields and marked elements, those of a same-origin
//   iframe included (they are not instances of the page's Element), with all they draw, and the fields that have been
//   password fields; a marked image, canvas, frame or SVG element is left out;
// - stopDictation() returns once the last words have reached their draft, or after two seconds;
// - cancelSubmit() and the closing of the dialog stop a send: nothing is posted once cancelled, and a request on its way
//   is aborted, even when the component cannot be reached.
// No dependency: Node.js 18 or later. CI runs it.
//
//   node tests/bug-report-client.mjs
//
// Prints one line per failure and a summary line; exits with 1 when a check fails.

import { copyFileSync, mkdirSync, mkdtempSync, rmSync, writeFileSync } from 'node:fs';
import { createServer } from 'node:http';
import { tmpdir } from 'node:os';
import { dirname, join } from 'node:path';
import { fileURLToPath, pathToFileURL } from 'node:url';

const root = join(dirname(fileURLToPath(import.meta.url)), '..');
const folder = mkdtempSync(join(tmpdir(), 'lyra-bug-report-'));
copyFileSync(join(root, 'src/LyraEuropa.Diagnostics.Core/wwwroot/lyra-bug-report.js'), join(folder, 'lyra-bug-report.mjs'));
// The modules it imports keep their names: the folder says that .js files are modules.
for (const name of ['lyra-bug-report-mask.js', 'lyra-bug-report-inert.js'])
    copyFileSync(join(root, 'src/LyraEuropa.Diagnostics.Core/wwwroot', name), join(folder, name));
writeFileSync(join(folder, 'package.json'), '{ "type": "module" }');
mkdirSync(join(folder, 'lib/modern-screenshot'), { recursive: true });
// The rasterizer's stand-in: a PNG signature and a few bytes, as domToBlob returns a PNG of the page.
writeFileSync(join(folder, 'lib/modern-screenshot/modern-screenshot.mjs'),
    'export async function domToBlob(node, options) { globalThis.captureOptions = options; globalThis.rasterize?.(options); return new Blob([new Uint8Array([0x89, 0x50, 0x4e, 0x47, 0x0d, 0x0a, 0x1a, 0x0a, 1, 2, 3])], { type: "image/png" }); }\n');

// The listeners a stand-in of a document, a shadow root or an element was given, and an event handed to them.
const listening = () => {
    const given = {};
    return { given, addEventListener(type, listener) { (given[type] ??= new Set()).add(listener); } };
};
const dispatch = (root, type, ...path) => {
    for (const listener of root.given[type] ?? []) listener({ type, target: path[0], currentTarget: root, composedPath: () => [...path, root] });
};

// The browser objects the module reads.
const listeners = () => ({ addEventListener() {}, removeEventListener() {} });
Object.assign(globalThis, listeners(), {
    window: globalThis,
    location: { href: 'https://app.test/page?token=SECRETURL' },
    history: { pushState() {}, replaceState() {} },
    document: {
        title: 'Page', referrer: '', visibilityState: 'visible',
        documentElement: { clientWidth: 800, clientHeight: 600 },
        getElementById: id => globalThis.byId?.[id] ?? null, querySelector: selector => globalThis.byId?.[selector] ?? null, querySelectorAll: () => globalThis.inPage,
        nodeType: 9, defaultView: globalThis, ...listening(),
        implementation: { createHTMLDocument: () => ({ createElementNS: (namespaceURI, tag) => node(true, tag, {}, { namespaceURI }) }) },
    },
    screen: { width: 1920, height: 1080 },
    devicePixelRatio: 1, innerWidth: 800, innerHeight: 600, scrollX: 0, scrollY: 0,
    matchMedia: () => ({ matches: false }),
    getComputedStyle: element => ({ display: element.display ?? 'none', getPropertyValue: name => name === '-webkit-text-security' ? element.textSecurity ?? 'none' : '' }),
    inPage: [],
    observers: [],
    MutationObserver: class {
        watched = [];
        constructor(callback) { this.callback = callback; globalThis.observers.push(this); }
        observe(root) { this.watched.push(root); }
    },
    requestAnimationFrame: callback => setTimeout(callback, 0),
    Element: class Element {
        attachShadow() { return Object.assign(node(true, 'shadow', {}), { nodeType: 11 }); }
    },
});
Object.defineProperty(globalThis, 'navigator', { value: { userAgent: 'node', language: 'en', languages: ['en'], onLine: true }, configurable: true });

// A stand-in for an element: of the page (an instance of its Element), or of a same-origin iframe (another realm's, so
// not an instance of it).
const SVG = 'http://www.w3.org/2000/svg';
function node(page, tag, attributes, properties = {}) {
    const attribute = new Map(Object.entries(attributes));
    const values = {};
    const element = {
        nodeType: 1, localName: tag, namespaceURI: 'http://www.w3.org/1999/xhtml', type: attributes.type ?? '', value: '', children: [], parentNode: null,
        ownerDocument: Object.assign({ defaultView: globalThis }, { getElementById: globalThis.document.getElementById }),
        style: {
            values,
            getPropertyValue: name => values[name] ?? '',
            removeProperty: name => delete values[name],
            [Symbol.iterator]: () => Object.keys(values)[Symbol.iterator](),
        },
        getAttribute: name => attribute.get(name) ?? null,
        getAttributeNames: () => [...attribute.keys()],
        hasAttribute: name => attribute.has(name),
        setAttribute: (name, value) => attribute.set(name, String(value)),
        removeAttribute: name => attribute.delete(name),
        append(...nodes) {
            for (const child of nodes) child.parentNode = this;
            this.children.push(...nodes);
        },
        replaceChildren() { this.children = []; },
        ...listening(),
        getRootNode: () => globalThis.document,
        querySelectorAll() { return this.children.flatMap(child => [child, ...child.querySelectorAll('*')]); },
        querySelector(selector) { return this.querySelectorAll('*').find(child => child.hasAttribute(selector.slice(1, -1))) ?? null; },
        closest(selector) { return this.hasAttribute(selector.slice(1, -1)) ? this : this.parentNode?.closest(selector) ?? null; },
        matches: () => false,
        ...properties,
    };
    if (page) Object.setPrototypeOf(element, globalThis.Element.prototype);
    return element;
}

// The server: each path answers as a host can.
const received = [];
const server = createServer((request, response) => {
    const chunks = [];
    request.on('data', chunk => chunks.push(chunk));
    request.on('end', () => {
        const body = Buffer.concat(chunks).toString('latin1');
        received.push({ method: request.method, path: request.url, screenshot: body.includes('name="screenshot"'), marker: request.headers['x-lyra-bug-report'] });
        const json = (status, value) => {
            response.writeHead(status, { 'content-type': 'application/json; charset=utf-8' });
            response.end(JSON.stringify(value));
        };
        switch (request.url) {
            case '/redirect':
                response.writeHead(302, { location: '/signin?ReturnUrl=%2Fredirect' });
                return response.end();
            case '/signin?ReturnUrl=%2Fredirect':
            case '/html':
                response.writeHead(200, { 'content-type': 'text/html; charset=utf-8' });
                return response.end('<!DOCTYPE html><title>Sign in</title>');
            case '/unauthorized':
                response.writeHead(401);
                return response.end();
            case '/too-large':
                return received.at(-1).screenshot ? json(413, {}) : json(201, { id: 'r-2' });
            case '/created':
                return json(201, { id: 'r-1' });
            case '/silent':
                return undefined; // never answers
            default:
                response.writeHead(404);
                return response.end();
        }
    });
});
await new Promise(resolve => server.listen(0, '127.0.0.1', resolve));
const base = `http://127.0.0.1:${server.address().port}`;

let failed = 0;
let checks = 0;
const check = (condition, message) => {
    checks++;
    if (!condition) {
        failed++;
        console.log(`FAIL ${message}`);
    }
};

try {
    const module = await import(pathToFileURL(join(folder, 'lyra-bug-report.mjs')).href);
    // A field already there when the module is installed, hidden by its style.
    const present = node(true, 'input', { type: 'text' }, { textSecurity: 'disc' });
    globalThis.inPage = [present];
    module.install();
    const draft = includeScreenshot => ({ reportId: crypto.randomUUID(), description: 'It broke', voiceTranscript: null, includeScreenshot });
    const submit = async (path, includeScreenshot = false) => {
        received.length = 0;
        const shot = await module.capture('d1', null);
        check(shot.ok, `capture() failed: ${shot.error}`);
        const result = await module.submit(`${base}${path}`, 'd1', draft(includeScreenshot));
        return { result, requests: [...received] };
    };

    let { result, requests } = await submit('/redirect');
    check(result.status === 401 && result.id === null, `a redirect to the sign-in page reads as 401 without id: ${JSON.stringify(result)}`);
    check(requests.length === 1 && requests[0].method === 'POST', `the redirect is not followed: ${JSON.stringify(requests)}`);

    ({ result, requests } = await submit('/html'));
    check(result.status === 200 && result.id === null && /no report id/.test(result.error ?? ''), `a 200 HTML page is not a stored report: ${JSON.stringify(result)}`);

    ({ result } = await submit('/unauthorized'));
    check(result.status === 401 && result.id === null && result.error === 'HTTP 401', `a 401 stays a 401: ${JSON.stringify(result)}`);

    ({ result, requests } = await submit('/too-large', true));
    check(result.status === 201 && result.id === 'r-2' && result.screenshotDropped === true, `a 413 sends the report again without the screenshot: ${JSON.stringify(result)}`);
    check(requests.length === 2 && requests[0].screenshot && !requests[1].screenshot && requests.every(r => r.marker === '1'),
        `the first request carries the screenshot, the second not: ${JSON.stringify(requests)}`);

    ({ result, requests } = await submit('/created', true));
    check(result.status === 201 && result.id === 'r-1' && result.screenshotDropped === false, `a stored report has its id: ${JSON.stringify(result)}`);
    check(requests.length === 1 && requests[0].screenshot, `the screenshot goes with the report: ${JSON.stringify(requests)}`);

    // The mask, as the capture hands it to the rasterizer, on stand-ins for the cloned nodes: of the page (instances
    // of its Element) and of a same-origin iframe (another realm's, so not instances of it).
    await module.capture('d1', null);
    const mask = globalThis.captureOptions.onCloneEachNode;
    const filter = globalThis.captureOptions.filter;
    const secrets = [
        { type: 'password' }, { autocomplete: 'current-password' }, { autocomplete: 'new-password' },
        { autocomplete: 'one-time-code' }, { autocomplete: 'billing cc-number' }, { autocomplete: 'section-pay shipping\tcc-exp' },
        { autocomplete: 'cc-csc' }, { autocomplete: 'CC-NAME' }, { autocomplete: 'username webauthn current-password' },
        { 'data-lyra-sensitive': '' },
    ];
    for (const page of [true, false]) {
        const where = page ? 'page' : 'iframe';
        for (const attributes of secrets) {
            const element = node(page, 'input', attributes, { value: 'SECRET' });
            mask(element);
            check(element.value === '' && element.children.length === 0 && element.style.background === '#9e9e9e',
                `the ${where} field ${JSON.stringify(attributes)} is masked`);
        }
        const choice = node(page, 'input', { type: 'radio', autocomplete: 'cc-type', checked: '' }, { checked: true });
        mask(choice);
        check(choice.checked === false && !choice.hasAttribute('checked'), `the ${where} card choice loses its state`);
        for (const attributes of [{}, { autocomplete: 'username' }, { autocomplete: 'street-address' }, { type: 'email' }]) {
            const element = node(page, 'input', attributes, { value: 'SECRET' });
            mask(element);
            check(element.value === 'SECRET' && element.style.background === undefined && filter(element),
                `the ${where} field ${JSON.stringify(attributes)} stays`);
        }

        // What a marked element draws besides its children: its pseudo-elements (through a class of the copy), its
        // placeholder, its images.
        const marked = node(page, 'div', { 'data-lyra-sensitive': '', class: 'copied-before', placeholder: 'SECRET', title: 'SECRET', colspan: '2', style: '' });
        marked.append(node(page, 'span', {}));
        Object.assign(marked.style.values, { 'border-image-source': 'url("SECRET")', 'list-style-type': '"SECRET"', width: '10px', 'font-family': '"Arial"' });
        mask(marked);
        check(marked.children.length === 0 && marked.getAttributeNames().sort().join() === 'colspan,style,value',
            `the ${where} marked element loses its content and attributes: ${marked.getAttributeNames()}`);
        check(Object.keys(marked.style.values).sort().join() === 'font-family,width' && marked.style.listStyle === 'none',
            `the ${where} marked element loses the images and texts of its style: ${Object.keys(marked.style.values)}`);

        // A drawing the rasterizer replaces by another element, or draws from an address, is not copied at all.
        for (const tag of ['img', 'canvas', 'video', 'iframe', 'object', 'embed']) {
            check(!filter(node(page, tag, { 'data-lyra-sensitive': '' })), `the ${where} marked ${tag} is left out`);
            check(filter(node(page, tag, {})), `the ${where} unmarked ${tag} stays`);
            const inside = node(page, tag, {});
            node(page, 'div', { 'data-lyra-sensitive': '' }).append(inside);
            check(!filter(inside), `the ${where} ${tag} of a marked element is left out`);
        }
        check(!filter(node(page, 'input', { type: 'image', 'data-lyra-sensitive': '' })), `the ${where} marked image button is left out`);
        check(!filter(node(page, 'image', { 'data-lyra-sensitive': '' }, { namespaceURI: SVG })), `the ${where} marked SVG image is left out`);
        check(filter(node(page, 'image', {}, { namespaceURI: SVG })), `the ${where} unmarked SVG image stays`);
        const picture = node(page, 'picture', {});
        const drawn = node(page, 'img', {});
        picture.append(node(page, 'source', { 'data-lyra-sensitive': '' }), drawn);
        check(!filter(drawn), `the ${where} image of a marked source is left out`);
    }
    mask({ nodeType: 3 });
    check(filter({ nodeType: 3, parentNode: node(true, 'p', {}) }), 'a text stays');
    check(!filter({ nodeType: 3, parentNode: node(true, 'p', { 'data-lyra-sensitive': '' }) }), 'the text of a marked element is left out');
    check(!filter({ nodeType: 3, assignedSlot: node(true, 'slot', { 'data-lyra-sensitive': '' }), parentNode: node(true, 'x-card', {}) }),
        'the text shown by a marked slot is left out');
    check(!filter({ nodeType: 3, parentNode: { nodeType: 11, host: node(true, 'x-card', { 'data-lyra-sensitive': '' }) } }),
        'the text of the shadow root of a marked element is left out');
    // An <svg><use> draws a copy of an element found elsewhere in the page.
    const symbol = node(true, 'symbol', {}, { namespaceURI: SVG });
    symbol.append(node(true, 'text', { 'data-lyra-sensitive': '' }, { namespaceURI: SVG }));
    globalThis.byId = { card: symbol, icon: node(true, 'symbol', {}, { namespaceURI: SVG }) };
    check(!filter(node(true, 'use', { href: '#card' }, { namespaceURI: SVG })), 'the use of a marked symbol is left out');
    check(filter(node(true, 'use', { href: '#icon' }, { namespaceURI: SVG })), 'the use of an unmarked symbol stays');

    // A field that has been a password field is masked whatever its type is now, wherever it was added; so is a field
    // hidden by its style. The page's own field only carries the mark during the capture.
    const observer = globalThis.observers[0];
    const show = field => { field.type = 'text'; field.setAttribute('type', 'text'); field.textSecurity = 'none'; };
    const styled = tag => node(true, tag, { type: 'text' }, { textSecurity: 'disc' });
    const added = node(true, 'input', { type: 'password' });
    const holder = node(true, 'div', {});
    holder.append(added);
    observer.callback([{ type: 'childList', addedNodes: [holder] }]);
    const shadowed = node(true, 'input', { type: 'password' });
    const shadow = Object.assign(node(true, 'x-login', {}), { nodeType: 11 });
    shadow.append(shadowed);
    holder.append(node(true, 'x-host', {}, { shadowRoot: shadow }));
    observer.callback([{ type: 'childList', addedNodes: [holder] }]);
    check(observer.watched.includes(shadow), 'an open shadow root is watched');
    const framed = node(false, 'input', { type: 'password' });
    const frameWindow = { getComputedStyle: globalThis.getComputedStyle, Element: class { attachShadow() { return Object.assign(node(false, 'shadow', {}), { nodeType: 11 }); } } };
    const frameDocument = Object.assign(node(false, 'html', {}), { nodeType: 9, defaultView: frameWindow });
    frameDocument.append(framed);
    const frame = node(true, 'iframe', {}, { contentDocument: frameDocument });
    dispatch(globalThis.document, 'load', frame);
    check(observer.watched.includes(frameDocument), 'the document of a same-origin iframe is watched');
    const switched = node(true, 'input', { type: 'text' });
    observer.callback([{ type: 'attributes', target: switched, attributeName: 'type', oldValue: 'password', addedNodes: [] }]);
    const late = new Element();
    check(late.attachShadow({ mode: 'open' }) === observer.watched.at(-1), 'a shadow root attached later is watched');
    // The same for a field hidden by its style only: present at load (above), added later, in a shadow root, in an
    // iframe, hidden later by its own class, by a style sheet that arrives, or by a class of a parent, which the use of
    // the field or the press on the button that shows it tells.
    const [styledLater, styledArea, styledInShadow, styledInFrame, styledByClass, styledBySheet, styledInUse, styledTyped, styledPressed, styledPressedInShadow] =
        ['input', 'textarea', 'input', 'input', 'input', 'input', 'input', 'input', 'input', 'input'].map(styled);
    observer.callback([{ type: 'childList', addedNodes: [styledLater, styledArea] }]);
    const styledShadow = Object.assign(node(true, 'x-key', {}), { nodeType: 11 });
    styledShadow.append(styledInShadow);
    observer.callback([{ type: 'childList', addedNodes: [node(true, 'x-key', {}, { shadowRoot: styledShadow })] }]);
    frameDocument.append(styledInFrame);
    dispatch(globalThis.document, 'load', frame);
    observer.callback([{ type: 'attributes', target: styledByClass, attributeName: 'class', oldValue: '', addedNodes: [] }]);
    globalThis.inPage = [styledBySheet];
    dispatch(globalThis.document, 'load', node(true, 'link', {}));
    dispatch(globalThis.document, 'focusin', styledInUse);
    dispatch(globalThis.document, 'input', styledTyped);
    globalThis.inPage = [styledPressed];
    dispatch(globalThis.document, 'pointerdown', node(true, 'button', {}));
    styledShadow.append(styledPressedInShadow);
    dispatch(globalThis.document, 'click', node(true, 'button', {}), styledShadow);
    globalThis.inPage = [];
    // An iframe has its own Element: a shadow root its scripts attach after it loaded is watched too.
    const framedElement = Object.create(frameDocument.defaultView.Element.prototype);
    check(framedElement.attachShadow({ mode: 'open' }) === observer.watched.at(-1), 'a shadow root attached later in an iframe is watched');
    const unseen = {
        added, shadowed, framed, switched, present, styledLater, styledArea, styledInShadow, styledInFrame, styledByClass, styledBySheet,
        styledInUse, styledTyped, styledPressed, styledPressedInShadow,
    };
    for (const field of Object.values(unseen)) show(field);
    const hidden = styled('input');
    for (const [name, field] of Object.entries({ ...unseen, hidden })) {
        globalThis.rasterize = options => {
            check(options.filter(field), `the ${name} field is copied`);
            const copy = node(true, 'input', Object.fromEntries(field.getAttributeNames().map(key => [key, field.getAttribute(key)])), { value: 'SECRET' });
            options.onCloneEachNode(copy);
            check(copy.value === '', `the ${name} field, once a password or hidden, is masked`);
        };
        await module.capture('d1', null);
        check(!field.getAttributeNames().some(key => key.startsWith('data-lyra')), `the ${name} field of the page carries no mark after the capture`);
    }
    globalThis.rasterize = null;

    // Dictation: stopDictation() returns after the last words, or gives up on them; everything carries its draft.
    const recognitions = [];
    globalThis.SpeechRecognition = class {
        constructor() { recognitions.push(this); }
        start() { this.started = true; }
        stop() { this.stopped = true; }
        abort() { this.aborted = true; this.onend(); }
        say(text) { this.onresult({ resultIndex: 0, results: [Object.assign([{ transcript: text }], { isFinal: true })] }); }
    };
    const calls = [];
    const component = { invokeMethodAsync: async (...args) => { calls.push(args); } };
    const pause = ms => new Promise(resolve => setTimeout(resolve, ms));
    await module.startDictation(component, 'en', 'd5');
    let stopped = false;
    let stopping = module.stopDictation()?.then(() => { stopped = true; });
    await pause(50);
    check(recognitions[0].stopped && !stopped, 'stopDictation() waits for the end of the recognition');
    recognitions[0].say('last words');
    recognitions[0].onend();
    await stopping;
    check(JSON.stringify(calls) === '[["OnDictation","d5","last words",""],["OnDictationEnded","d5"]]',
        `the last words reach their draft before the stop returns: ${JSON.stringify(calls)}`);
    await module.startDictation(component, 'en', 'd6');
    const started = performance.now();
    await module.stopDictation();
    const waited = performance.now() - started;
    check(waited > 1500 && waited < 5000 && recognitions[1].aborted && !recognitions[1].onresult,
        `a recognition that never ends is given up on after two seconds: ${waited} ms`);
    await module.stopDictation();

    // Closing the dialog cancels in the browser, and a component out of reach is said in the console, not thrown.
    const rejections = [];
    const rejected = reason => rejections.push(reason);
    process.on('unhandledRejection', rejected);
    const warnings = [];
    const warn = console.warn;
    console.warn = (...args) => warnings.push(args.join(' '));
    let close;
    const dialog = { dataset: {}, showModal() { this.open = true; }, addEventListener: (_, listener) => { close = listener; } };
    module.showDialog(dialog, { invokeMethodAsync: async () => { throw new Error('no connection'); } }, 'd7');
    received.length = 0;
    const closing = module.submit(`${base}/silent`, 'd7', draft(false));
    for (let i = 0; i < 500 && received.length === 0; i++) await pause(10);
    close();
    const closed = await Promise.race([closing, pause(5000).then(() => 'still sending')]);
    await pause(20);
    console.warn = warn;
    process.off('unhandledRejection', rejected);
    check(closed.status === 0 && closed.id === null, `closing the dialog aborts the send without the component: ${JSON.stringify(closed)}`);
    check(rejections.length === 0 && warnings.some(text => /did not answer OnDialogClosed.*no connection/.test(text)),
        `the lost component is said in the console: ${rejections.length} rejection(s), ${JSON.stringify(warnings)}`);

    // While Blazor shows that the connection is lost, nothing is sent to the component; all of it goes once it is back,
    // in order.
    const classes = (...names) => ({ classList: { contains: name => names.includes(name) } });
    const own = (...names) => ({ 'components-reconnect-modal': { display: 'block', ...classes(...names.map(name => `components-reconnect-${name}`)) } });
    const builtIn = visible => ({ 'components-reconnect-modal': { display: 'block', ...classes(), shadowRoot: { querySelector: selector => visible && selector === '.components-reconnect-visible' ? {} : null } } });
    for (const shown of [builtIn(true), ...['show', 'retrying', 'failed', 'paused', 'resume-failed', 'rejected'].map(name => own(name)), own('show', 'retrying')]) {
        calls.length = warnings.length = 0;
        const reopened = { dataset: {}, showModal() {}, addEventListener: (_, listener) => { close = listener; } };
        module.showDialog(reopened, component, 'd8');
        await module.startDictation(component, 'en', 'd8');
        globalThis.byId = shown;
        console.warn = (...args) => warnings.push(args.join(' '));
        recognitions.at(-1).say('one');
        recognitions.at(-1).say('two');
        close();
        recognitions.at(-1).onend();
        let answered = false;
        const answer = module.submit(`${base}/created`, 'd8', draft(false)).then(value => { answered = true; return value; });
        await pause(400);
        check(calls.length === 0 && !answered && warnings.length === 1 && /connection to the server is lost/.test(warnings[0]),
            `nothing goes to a component out of reach, said once: ${JSON.stringify([calls, answered, warnings])}`);
        check((await module.collectState()).blazor.reconnectModalVisible === true, 'the state says the connection is lost');
        globalThis.byId = {};
        check((await answer).id === 'r-1', 'the answer of a send comes once the connection is back');
        console.warn = warn;
        check(calls.map(call => call[2] ?? call[0]).join() === 'one,two,OnDialogClosed,OnDictationEnded',
            `the calls go in order once the connection is back: ${JSON.stringify(calls)}`);
    }

    // A host's own element, hidden by something else than display, or Blazor's once the connection is back, says nothing.
    for (const [name, idle] of Object.entries({ 'before any loss': own(), 'once back': own('hide'), 'built in, once back': builtIn(false) })) {
        globalThis.byId = idle;
        warnings.length = 0;
        console.warn = (...args) => warnings.push(args.join(' '));
        const answer = await Promise.race([module.submit(`${base}/created`, 'd9', draft(false)), pause(2000).then(() => 'still waiting')]);
        console.warn = warn;
        check(answer.id === 'r-1' && warnings.length === 0, `an element that does not say the connection is lost, ${name}, delays nothing: ${JSON.stringify([answer, warnings])}`);
        check((await module.collectState()).blazor.reconnectModalVisible === false, `the state says the connection is there, ${name}`);
    }
    globalThis.byId = {};

    // Cancelling: before the request leaves (a state hook still running), nothing is posted; once on its way, the
    // request is aborted; the next send goes.
    const within = (promise, ms) => Promise.race([promise, new Promise(resolve => setTimeout(resolve, ms, 'still sending'))]);
    let release;
    window.LyraBugReport.registerState('slow', () => new Promise(resolve => { release = resolve; }));
    received.length = 0;
    let sending = module.submit(`${base}/created`, 'd2', draft(false));
    module.cancelSubmit?.('d2');
    release('done');
    let cancelled = await within(sending, 5000);
    check(received.length === 0 && cancelled.status === 0 && cancelled.id === null,
        `a send cancelled before the request posts nothing: ${received.length} request(s), ${JSON.stringify(cancelled)}`);
    window.LyraBugReport.unregisterState('slow');

    received.length = 0;
    sending = module.submit(`${base}/silent`, 'd3', draft(false));
    for (let i = 0; i < 500 && received.length === 0; i++) await new Promise(resolve => setTimeout(resolve, 10));
    module.cancelSubmit?.('d3');
    cancelled = await within(sending, 5000);
    check(cancelled.status === 0 && cancelled.id === null, `a request on its way is aborted: ${JSON.stringify(cancelled)}`);
    const again = await module.submit(`${base}/created`, 'd3', draft(false));
    check(again.id === 'r-1', `the send after a cancel goes: ${JSON.stringify(again)}`);

    // A host state keyed by address or by token: the keys lose their secrets and stay apart.
    window.LyraBugReport.registerState('cache', () => ({
        'https://api.x.com/v1?access_token=SECRET6': 'ok',
        'Bearer TOPAZ7abcdef': 1,
        'Bearer OTHER8abcdef': 2,
        'Bearer [redacted] (2)': 3,
        nested: { 'Bearer RUBY9abcdef': 'Bearer JADE0abcdef' },
    }));
    const state = await module.collectState();
    const cache = state.app.cache;
    const keys = Object.keys(cache);
    const expected = ['https://api.x.com/v1?access_token=[redacted]', 'Bearer [redacted]', 'Bearer [redacted] (2)', 'Bearer [redacted] (2) (2)', 'nested'];
    check(JSON.stringify(keys) === JSON.stringify(expected), `the state's keys are redacted and unique: ${JSON.stringify(keys)}`);
    check(cache['Bearer [redacted] (2)'] === 2, `the values follow their keys: ${JSON.stringify(cache)}`);
    const serialized = JSON.stringify(state);
    for (const secret of ['SECRET6', 'TOPAZ7', 'OTHER8', 'RUBY9', 'JADE0', 'SECRETURL'])
        check(!serialized.includes(secret), `the state keeps ${secret}`);
} catch (error) {
    failed++;
    console.log(`FAIL ${error?.stack ?? error}`);
} finally {
    server.closeAllConnections();
    await new Promise(resolve => server.close(resolve));
    rmSync(folder, { recursive: true, force: true });
}

console.log(`Browser client: ${checks} checks, ${failed} failure(s).`);
// The exit code, not process.exit(): the event loop ends on its own once the server is closed.
process.exitCode = failed === 0 ? 0 : 1;
