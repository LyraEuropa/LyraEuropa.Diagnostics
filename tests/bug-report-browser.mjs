// SPDX-License-Identifier: EUPL-1.2
// Takes the screenshot of a bug report in a real Chromium browser, with the browser modules and the rasterizer as they
// ship, and looks at the picture:
// - whatever a page holds, no script runs because of the capture: SVG icons drawn from a data: or blob: address, another
//   origin or a file of the application that holds a script, and the content of an iframe whose scripts are forbidden,
//   its shadow roots included; every time the capture succeeds;
// - no node of the page is cloned nor inserted as HTML, in any window, and only the elements the capture needs are made in
//   the page's document: the copy is built apart. The browser modules are read too: none of them holds such a call;
// - the capture does not request what a policy of the page, or of its iframe, blocked: an image or a font is judged by its
//   own address, not by the element or the font family that names it, and a face the page did not load is not tried;
// - nor does an icon that uses itself, icons that use one another thousands of times, or a long attribute freeze the page;
// - the icons of the page and of the application's own SVG files are on the picture, with their colours;
// - an icon does not bring back what the application marked data-lyra-sensitive.
// No dependency: Node.js 18 or later and an installed Chrome, Edge or Chromium (chromium.mjs).
//
//   node tests/bug-report-browser.mjs
//
// Prints one line per failure and a summary line; exits with 1 when a check fails.

import { readdirSync, readFileSync } from 'node:fs';
import { createServer } from 'node:http';
import { dirname, join } from 'node:path';
import { fileURLToPath } from 'node:url';
import { openBrowser } from './chromium.mjs';
import { createChecks } from './remote-assistance-site.mjs';

const { check, finish } = createChecks('Bug report screenshot in a browser');
const wwwroot = join(dirname(fileURLToPath(import.meta.url)), '../src/LyraEuropa.Diagnostics.Core/wwwroot');

const GREEN = [0, 128, 0];
const RED = [255, 0, 0];
const WHITE = [255, 255, 255];
const XMLNS = 'xmlns="http://www.w3.org/2000/svg" xmlns:xlink="http://www.w3.org/1999/xlink"';
// Runs as soon as an HTML parser or the page's document gets it, shown or not.
const TRAP = '<img xmlns="http://www.w3.org/1999/xhtml" src="data:image/png;base64,AAAA" onerror="top.fired = true"/>';
const square = (id, fill = 'green') => `<symbol id="${id}" viewBox="0 0 10 10"><rect width="10" height="10" fill="${fill}"/></symbol>`;
const trapped = `<svg ${XMLNS}><script>top.fired = true</script><foreignObject>${TRAP}</foreignObject>
    <symbol id="a" viewBox="0 0 10 10" onload="top.fired = true"><foreignObject>${TRAP}</foreignObject><rect width="10" height="10" fill="green"/></symbol></svg>`;
const inData = `data:image/svg+xml,${encodeURIComponent(trapped)}`;
const FILES = {
    '/trapped.svg': trapped,
    '/icons/sprite.svg': `<svg ${XMLNS}><defs><linearGradient id="paint"><stop stop-color="green"/></linearGradient>${square('part')}</defs>
        ${square('plain')}${square('painted', 'url(#paint)')}<symbol id="nested" viewBox="0 0 10 10"><use xlink:href="#part"/></symbol>
        </svg>`,
    '/broken.svg': '<svg><symbol id="a">',
    '/green.svg': `<svg ${XMLNS} width="100" height="100"><rect width="100" height="100" fill="green"/></svg>`,
};
// A font made for this test: its only letter, a, is a full square.
const FONT = Buffer.from(
    'd09GRgABAAAAAAJIAAoAAAAAAmgAAQAAAAAAAAAAAAAAAAAAAAAAAAAAAABPUy8yAAABZAAAADEAAABgRUFF5WNtYXAAAAGgAAAAKgAAADQADAC0Z2x5ZgAAAdQAAAAaAA' +
    'AAGgNuBeBoZWFkAAAA9AAAADYAAAA2MaY73GhoZWEAAAEsAAAAHQAAACQHCgMiaG10eAAAAZgAAAAGAAAABgPoAABsb2NhAAABzAAAAAYAAAAGAA0AAG1heHAAAAFMAAAA' +
    'FgAAACAABAAGbmFtZQAAAfAAAABLAAAAXQWVGZBwb3N0AAACPAAAAAwAAAAgAAMAAAABAAAAAQAAj59SyF8PPPUAAwPoAAAAAOdTfFIAAAAA51N8UgAA/zgD6AMgAAAAAw' +
    'ACAAAAAAAAeJxjYGRgYFb4b8HAwPyCgQFMMoJoJMAIAFE9AzQAAAB4nGNgZGBgYGJgYQDRIBYaAAABEgALAAB4nGNgZn7BOIGBlYGFgTBgRObY29vbMzAwJDIkMiv8t2Bg' +
    'YFZgOIGmXoGBAQD9jQWtAAAAA+gAAAAAAAB4nCXHQQ0AIAwAscImAQFYwxlORzI+dykmAksY/bSRsn2qfuu2PVU3Br0AAAAAAAAADQAAAAEAAP84A+gDIAADAAAVESERA+' +
    'jIA+j8GAAAAHicLYcxCsAgEMByVixC270f6UP0BTccLi4K9/9iaYaQAJEHYSGkz4vATmJDYkY4OP8OXNx1uE4r1rzrpDJwlIlRMBpOX/8CHsALPgB4nGNgZsALAAB9AAQ=', 'base64');
// Chrome freezes as soon as a page draws an icon of these files, without any screenshot: it gets a plain icon instead, and
// only a script that fetches the address gets the file.
const FETCHED = {
    '/loop.svg': `<svg ${XMLNS}><symbol id="a" viewBox="0 0 10 10"><use href="#b"/><rect width="10" height="10" fill="green"/></symbol>
        <symbol id="b" viewBox="0 0 10 10"><use href="#a"/></symbol></svg>`,
    '/bomb.svg': `<svg ${XMLNS}><symbol id="s0" viewBox="0 0 10 10"><rect width="10" height="10" fill="green"/></symbol>
        ${Array.from({ length: 25 }, (_, step) => `<symbol id="s${step + 1}"><use href="#s${step}"/><use href="#s${step}"/></symbol>`).join('')}
        ${square('a')}</svg>`,
};

async function serve(answer) {
    const server = createServer(answer);
    await new Promise(resolve => server.listen(0, '127.0.0.1', resolve));
    return { origin: `http://127.0.0.1:${server.address().port}`, close() { server.closeAllConnections?.(); server.close(); } };
}

const otherRequests = [];
const other = await serve((request, response) => {
    otherRequests.push(request.url);
    response.writeHead(200, { 'content-type': 'image/svg+xml', 'access-control-allow-origin': '*' });
    response.end(trapped);
});
let body = '';
let headers = {};
// The documents of iframes served by the application: address -> [content, headers].
const frames = {};
const requests = [];
const site = await serve((request, response) => {
    const path = request.url.split('?')[0];
    requests.push(request.url);
    const send = (type, content, more = {}) => {
        response.writeHead(200, { 'content-type': `${type}; charset=utf-8`, 'cache-control': 'no-store', ...more });
        response.end(content);
    };
    if (frames[path]) return send('text/html', `<!doctype html><html><body style="margin: 0">${frames[path][0]}</body></html>`, frames[path][1]);
    // Never answers a script: only the page's own loader gets this one.
    if (path === '/font-slow.woff' && request.headers['sec-fetch-dest'] === 'empty') return undefined;
    if (path.startsWith('/font')) return send('font/woff', FONT);
    if (path === '/import.css') return send('text/css', '@font-face { font-family: Imported; src: url(/font.woff); }');
    if (path === '/page') {
        return send('text/html', `<!doctype html><html lang="en"><head><title>Page</title><link rel="icon" href="data:,">
            <style>html { background: white; } body { margin: 0; } .icon { position: absolute; left: 0; top: 0; width: 100px; height: 100px; }</style></head><body>${body}</body></html>`, headers);
    }
    if (path === '/away.svg' || path === '/away.woff') {
        response.writeHead(302, { location: `${other.origin}/${path === '/away.svg' ? 'trapped.svg' : 'redirected.woff'}` });
        return response.end();
    }
    if (FETCHED[path]) return send('image/svg+xml', request.headers['sec-fetch-dest'] === 'empty' ? FETCHED[path] : `<svg ${XMLNS}>${square('a')}</svg>`);
    if (FILES[path]) return send('image/svg+xml', FILES[path]);
    if (path.startsWith('/module/') && !path.includes('..')) return send('text/javascript', readFileSync(join(wwwroot, path.slice('/module/'.length))));
    response.writeHead(404);
    return response.end();
});

// Notes, in the page and in each iframe it can read, every call that clones a node or inserts a text as HTML, and every
// element made in their documents.
const WATCH = `(() => {
    const cloned = [];
    const made = [];
    const undo = [];
    const replace = (target, name, change) => {
        const own = Object.getOwnPropertyDescriptor(target, name);
        if (!own) return;
        Object.defineProperty(target, name, { ...own, ...change(own) });
        undo.push(() => Object.defineProperty(target, name, own));
    };
    const watch = realm => {
        for (const [type, name] of [['Node', 'cloneNode'], ['Document', 'importNode'], ['Document', 'adoptNode'], ['Document', 'write'],
            ['Element', 'insertAdjacentHTML'], ['Element', 'setHTMLUnsafe'], ['ShadowRoot', 'setHTMLUnsafe'], ['Range', 'createContextualFragment']])
            replace(realm[type].prototype, name, ({ value }) => ({ value(...given) { cloned.push(name); return value.apply(this, given); } }));
        for (const [type, name] of [['Element', 'innerHTML'], ['Element', 'outerHTML'], ['ShadowRoot', 'innerHTML']])
            replace(realm[type].prototype, name, ({ set }) => ({ set(text) { cloned.push(name); set.call(this, text); } }));
        for (const [name, at] of [['createElement', 0], ['createElementNS', 1]])
            replace(realm.Document.prototype, name, ({ value }) => ({ value(...given) { if (this === realm.document) made.push(given[at]); return value.apply(this, given); } }));
        for (let i = 0; i < realm.length; i++) {
            try { realm[i].document; } catch (error) { if (error.name === 'SecurityError') continue; throw error; }
            watch(realm[i]);
        }
    };
    watch(window);
    return () => { undo.forEach(restore => restore()); return { cloned: [...new Set(cloned)], made: [...new Set(made)] }; };
})()`;

const CAPTURE = `(async () => {
    const module = await import('${site.origin}/module/lyra-bug-report.js');
    const watched = ${WATCH};
    const shot = await module.capture('d1', null);
    const { cloned, made } = watched();
    if (!shot.ok) return { error: shot.error, fired: !!window.fired, cloned, made };
    const image = new Image();
    image.src = shot.url;
    await image.decode();
    const canvas = document.createElement('canvas');
    canvas.width = image.width;
    canvas.height = image.height;
    const context = canvas.getContext('2d');
    context.drawImage(image, 0, 0);
    await new Promise(resolve => setTimeout(resolve, 300)); // a handler runs in a later task
    return { fired: !!window.fired, cloned, made, at: [...context.getImageData(50, 50, 1, 1).data].slice(0, 3), width: image.width };
})()`;

// Every wait has an end: a page that is frozen is a failure, and its browser goes with these tests.
const PAGE_MS = 20_000;
const within = (work, milliseconds = PAGE_MS) => {
    let timer;
    const end = new Promise((resolve, reject) => { timer = setTimeout(() => reject(new Error(`frozen for ${milliseconds} ms`)), milliseconds); });
    return Promise.race([work, end]).finally(() => clearTimeout(timer));
};
setTimeout(() => {
    console.log('FAIL the tests take more than 170 seconds');
    process.exit(1);
}, 170_000).unref();

// ---- the modules as they ship hold no call that clones a node or inserts a text as HTML ----
const UNSAFE = /\.\s*(cloneNode|importNode|adoptNode|insertAdjacentHTML|createContextualFragment|setHTMLUnsafe|parseHTMLUnsafe|write|writeln|innerHTML|outerHTML)\b|\[\s*['"`](cloneNode|importNode|innerHTML|outerHTML)|text\/html/g;
const modules = readdirSync(wwwroot, { recursive: true }).map(String).filter(name => /\.m?js$/.test(name));
check(`the browser modules are read (${modules.length})`, modules.length >= 4);
for (const name of modules) {
    const found = [...readFileSync(join(wwwroot, name), 'utf8').matchAll(UNSAFE)].map(match => match[0]);
    check(`${name} clones no node and inserts no HTML (${found})`, found.length === 0);
}

const browser = await openBrowser();
const closeTab = tab => within(tab.close(), 3000).catch(error => check(`a page closes (${error.message})`, false));
const icon = (href, name = 'href') => `<svg class="icon"><use ${name}="${href}"></use></svg>`;
const same = (color, expected) => color?.every((value, index) => Math.abs(value - expected[index]) < 8);

// What the capture makes in a document of the page: the sandbox of the default styles, the style sheet and the definitions
// of the picture, the canvases it is drawn on and the images whose address it checks.
const NEEDED = new Set(['iframe', 'style', 'defs', 'canvas', 'img']);

// Opens a page, takes its screenshot and looks at the colour in the middle of the icon. before: a script run first; policy:
// the page's own Content-Security-Policy; after: a script whose value is returned with the requests of the capture.
async function shoot(name, html, expected, before = '', { policy = '', after = '' } = {}) {
    body = html;
    headers = policy ? { 'content-security-policy': policy } : {};
    const tab = await browser.newTab();
    try {
        await within(tab.open(`${site.origin}/page`));
        if (before) await within(tab.run(before));
        check(`${name}: nothing runs before the capture`, !await within(tab.run('!!window.fired')));
        requests.length = otherRequests.length = 0;
        const shot = await within(tab.run(CAPTURE));
        check(`${name}: the capture succeeds (${shot.error ?? 'ok'})`, !shot.error && shot.width > 0);
        check(`${name}: no script runs`, !shot.fired);
        check(`${name}: nothing of the page is cloned nor inserted as HTML (${shot.cloned})`, shot.cloned.length === 0);
        const extra = shot.made.filter(made => !NEEDED.has(made));
        check(`${name}: the copy is not made in the page (${extra})`, extra.length === 0);
        check(`${name}: the picture shows ${expected} (${shot.at})`, same(shot.at, expected));
        return { requests: [...requests], others: [...otherRequests], after: after ? await within(tab.run(after)) : null };
    } catch (error) {
        check(`${name}: no error (${error.message})`, false);
        return { requests: [], others: ['not known'], after: null };
    } finally {
        await closeTab(tab);
    }
}

// The traps do work: put in the page as HTML, each one runs.
for (const [name, html] of [['the icon file', trapped], ['the image', TRAP]]) {
    body = '';
    const tab = await browser.newTab();
    await tab.open(`${site.origin}/page`);
    await tab.run(`document.createElement('div').insertAdjacentHTML('beforeend', ${JSON.stringify(html)}); new Promise(resolve => setTimeout(resolve, 300))`);
    check(`${name} inserted as HTML runs its script`, await tab.run('!!window.fired'));
    await closeTab(tab);
}

// ---- addresses that are not the application's ----
await shoot('data:', icon(`${inData}#a`), WHITE);
await shoot('data: in xlink:href', icon(`${inData}#a`, 'xlink:href'), WHITE);
await shoot('data: in capitals after spaces', icon(`&#9; ${inData.replace('data:', 'DaTa:')}#a`), WHITE);
await shoot('data: behind an empty href', `<svg class="icon"><use href="" xlink:href="${inData}#a"></use></svg>`, WHITE);
await shoot('data: in a MathML element', `<math><use href="${inData}#a"></use></math>`, WHITE);
await shoot('data: in a shadow root', '<div id="host"></div>', WHITE,
    `document.getElementById('host').attachShadow({ mode: 'open' }).innerHTML = ${JSON.stringify(`<style>.icon { position: absolute; left: 0; top: 0; width: 100px; height: 100px; }</style>${icon(`${inData}#a`)}`)}`);
await shoot('data: inside another icon', `<svg class="icon"><use href="#none"><use href="${inData}#a"></use></use></svg>`, WHITE);
await shoot('blob:', icon('#none'), WHITE,
    `document.querySelector('use').setAttribute('href', URL.createObjectURL(new Blob([${JSON.stringify(trapped)}], { type: 'image/svg+xml' })) + '#a')`);
await shoot('another origin', icon(`${other.origin}/trapped.svg#a`), WHITE);
await shoot('another origin without a scheme', icon(`${other.origin.slice(5)}/trapped.svg#a`), WHITE);
await shoot('another origin by the base address', `<base href="${other.origin}/">${icon('trapped.svg#a')}`, WHITE);
await shoot('a file that redirects to another origin', icon('/away.svg#a'), WHITE);
await shoot('an address that changes during the capture', `<svg width="0" height="0">${square('mine')}</svg>${icon('#mine')}`, GREEN,
    `{ const use = document.querySelector('use'); const styleOf = window.getComputedStyle;
       window.getComputedStyle = function (element, pseudo) { if (element === use) use.setAttribute('href', ${JSON.stringify(`${inData}#a`)}); return styleOf.call(this, element, pseudo); }; }`);

// ---- files of the application ----
await shoot('a file of the application with a script', icon('/trapped.svg#a'), GREEN);
await shoot('the same by xlink:href and a relative address', `<base href="/icons/">${icon('../trapped.svg#a', 'xlink:href')}`, GREEN);
await shoot('an icon file', icon('/icons/sprite.svg#plain'), GREEN);
await shoot('an icon file with a gradient', icon('/icons/sprite.svg#painted'), GREEN);
await shoot('an icon that uses another one', icon('/icons/sprite.svg#nested'), GREEN);
await shoot('icons that use one another in a loop', icon('/loop.svg#a'), GREEN);
await shoot('an icon beside others that draw millions of shapes', icon('/bomb.svg#a'), GREEN);
await shoot('an icon that draws millions of shapes', icon('/bomb.svg#s25'), WHITE);
await shoot('an icon file that does not exist', icon('/none.svg#a'), WHITE);
await shoot('a broken icon file', icon('/broken.svg#a'), WHITE);

// ---- icons of the page ----
const inPage = content => `<svg width="0" height="0" style="position: absolute">${content}</svg>`;
await shoot('an icon of the page', inPage(square('mine')) + icon('#mine'), GREEN);
await shoot('an icon of the page by xlink:href', inPage(square('mine')) + icon('#mine', 'xlink:href'), GREEN);
await shoot('an icon of the page by its whole address', inPage(square('mine')) + icon('/page#mine'), GREEN);
await shoot('an icon of the page under a base address', `<base href="/icons/">${inPage(square('mine'))}${icon('#mine')}`, GREEN);
await shoot('an icon of the page that uses itself', inPage(`<symbol id="mine" viewBox="0 0 10 10"><use href="#mine"/><rect width="10" height="10" fill="green"/></symbol>`) + icon('#mine'), GREEN);
await shoot('an icon whose id is no selector', inPage(square('set:1')) + icon('#set:1'), GREEN);
await shoot('an icon of a shadow root', '<div id="host"></div>', GREEN,
    `document.getElementById('host').attachShadow({ mode: 'open' }).innerHTML = ${JSON.stringify(`<style>.icon { position: absolute; left: 0; top: 0; width: 100px; height: 100px; }</style>${inPage(square('mine'))}${icon('#mine')}`)}`);
const marked = `<symbol id="secret" viewBox="0 0 10 10" data-lyra-sensitive><rect width="10" height="10" fill="red"/></symbol>`;
await shoot('an icon marked sensitive', inPage(marked) + icon('#secret'), WHITE);
await shoot('an icon that uses one marked sensitive', inPage(`${marked}<symbol id="outer" viewBox="0 0 10 10"><use href="#secret"/></symbol>`) + icon('#outer'), WHITE);
await shoot('an id that selects an element marked sensitive', inPage(marked) + icon('#none,#secret'), WHITE);

// ---- an iframe that forbids its scripts, as a mail reader does ----
const framed = (content, attributes = 'sandbox="allow-same-origin"') =>
    `<iframe class="icon" style="border: 0" ${attributes} srcdoc="${content.replaceAll('&', '&amp;').replaceAll('"', '&quot;')}"></iframe>`;
const RED_PAGE = '<div style="width: 90px; height: 90px; background: red"></div>';
await shoot('an image of an iframe without scripts', framed(`${RED_PAGE}${TRAP}`), RED);
await shoot('an image that loads in an iframe without scripts',
    framed(`${RED_PAGE}<img src="data:image/gif;base64,R0lGODlhAQABAIAAAAAAAP///yH5BAEAAAAALAAAAAABAAEAAAIBRAA7" onload="top.fired = true">`), RED);
await shoot('an iframe whose own policy forbids scripts',
    framed(`<meta http-equiv="Content-Security-Policy" content="script-src 'none'">${RED_PAGE}${TRAP}`, ''), RED);
await shoot('an icon in the shadow root of an iframe without scripts',
    framed(`${RED_PAGE}<div><template shadowrootmode="open"><svg><symbol id="deep"><foreignObject>${TRAP}</foreignObject></symbol><use href="#deep"></use></svg></template></div>`), RED);

const declared = (mode, content, clonable = 'shadowrootclonable') => `<div><template shadowrootmode="${mode}" ${clonable}><p>shadow</p>${content}</template></div>`;
const SLOW_TRAP = '<img src="/none.png" onerror="top.fired = true">';
const LOADED_TRAP = '<img src="/green.svg" width="1" height="1" onload="top.fired = true">';
const forbids = "script-src 'none'";
let frameCount = 0;
const served = (content, policy) => {
    const address = `/frame${++frameCount}`;
    frames[address] = [content, { 'content-security-policy': policy }];
    return `<iframe class="icon" style="border: 0" src="${address}"></iframe>`;
};
for (const [kind, content] of [
    ['an open shadow root', declared('open', TRAP, '')],
    ['an open shadow root that can be cloned', declared('open', TRAP)],
    ['a closed shadow root that can be cloned', declared('closed', TRAP)],
    ['nested open shadow roots that can be cloned', declared('open', declared('open', TRAP))],
    ['a closed shadow root inside an open one', declared('open', declared('closed', TRAP))],
    ['an open shadow root inside a closed one', declared('closed', declared('open', TRAP))],
    ['a shadow root with an image that fails later', declared('closed', SLOW_TRAP)],
    ['a shadow root with an image that loads', declared('closed', LOADED_TRAP)],
]) {
    await shoot(`${kind}, in an iframe whose own policy forbids scripts`,
        framed(`<meta http-equiv="Content-Security-Policy" content="${forbids}">${RED_PAGE}${content}`, ''), RED);
    await shoot(`${kind}, in an iframe served with such a policy`, served(`${RED_PAGE}${content}`, forbids), RED);
}
await shoot('a template, a nested iframe and an animation in an iframe that forbids scripts', served(`${RED_PAGE}<template>${TRAP}</template>
    <iframe srcdoc="${TRAP.replaceAll('"', '&quot;')}"></iframe><svg><set attributeName="x" to="1" onbegin="top.fired = true"/>
    <a href="#"><set attributeName="href" to="javascript:top.fired = true"/></a></svg><video src="/none.webm" onerror="top.fired = true"></video>
    <object data="/none.svg" onerror="top.fired = true"></object><details open ontoggle="top.fired = true"></details>`, forbids), RED);
await shoot('a form whose fields are named like its properties', served(`${RED_PAGE}<form onfocus="top.fired = true">${['nodeType', 'attributes', 'style', 'childNodes', 'getAttribute']
    .map(name => `<input name="${name}">`).join('')}${TRAP}</form>`, forbids), RED);

// ---- the code of the custom elements of the page ----
const started = await shoot('a custom element', '<x-card class="icon" style="background: green"></x-card>', GREEN,
    `window.started = 0; customElements.define('x-card', class extends HTMLElement { static observedAttributes = ['style']; constructor() { super(); window.started++; }
        attributeChangedCallback() { window.changed = (window.changed ?? 0) + 1; } })`, { after: '[window.started, window.changed]' });
check(`the capture starts no custom element (${started.after})`, String(started.after) === '1,1');

// ---- what the capture requests ----
const CONTENT = `<div style="width: 9px; height: 9px; background-image: url(/green.svg?style)"></div><img src="/green.svg?img">
    <svg><image href="/green.svg?image" width="9" height="9"/><use href="/icons/sprite.svg#plain"/></svg><video poster="/green.svg?poster"></video>`;
const asked = requests => requests.filter(address => /^\/(green|icons|font|import)/.test(address));
const blocked = await shoot('an iframe whose policy blocks its images', served(`${RED_PAGE}${CONTENT}`, "script-src 'none'; img-src 'none'"), RED);
check(`the capture requests no image an iframe blocks (${asked(blocked.requests)})`, blocked.requests.length > 0 && asked(blocked.requests).length === 0);
const blockedInPage = await shoot('a page whose policy blocks its images', `<div class="icon">${RED_PAGE}</div>${CONTENT}`, RED, '', { policy: 'img-src data: blob:' });
check(`the capture requests no image the page blocks (${asked(blockedInPage.requests)})`, blockedInPage.requests.length > 0 && asked(blockedInPage.requests).length === 0);
const empty = await shoot('images without an address', `<div class="icon">${RED_PAGE}</div><img><img src=""><video poster=""></video><svg><image width="9" height="9"/></svg>`, RED);
check(`an image without an address does not request the page (${empty.requests})`, !empty.requests.some(address => address.startsWith('/page')));
const noImport = await shoot('a style sheet the page does not import', `<style>@import url(/import.css);</style><div class="icon" style="font-family: Imported">${RED_PAGE}a</div>`, RED, '',
    { policy: "style-src 'unsafe-inline'" });
check(`the capture requests no style sheet the page blocks (${asked(noImport.requests)})`, noImport.requests.length > 0 && asked(noImport.requests).length === 0);
const LETTER = '<div style="position: absolute; left: 0; top: 0; font: 100px/1 Imported; color: green">a</div>';
const LOAD_FONT = "document.fonts.load('100px Imported').then(faces => faces.length)";
const imported = await shoot('the font of a style sheet the page imports', `<style>@import url(/import.css);</style>${LETTER}`, GREEN, LOAD_FONT);
// This server lets nothing be kept: the font is asked for by the page's own loader, then to be put in the picture.
const importedFiles = [...new Set(asked(imported.requests))];
check(`an imported style sheet is not requested again (${importedFiles})`, String(importedFiles) === '/font.woff');
// The page may call another origin, but takes its fonts and its images from its own only. Each case asks for a font or an
// image it forbids beside one it shows under the same name: only the one it shows is requested.
const OWN_ONLY = { policy: "font-src 'self'; img-src 'self' data: blob:; connect-src *" };
const face = (sources, more = '') => `@font-face { font-family: Imported; src: ${sources}; ${more} }`;
const away = path => `url(${other.origin}/${path})`;
const OWN = 'url(/font.woff)';
const bold = LETTER.replace('font: ', 'font: bold ').replace('left: 0', 'left: 200px');
const LOAD_BOTH = `Promise.allSettled(['', 'bold '].map(weight => document.fonts.load(weight + '100px Imported'))).then(() => 1)`;
for (const [name, css, more = '', content = LETTER] of [
    ['another weight', face(OWN) + face(away('bold.woff'), 'font-weight: bold'), '', LETTER + bold],
    ['another range', face(OWN) + face(away('greek.woff'), 'unicode-range: U+370-3FF'), '', `${LETTER}<p style="font-family: Imported">\u03b1</p>`],
    ['the first source', face(`${away('first.woff')} format("woff"), ${OWN} format("woff")`)],
    ['the last source', face(`${OWN}, ${away('last.woff')}`)],
    ['a source that redirects', face(`url(/away.woff), ${OWN}`)],
    ['the same face declared twice', face(away('twice.woff')) + face(OWN)],
    ['the same face for print', `${face(OWN)} @media print { ${face(away('print.woff'))} }`],
    ['a style sheet for print', face(OWN), `<style media="print">${face(away('sheet.woff'))}</style>`],
]) {
    const shot = await shoot(`a blocked font, ${name}`, `<style>${css}</style>${more}${content}`, GREEN, LOAD_BOTH, OWN_ONLY);
    check(`the capture requests no font the page blocks, ${name} (${shot.others})`, shot.others.length === 0);
}
const twoImages = await shoot('an image whose own style names a blocked one', `<img class="icon" src="/green.svg" style="background-image: ${away('back.svg')}">`, GREEN, '', OWN_ONLY);
check(`the capture requests no image the page blocks beside one it shows (${twoImages.others})`, twoImages.others.length === 0);

// The name of a family, as a style sheet may write it: the picture has the font of the page, and a blocked one of the same
// name is not requested. The browser writes an escaped letter and an accent back as plain letters: these two cases only
// check that such a family is embedded, they do not guard the reading of quotes and escapes.
for (const [name, family] of [
    ['a space', '"Shop Sans"'],
    ['spaces and no quotes', 'Shop   Sans'],
    ['an apostrophe', `"L'Atelier"`],
    ['an escaped apostrophe', `'L\\'Atelier'`],
    ['a comma', '"Shop, Sans"'],
    ['a backslash', '"Shop\\\\Sans"'],
    ['a quote', '"Shop\\"Sans"'],
    ['an escaped letter', 'Sh\\6f p'],
    ['a leading digit', '"1Shop"'],
    ['an escaped leading digit', '\\31 Shop'],
    ['the name of a generic family', '"serif"'],
    ['an accent', 'Été'],
]) {
    const own = face(OWN).replace('Imported', () => family);
    const blockedBold = face(away('named.woff'), 'font-weight: bold').replace('Imported', () => family);
    const text = `.named { position: absolute; top: 0; font: 100px/1 ${family}; color: green; }`;
    const shot = await shoot(`a font family with ${name}`, `<style>${own}${blockedBold}${text}</style><div class="named" style="left: 0">a</div>
        <div class="named" style="left: 200px; font-weight: bold">a</div>`, GREEN, 'document.fonts.ready.then(() => 1)', OWN_ONLY);
    check(`the capture requests no font the page blocks, a family with ${name} (${shot.others})`, shot.others.length === 0);
}

// A rule with a file and no family names no font: the capture leaves it aside, beside another one or alone.
const nameless = '@font-face { src: url(/font-nameless.woff); }';
const beside = await shoot('a font rule without a family beside a normal one', `<style>${nameless}${face(OWN)}</style>${LETTER}`, GREEN, LOAD_FONT);
check(`the capture requests no font of a rule without a family (${asked(beside.requests)})`, !beside.requests.includes('/font-nameless.woff'));
await shoot('a font rule without a family alone', `<style>${nameless}</style><div class="icon" style="background: green; font-family: Imported">a</div>`, GREEN);

// The check and the request share five seconds: a server that then says nothing does not hold the report.
const waited = await shoot('a font that is not given twice', `<style>${face('url(/font-slow.woff)')}</style>${LETTER}`, WHITE,
    `${LOAD_FONT}.then(() => { window.began = performance.now(); })`, { after: 'performance.now() - window.began' });
check(`a font that is not given twice holds the capture five seconds (${Math.round(waited.after)} ms)`, waited.after > 4000 && waited.after < 9000);

// A page with a font per range or weight: only the files it draws with are requested, each source as the sheet writes it.
const ranges = Array.from({ length: 40 }, (_, index) => face(`url("/font-${index}.woff") format("woff")`, `unicode-range: U+${(0x4000 + index).toString(16)}`)).join('');
const subsets = await shoot('a font cut in ranges', `<style>${ranges}${face('url("/font-a.woff") format("woff")', 'unicode-range: U+61')}</style>${LETTER}`, GREEN, LOAD_FONT);
check(`only the range the page draws with is requested (${[...new Set(asked(subsets.requests))]})`, String([...new Set(asked(subsets.requests))]) === '/font-a.woff');
await shoot('a font of the page itself after an unknown one', `<style>${face(`local("No such font"), url("data:font/woff;base64,${FONT.toString('base64')}") format("woff")`)}</style>${LETTER}`, GREEN, LOAD_FONT);
await shoot('a font with a quote in its address', `<style>${face(`url("/font.woff?a=\\"b\\\\c, url(d)") format("woff")`)}</style>${LETTER}`, GREEN, LOAD_FONT);
await shoot('a font under a base address', `<base href="/icons/"><style>${face('url(../font.woff)')}</style>${LETTER}`, GREEN, LOAD_FONT);
await shoot('a font inside a layer and a condition the page applies', `<style>@layer base { @media screen { @supports (display: grid) { ${face(OWN)} } } }</style>${LETTER}`, GREEN, LOAD_FONT);

// A policy reports what it blocks: the page told of its own fonts, the capture tells of nothing more.
const NOTE = `window.blocked = []; document.addEventListener('securitypolicyviolation', event => window.blocked.push(event.violatedDirective + ' ' + event.blockedURI));`;
const quiet = await shoot('a page whose font is blocked in bold', `<style>${face(OWN)}${face(away('bold.woff'), 'font-weight: bold')}</style>${LETTER}${bold}`, GREEN,
    `${LOAD_BOTH}.then(() => { ${NOTE} })`, { ...OWN_ONLY, after: 'window.blocked' });
check(`the capture reports no blocked font again (${quiet.after})`, quiet.after?.length === 0);

const noFont = await shoot('a font the page blocks', `<style>@font-face { font-family: Imported; src: url(/font.woff); }</style>${LETTER}`, WHITE, '', { policy: "font-src 'none'" });
check(`the capture requests no font the page blocks (${asked(noFont.requests)})`, noFont.requests.length > 0 && asked(noFont.requests).length === 0);

// ---- what the picture keeps ----
await shoot('an image of the page', '<img class="icon" src="/green.svg">', GREEN);
await shoot('an SVG image of the page', '<svg class="icon"><image href="/green.svg" width="100" height="100"/></svg>', GREEN);
await shoot('a background image', '<div class="icon" style="background-image: url(/green.svg)"></div>', GREEN);
await shoot('the images of an iframe without scripts', framed('<body style="margin: 0"><div style="width: 100px; height: 100px; background: url(/green.svg)"></div>'), GREEN);
await shoot('the shadow root of an iframe that forbids scripts', served(declared('open', '<div style="position: absolute; inset: 0; background: green"></div>'), forbids), GREEN);
await shoot('a canvas', '<canvas class="icon" width="10" height="10"></canvas>', GREEN,
    `{ const context = document.querySelector('canvas').getContext('2d'); context.fillStyle = 'green'; context.fillRect(0, 0, 10, 10); }`);
await shoot('a video', '<video class="icon" muted></video>', GREEN, `(async () => {
    const canvas = document.createElement('canvas');
    canvas.width = canvas.height = 100;
    const context = canvas.getContext('2d');
    const paint = () => { context.fillStyle = 'green'; context.fillRect(0, 0, 100, 100); };
    paint();
    const video = document.querySelector('video');
    video.srcObject = canvas.captureStream(30);
    setInterval(paint, 50);
    await video.play();
})()`);
await shoot('the gradient of an SVG drawing', '<svg class="icon"><defs><linearGradient id="g"><stop stop-color="green"/></linearGradient></defs><rect width="100" height="100" fill="url(#g)"/></svg>', GREEN);
await shoot('a page that forbids inline styles', '<img src="/green.svg">', GREEN, '', { policy: "default-src 'self'; img-src 'self' data: blob:" });

const trusted = await shoot('a page that only takes trusted types', inPage(square('mine')) + icon('#mine'), GREEN, '',
    { policy: "require-trusted-types-for 'script'", after: 'document.querySelectorAll("iframe").length' });
check(`the capture leaves no frame in the page (${trusted.after})`, trusted.after === 0);

// ---- long attributes that repeat an address ----
// The work of the capture's own regular expressions on a long text: one that may start anywhere can read the rest of the
// text again from each place, one that is tied to a place reads it once.
const COUNT = `{ window.work = 0; const exec = RegExp.prototype.exec; RegExp.prototype.exec = function (text) {
    const length = String(text).length - (this.global || this.sticky ? this.lastIndex : 0);
    if (length > 1000) {
        const calls = new Error().stack; // the first call that comes from a module says whose expression it is
        if (calls.startsWith('/module/lyra-', calls.indexOf('/module/'))) window.work += this.sticky || this.source.startsWith('^') ? length : length ** 2;
    }
    return exec.call(this, text); }; }`;
const repeated = count => inPage(`<symbol id="mine" viewBox="0 0 10 10"><rect fill="${'url(#'.repeat(count)}"/><rect width="10" height="10" fill="green"/></symbol>`) + icon('#mine');
const long = await shoot('an icon with a long attribute', repeated(10_000), GREEN, COUNT, { after: 'window.work' });
check(`a long attribute is read a fixed number of times (${long.after} characters for 50,000)`, long.after !== null && long.after <= 20 * 50_000);
// Eighty thousand times "url(#": minutes when the time grows with the square of the length, against 20 seconds for a page.
await shoot('an icon with a very long attribute', repeated(80_000), GREEN);
await shoot('a style with a very long address', `<div style="background-image: url(&quot;/none/${'url('.repeat(100_000)}'&quot;)"></div>${inPage(square('mine'))}${icon('#mine')}`, GREEN);

await browser.close();
site.close();
other.close();
finish();
