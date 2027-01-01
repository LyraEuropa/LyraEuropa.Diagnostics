// SPDX-License-Identifier: EUPL-1.2
// Runs the two remote assistance scripts as they ship (src/LyraEuropa.Diagnostics/RemoteAssistance: client.js with
// its texts.js, banner.js, memory.js and patience.js, and viewer.js) in a small stand-in of a page (elements, events, mutation observers, session storage, server-sent events
// read with fetch), against a real local HTTP server that answers as the endpoints do, under a base path:
// - the banner is on screen from the code to the end of the session: before any page is sent, after the page dropped it
//   or turned its element into another one, in an open modal dialog, and after a page load; its button is never replaced;
// - nothing is sent once the user stopped, nor after the end, nor by a page load that follows a stop;
// - a page refused (413), a server error (500), a redirect to a sign-in page and a lost connection are said in the banner
//   and in the console, and the page is sent again; a stop or a code the server did not confirm is never told as done;
// - a password shown by its "show password" button never leaves the page;
// - the assistant's page tells the same failures.
// What a browser draws is not proved here: tests/remote-assistance-browser.mjs does. No dependency: Node.js 18 or later.
//
//   node tests/remote-assistance-client.mjs
//
// Prints one line per failure and a summary line; exits with 1 when a check fails.

import vm from 'node:vm';
import { active, BANNER, BASE, clientScript, createChecks, createSite, pause, until, VIEWER_TEXTS, viewerScript } from './remote-assistance-site.mjs';

const { check, finish } = createChecks('Remote assistance scripts');
const site = await createSite();
const { origin, pages, reset, setState } = site;

// A browser shows nothing of a redirect it does not follow; Node.js shows its status.
async function browserFetch(url, options) {
    const response = await fetch(url, options);
    return options?.redirect === 'manual' && response.status >= 300 && response.status < 400
        ? { type: 'opaqueredirect', status: 0, ok: false } : response;
}

// ---- the page ----
function createPage({ storage = new Map() } = {}) {
    const observers = new Set();
    const errors = [];
    let closed = false;
    const changed = (target, record) => {
        for (const observer of observers) {
            if (observer.wants(record)) {
                observer.records.push({ target, ...record });
                queueMicrotask(() => observer.flush());
            }
        }
    };
    const createStyle = () => {
        const values = new Map();
        return {
            getPropertyValue: name => values.get(name) ?? '',
            setProperty: (name, value) => values.set(name, value),
            set cssText(text) {
                values.clear();
                for (const [name, value] of text.split(';').filter(Boolean).map(declaration => declaration.split(':'))) {
                    values.set(name, value.replace('!important', ''));
                }
            },
        };
    };
    class Element {
        constructor(tag, attributes = {}) {
            this.nodeType = 1;
            this.tagName = tag.toUpperCase();
            this.given = new Map(Object.entries(attributes));
            this.childNodes = [];
            this.parentNode = null;
            this.listeners = {};
            this.dataset = {};
            this.style = createStyle();
            this.value = attributes.value || '';
            this.text = '';
        }
        get id() { return this.given.get('id') || ''; }
        set id(value) { this.setAttribute('id', value); }
        get lang() { return this.given.get('lang') || ''; }
        get type() { return this.given.get('type') || ''; }
        set type(value) { this.setAttribute('type', value); }
        get attributes() { return Array.from(this.given, ([name, value]) => ({ name, value })); }
        get isConnected() { return this === root || !!this.parentNode?.isConnected; }
        get textContent() { return this.childNodes.length ? this.childNodes.map(child => child.textContent).join('|') : this.text; }
        set textContent(value) { this.text = value; changed(this, { type: 'childList' }); }
        hasAttribute(name) { return this.given.has(name); }
        getAttribute(name) { return this.given.get(name) ?? null; }
        setAttribute(name, value) {
            const oldValue = this.given.get(name) ?? null;
            this.given.set(name, String(value));
            changed(this, { type: 'attributes', attributeName: name, oldValue });
        }
        removeAttribute(name) { this.given.delete(name); changed(this, { type: 'attributes', attributeName: name }); }
        append(...children) {
            for (const child of children) {
                child.remove();
                child.parentNode = this;
                this.childNodes.push(child);
            }
            changed(this, { type: 'childList' });
        }
        remove() {
            if (this.parentNode) {
                const parent = this.parentNode;
                parent.childNodes = parent.childNodes.filter(child => child !== this);
                this.parentNode = null;
                changed(parent, { type: 'childList' });
            }
        }
        contains(other) { return other === this || this.childNodes.some(child => child.contains?.(other)); }
        all() { return this.childNodes.flatMap(child => [child, ...(child.all?.() ?? [])]); }
        getRootNode() { return document; }
        matches(selector) { return selector === 'dialog:modal' && !!this.modal; }
        getBoundingClientRect() { return { left: 0, top: 0, width: 10, height: 10 }; }
        closest(selector) { return this.hasAttribute(selector.slice(1, -1)) ? this : this.parentNode?.closest(selector) ?? null; }
        addEventListener(type, listener) { (this.listeners[type] ??= new Set()).add(listener); }
        async click() {
            const event = { type: 'click', target: this, composedPath: () => [this], preventDefault() {}, stopImmediatePropagation() {} };
            for (const target of [page.window, this, document]) {
                for (const listener of target.listeners[event.type] ?? []) listener(event);
            }
        }
    }
    const listening = () => {
        const listeners = {};
        return {
            listeners,
            addEventListener: (type, listener) => (listeners[type] ??= new Set()).add(listener),
            removeEventListener: (type, listener) => listeners[type]?.delete(listener),
        };
    };
    const root = new Element('html', { lang: 'en' });
    const body = new Element('body');
    root.append(body);
    const document = {
        ...listening(), documentElement: root, body, title: 'Page', baseURI: `${origin}/office/`, styleSheets: [],
        currentScript: { src: `${origin}${BASE}/client.js` },
        createElement: tag => new Element(tag),
        getElementById: id => root.all().find(element => element.id === id) ?? null,
        querySelectorAll: selector => root.all().filter(element => selector === '*' || element.matches(selector)
            || selector.split(', ').includes(element.tagName?.toLowerCase())),
        // What the user can press at any point: the banner's button, unless a modal dialog it is not in disables it.
        elementFromPoint: () => {
            const banner = document.getElementById(BANNER);
            const dialog = document.querySelectorAll('dialog:modal').at(-1);
            return banner && (!dialog || dialog.contains(banner)) ? banner.childNodes.at(-1) : dialog ?? body;
        },
    };
    class MutationObserver {
        records = [];
        constructor(callback) { this.callback = callback; }
        observe(target, options) { this.options = options; observers.add(this); }
        disconnect() { observers.delete(this); this.records = []; }
        takeRecords() { return this.records.splice(0); }
        wants(record) { return this.options[record.type] && (!this.options.attributeFilter || this.options.attributeFilter.includes(record.attributeName)); }
        flush() {
            const records = this.records.splice(0);
            if (records.length) this.callback(records);
        }
    }
    // Server-sent events read with fetch: a stream that ends or is cut opens again, any answer but 200 closes it.
    class EventSource {
        static CLOSED = 2;
        readyState = 0;
        listeners = {};
        constructor(url) { this.url = url; this.request = new AbortController(); this.read(); }
        addEventListener(type, listener) { this.listeners[type] = listener; }
        close() { this.readyState = 2; this.request.abort(); }
        async read() {
            while (this.readyState !== 2) {
                try {
                    const response = await fetch(this.url, { signal: this.request.signal });
                    if (response.status !== 200 || !response.headers.get('content-type')?.startsWith('text/event-stream')) {
                        this.readyState = 2;
                        this.onerror();
                        return;
                    }
                    this.readyState = 1;
                    let text = '';
                    for await (const chunk of response.body) {
                        text += Buffer.from(chunk).toString('utf8');
                        for (let end; (end = text.indexOf('\n\n')) >= 0; text = text.slice(end + 2)) {
                            const [, type, data] = text.slice(0, end).match(/^event: (.*)\ndata: (.*)$/);
                            if (this.readyState !== 2) this.listeners[type]?.({ data });
                        }
                    }
                } catch (error) {
                    if (error.name !== 'AbortError' && !(error instanceof TypeError)) throw error;
                }
                if (this.readyState !== 2) {
                    this.readyState = 0;
                    this.onerror();
                    await pause(100);
                }
            }
        }
    }
    const window = {
        ...listening(), innerWidth: 800, innerHeight: 600, scrollX: 0, scrollY: 0,
    };
    const page = {
        document, window, body, root, storage, errors, Element,
        banner: () => document.getElementById(BANNER),
        says: text => (page.banner()?.textContent ?? '').includes(text),
        press: () => page.banner().childNodes.at(-1).click(),
        // The user types or scrolls: the document itself does not change.
        act: (...types) => types.forEach(type => [...window.listeners[type] ?? []].forEach(listener => listener({ type, target: body }))),
        // Leaves the page: its script stops, as at a page load.
        leave() {
            closed = true;
            observers.clear();
            for (const source of sources) source.close();
        },
        run: script => vm.runInContext(script, context),
    };
    const sources = [];
    const context = vm.createContext({
        window, document, Element, MutationObserver, URL, AbortController, DOMException, TextDecoder, Uint8Array, performance,
        EventSource: class extends EventSource { constructor(url) { super(new URL(url, origin).href); sources.push(this); } },
        CSS: { supports: () => true },
        getComputedStyle: element => ({ getPropertyValue: name => (name === 'opacity' ? '1' : element.textSecurity ?? 'none') }),
        location: { href: `${origin}/office/page?token=SECRETURL` },
        sessionStorage: { getItem: key => storage.get(key) ?? null, setItem: (key, value) => storage.set(key, value), removeItem: key => storage.delete(key) },
        console: { error: text => errors.push(text) },
        setTimeout: (callback, delay) => setTimeout(() => closed || callback(), delay), clearTimeout,
        requestAnimationFrame: callback => setTimeout(() => closed || callback(), 16), cancelAnimationFrame: clearTimeout,
        setInterval: (callback, delay) => setInterval(() => closed || callback(), delay).unref(), clearInterval,
        fetch: (url, options) => (closed ? new Promise(() => {}) : browserFetch(new URL(url, origin), options)),
    });
    return page;
}

async function watchedPage(options) {
    reset();
    const page = createPage(options);
    page.run(clientScript);
    await page.window.LyraRemoteAssistance.start();
    await until(() => site.streams.size > 0);
    setState(active);
    await until(() => pages().length > 0);
    return page;
}

process.on('unhandledRejection', error => check(`no failure escapes the script (${error})`, false));

// ---- the banner ----
{
    reset();
    const page = createPage();
    page.run(clientScript);
    check('no banner without a session', !page.banner());
    const code = await page.window.LyraRemoteAssistance.start();
    check('the banner shows the code', code === '123456' && page.says('123 456'));
    await until(() => site.streams.size > 0);
    page.banner().remove();
    await pause(50);
    check('the banner comes back while the code waits', page.says('123 456'));
    await pause(500);
    check('nothing is sent before the code is entered', pages().length === 0);

    setState(active);
    await until(() => pages().length > 0);
    check('the banner names the assistant once the page is sent', page.says('Ada sees this page') && pages().length === 1);
    const button = page.banner().childNodes.at(-1);
    setState(active);
    await pause(100);
    check('a repeated state keeps the button: a press on it is not lost', page.banner().childNodes.at(-1) === button);
    await pause(500);
    check('the banner itself sends no page', pages().length === 1);

    page.banner().remove();
    page.body.append(new page.Element('p'));
    await pause(50);
    check('the banner comes back at once when the page drops it', page.says('Ada sees this page'));
    await until(() => pages().length === 2);

    const taken = page.banner();
    taken.id = 'part-of-the-page';
    await pause(50);
    check('a banner element the page took over is left to it, and a new one is made', page.banner() !== null && page.banner() !== taken && page.says('Ada') && taken.isConnected);

    const dialog = new page.Element('dialog');
    dialog.modal = true;
    page.body.append(dialog);
    dialog.setAttribute('open', ''); // as showModal() does
    await pause(50);
    check('the banner shows in the open modal dialog', page.banner()?.parentNode === dialog);
    dialog.remove();
    await pause(50);
    check('the banner goes back to the page when the dialog goes', page.banner()?.parentNode === page.body && page.says('Ada'));

    // A page load: the same tab, a new page.
    page.leave();
    const next = createPage({ storage: page.storage });
    next.run(clientScript);
    check('the banner is there as soon as the next page runs', next.says('An assistance session is open'));
    await until(() => next.says('Ada sees this page'));
    const before = pages().length;
    check('the next page is sent', await until(() => pages().length > before));

    await next.press();
    await until(() => next.says('The assistance is over.'));
    const sent = pages().length;
    next.body.append(new next.Element('p'));
    await pause(700);
    check('nothing is sent after the stop', next.says('The assistance is over.') && pages().length === sent && site.received.filter(request => request.action === 'stop').length === 1);
    check('a normal session writes no error', page.errors.length === 0 && next.errors.length === 0);
    await next.press();
    check('the banner closes once the session is over', !next.banner() && next.storage.size === 0);
    next.leave();
}

// The assistant or the expiry ends it: nothing more is sent.
{
    const page = await watchedPage();
    await pause(400);
    const sent = pages().length;
    page.body.append(new page.Element('p')); // a page is about to be sent
    setState({ state: 'ended' });
    await until(() => page.says('The assistance is over.'));
    page.body.append(new page.Element('p'));
    page.act('input', 'change', 'scroll', 'resize');
    await pause(700);
    check('nothing is sent after the end, even when the user types and scrolls', page.says('The assistance is over.') && pages().length === sent);
    const listeners = ({ window }) => Object.entries(window.listeners).map(([type, set]) => `${type} ${set.size}`).filter(text => !text.endsWith(' 0')).join();
    const idle = createPage();
    idle.run(clientScript);
    check('the end listens to the user no more than before the start', listeners(page) === listeners(idle) && !/input|change|scroll|resize/.test(listeners(page)));
    idle.leave();
    page.leave();
}

// ---- a page that is not sent ----
for (const [answer, text, cause] of [[413, 'too large', 'answer 413'], [500, 'could not be sent', 'answer 500'], [302, 'could not be sent', 'redirected'], ['cut', 'could not be sent', 'TypeError']]) {
    const page = await watchedPage();
    site.answers.snapshot = answer;
    page.body.append(new page.Element('p'));
    check(`${answer}: the banner says that the page is not seen`, await until(() => page.says(text) && page.says('Ada sees this page')));
    check(`${answer}: the console says why`, page.errors.length === 1 && page.errors[0].includes(cause));
    delete site.answers.snapshot;
    if (answer === 413) {
        const refused = pages().length;
        await pause(1500);
        check('413: the same page is not sent again', pages().length === refused);
        page.body.append(new page.Element('p'));
    }
    const count = pages().length;
    check(`${answer}: the page is sent again and the banner stops saying it`, await until(() => pages().length > count && page.says('Ada') && !page.says(text)));
    page.leave();
}

// ---- a stop the server does not confirm ----
for (const answer of [500, 302, 'cut']) {
    const page = await watchedPage();
    site.answers.stop = answer;
    await page.press();
    check(`stop ${answer}: never told as over`, await until(() => page.says('not stopped yet')) && !page.says('is over'));
    const sent = pages().length;
    page.body.append(new page.Element('p'));
    setState(active);
    await pause(500);
    check(`stop ${answer}: the page is no longer sent, and the banner stays`, pages().length === sent && page.says('not stopped yet'));
    check(`stop ${answer}: the console says why`, page.errors.some(error => error.includes('not stopped')));

    page.leave();
    const next = createPage({ storage: page.storage });
    next.run(clientScript);
    await until(() => next.says('not stopped yet'));
    await pause(500);
    check(`stop ${answer}: a page load does not resume the session`, pages().length === sent && next.says('not stopped yet'));
    delete site.answers.stop;
    check(`stop ${answer}: it is tried again until the server confirms`, await until(() => next.says('The assistance is over.')));
    next.leave();
}

// ---- the state stream ----
{
    const page = await watchedPage();
    site.answers['user-events'] = 500;
    for (const stream of [...site.streams]) stream.destroy();
    check('a lost stream is not told as the end', await until(() => page.says('connection to the assistance is lost') && page.says('Ada')) && !page.says('is over'));
    check('a lost stream is written to the console', page.errors.some(error => error.includes('answer 500')));
    delete site.answers['user-events'];
    check('the stream comes back', await until(() => page.says('Ada') && !page.says('is lost')));
    site.state = null;
    for (const stream of [...site.streams]) stream.destroy();
    check('a session the server no longer knows is over', await until(() => page.says('The assistance is over.')));
    page.leave();
}

// ---- a code that is not given ----
{
    const page = await watchedPage();
    site.answers.codes = 429;
    const code = await page.window.LyraRemoteAssistance.start();
    check('a refused code leaves the running session and its banner', code === null && page.says('Ada sees this page') && page.says('Too many codes') && page.storage.size === 1);
    page.leave();
}
for (const answer of [302, 500, 'cut']) {
    reset();
    const page = createPage();
    page.run(clientScript);
    site.answers.codes = answer;
    const code = await page.window.LyraRemoteAssistance.start().catch(() => 'thrown');
    check(`code ${answer}: the failure is told and written`, code === null && page.says('No assistance code') && page.errors.length === 1);
    page.leave();
}
{
    reset();
    const page = createPage();
    page.run(clientScript);
    await Promise.all([page.window.LyraRemoteAssistance.start(), page.window.LyraRemoteAssistance.start()]);
    check('two presses ask for one code', site.received.filter(request => request.action === 'codes').length === 1);
    page.leave();
}

// ---- a password shown by its button ----
{
    reset();
    const page = createPage();
    page.run(clientScript);
    const byType = new page.Element('input', { type: 'password', value: 'typed-secret' });
    const byStyle = new page.Element('input', { type: 'text', value: 'styled-secret' });
    byStyle.textSecurity = 'disc';
    const city = new page.Element('input', { type: 'text', value: 'Brussels' });
    const show = new page.Element('button');
    page.body.append(byType, byStyle, city, show);
    show.addEventListener('click', () => { byType.type = 'text'; byStyle.textSecurity = 'none'; });
    await show.click();
    await page.window.LyraRemoteAssistance.start();
    await until(() => site.streams.size > 0);
    setState(active);
    await until(() => pages().length > 0);
    check('a shown password stays masked, an ordinary field does not', !pages()[0].body.includes('-secret') && pages()[0].body.includes('Brussels'));
    page.leave();
}
{
    reset();
    const page = createPage();
    page.root.setAttribute('data-lyra-sensitive', '');
    page.root.setAttribute('data-account', 'account-secret');
    page.document.title = 'title-secret';
    page.body.append(new page.Element('input', { type: 'text', value: 'field-secret' }));
    page.run(clientScript);
    await page.window.LyraRemoteAssistance.start();
    await until(() => site.streams.size > 0);
    setState(active);
    await until(() => pages().length > 0);
    check('<html> marked sensitive masks the whole page', pages().length > 0 && !pages()[0].body.includes('-secret'));
    page.leave();
}

// ---- the assistant's page ----
{
    reset();
    const page = createPage();
    const ids = Object.fromEntries(['form', 'code', 'status', 'session', 'info', 'frame', 'stop'].map(name => {
        const element = new page.Element(name === 'code' ? 'input' : 'div', { id: `lyra-ra-${name}` });
        page.body.append(element);
        return [name, element];
    }));
    Object.assign(page.body.dataset, { lyraRemoteAssistance: BASE, ...VIEWER_TEXTS });
    page.run(viewerScript);
    const submit = () => Promise.all([...ids.form.listeners.submit].map(listener => listener({ preventDefault() {} })));
    for (const [answer, text] of [[422, 'invalid'], [429, 'refused'], [500, 'failed'], [302, 'failed'], ['cut', 'failed']]) {
        site.answers.redeem = answer;
        ids.status.textContent = '';
        await submit();
        check(`assistant, code ${answer}: ${text}`, ids.status.textContent === text);
    }
    site.answers = {};
    site.state = active;
    await submit();
    check('assistant: the page is watched', await until(() => ids.status.textContent === 'watching Uma') && !ids.session.hidden);
    setState({ ...active, pageRefused: true });
    check('assistant: a refused page is told', await until(() => ids.status.textContent === 'watching Uma out of date'));

    site.answers['viewer-events'] = 500;
    for (const stream of [...site.streams]) stream.destroy();
    check('assistant: a lost connection is not told as the end', await until(() => ids.status.textContent === 'disconnected', 20000) && !ids.session.hidden);
    site.answers = { stop: 500 };
    check('assistant: the connection comes back', await until(() => ids.status.textContent.startsWith('watching'), 12000));
    await ids.stop.click();
    check('assistant: a stop not confirmed is told', await until(() => ids.status.textContent === 'not stopped') && !ids.session.hidden);
    setState(active);
    check('assistant: and stays told', await until(() => ids.status.textContent === 'watching Uma not stopped'));
    site.answers = {};
    await ids.stop.click();
    check('assistant: the stop is told once confirmed', await until(() => ids.status.textContent === 'ended') && ids.session.hidden);
    page.leave();
}

check('every address carries the base path', site.received.every(request => request.path.startsWith(BASE)));
site.close();
finish();
