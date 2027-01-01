// SPDX-License-Identifier: EUPL-1.2
// The user's side of remote assistance. LyraRemoteAssistance.start() (or a click on an element marked
// data-lyra-remote-assistance-start) asks the server for a six-digit code and shows it in a banner: giving it to an
// assistant is the user's consent. Once the assistant entered it, the banner says who is watching, and the page is
// sent, read-only, at every change until the user (banner button), the assistant or the expiry stops it. Just before each
// page is sent, the banner's button must be on top of the page and usable: the banner is brought back over a modal
// dialog, a popover or an element in full screen, and must still be there two frames later; while it is not, no page is
// sent and the assistant is told. A page that could not be sent, a lost connection and a stop the server did not confirm
// are said in the banner, written to the console and tried again. The stop is done as soon as the button is pressed. The
// server ends the session of a user who gives no more sign of life (a closed tab, a sign-out): the script answers its pings.
// Sensitive values never leave the browser: password, one-time-code and card fields, hidden fields, card choices (a
// select and its options, an option, a radio button or a checkbox whose autocomplete names a card or another secret: no
// state, no option text), and everything inside an element marked data-lyra-sensitive, <html> included (texts, values,
// labels, addresses, data attributes, checked and selected states, inline style declarations that may carry an address)
// are masked or left out here, and the server does it again. A field that was a password field, or hid its text by its
// style, stays masked once a button shows it: only this script knows it, not the server. The page's address is sent
// without its query, fragment or credentials.
// The server sends texts.js, banner.js, memory.js, patience.js and this file as one script, inside one block.
(() => {
    'use strict';

    // <serializer> (also run alone by tests/remote-assistance-serializer.mjs: keep it free of browser globals)
    const MASK = '••••••';
    const SENSITIVE_ATTRIBUTE = 'data-lyra-sensitive';
    const BANNER_ID = 'lyra-remote-assistance-banner';
    // Every password, one-time code and card token of the WHATWG autofill list.
    const SECRET_AUTOCOMPLETE = new Set([
        'current-password', 'new-password', 'one-time-code', 'cc-name', 'cc-given-name', 'cc-additional-name',
        'cc-family-name', 'cc-number', 'cc-exp', 'cc-exp-month', 'cc-exp-year', 'cc-csc', 'cc-type',
    ]);
    const SKIPPED = new Set([
        'SCRIPT', 'NOSCRIPT', 'IFRAME', 'FRAME', 'OBJECT', 'EMBED', 'TEMPLATE', 'LINK', 'META', 'BASE',
        'ANIMATE', 'SET', 'ANIMATEMOTION', 'ANIMATETRANSFORM', 'ANIMATECOLOR', 'DISCARD',
    ]);
    const URL_ATTRIBUTES = new Set(['href', 'src', 'poster']);
    // The only attributes an element inside data-lyra-sensitive keeps: presentation, never a label, an address, a data
    // value or a state.
    const SENSITIVE_PRESENTATION = new Set([
        'class', 'style', 'id', 'role', 'type', 'dir', 'hidden', 'disabled', 'readonly', 'width', 'height', 'colspan',
        'rowspan', 'span', 'size', 'cols', 'rows', 'multiple', 'aria-hidden', SENSITIVE_ATTRIBUTE,
    ]);
    const VALUELESS_TYPES = new Set(['hidden', 'checkbox', 'radio', 'file', 'image']);
    const CHOICE_TYPES = new Set(['checkbox', 'radio']);
    // An inline style declaration that may carry an address (a token can ride in it): url(, a quoted string
    // (image-set('...')) or an escape that could spell either.
    const STYLE_ADDRESS = /url\(|["'\\]/i;

    // The page's address without its query, fragment and credentials, which may carry a token; empty when it is not one.
    function pageAddress(href) {
        try {
            const url = new URL(href);
            return url.protocol === 'http:' || url.protocol === 'https:' ? `${url.origin}${url.pathname}` : '';
        } catch {
            return '';
        }
    }

    function isSecretField(element) {
        const type = String(element.type || '').toLowerCase();
        const autocomplete = String(element.getAttribute('autocomplete') || '').toLowerCase().split(/\s+/);
        return type === 'password' || autocomplete.some(token => SECRET_AUTOCOMPLETE.has(token));
    }

    // A choice whose autocomplete names a secret: anything but a typed field (a select, an option), or a radio button
    // or a checkbox. It is masked like an element marked data-lyra-sensitive: neither its state nor its option texts.
    function isSecretChoice(tag, element) {
        const type = String(element.type || '').toLowerCase();
        return tag !== 'TEXTAREA' && (tag !== 'INPUT' || CHOICE_TYPES.has(type)) && isSecretField(element);
    }

    // Inside a sensitive element the inline style keeps only the declarations that cannot carry an address.
    function styleWithoutAddresses(style) {
        return String(style).split(';').filter(declaration => !STYLE_ADDRESS.test(declaration)).join(';');
    }

    function absolute(value, baseUri) {
        try {
            return new URL(value, baseUri).href;
        } catch {
            return '';
        }
    }

    // The nodes of root as a flat list, each naming its parent by index (always an earlier node): the format the
    // server renders from. Scripts, frames and the banner are left out; sensitive texts and values are masked: all of them
    // when rootSensitive, and the value of every field hidesItsText() names.
    function serializeNodes(root, baseUri, hidesItsText = () => false, rootSensitive = false) {
        const isMasked = field => isSecretField(field) || hidesItsText(field);
        const nodes = [];
        const stack = [[root, -1, rootSensitive]];
        while (stack.length > 0) {
            const [node, parent, sensitiveParent] = stack.pop();
            if (node.nodeType === 3) {
                const text = node.nodeValue || '';
                nodes.push({ p: parent, x: sensitiveParent && text.trim() ? MASK : text });
                continue;
            }
            const tag = node.nodeType === 1 ? String(node.tagName).toUpperCase() : '';
            if (!tag || SKIPPED.has(tag) || node.id === BANNER_ID) {
                continue;
            }
            const sensitive = sensitiveParent || node.hasAttribute(SENSITIVE_ATTRIBUTE) || isSecretChoice(tag, node);
            const attributes = {};
            for (const attribute of Array.from(node.attributes)) {
                const name = attribute.name.toLowerCase();
                if (name.startsWith('on') || name === 'value' || name === 'checked' || name === 'selected'
                    || (sensitive && !SENSITIVE_PRESENTATION.has(name))) {
                    continue;
                }
                if (URL_ATTRIBUTES.has(name)) {
                    attributes[name] = absolute(attribute.value, baseUri);
                } else {
                    attributes[name] = sensitive && name === 'style' ? styleWithoutAddresses(attribute.value) : attribute.value;
                }
            }
            if (tag === 'INPUT') {
                const type = String(node.type || '').toLowerCase();
                if (type === 'checkbox' || type === 'radio') {
                    if (node.checked && !sensitive) {
                        attributes.checked = '';
                    }
                } else if (!VALUELESS_TYPES.has(type)) {
                    // Inside a sensitive element the mask shows even on an empty field: emptiness is not told either.
                    const value = String(node.value || '');
                    attributes.value = sensitive || (value && isMasked(node)) ? MASK : value;
                }
            }
            if (tag === 'OPTION' && node.selected && !sensitive) {
                attributes.selected = '';
            }
            const index = nodes.length;
            nodes.push({ p: parent, t: tag.toLowerCase(), a: attributes });
            if (tag === 'TEXTAREA') {
                const value = String(node.value || '');
                nodes.push({ p: index, x: sensitive || (value && isMasked(node)) ? MASK : value });
                continue;
            }
            for (let child = node.childNodes.length - 1; child >= 0; child--) {
                stack.push([node.childNodes[child], index, sensitive]);
            }
        }
        return nodes;
    }

    // The attributes of <html>; only the presentation ones when it is marked sensitive.
    function rootAttributes(root) {
        const sensitive = root.hasAttribute(SENSITIVE_ATTRIBUTE);
        const attributes = {};
        for (const { name, value } of Array.from(root.attributes)) {
            if (!sensitive || SENSITIVE_PRESENTATION.has(name)) {
                attributes[name] = sensitive && name === 'style' ? styleWithoutAddresses(value) : value;
            }
        }
        return attributes;
    }
    // </serializer>

    const script = document.currentScript;
    const base = (script && script.src ? script.src : '').replace(/\/client\.js([?#].*)?$/, '');
    // The server ends the session of a user who left a few seconds late.
    const ABSENCE_MARGIN = 15000;
    // How long a code, a stop or the state of the session may stay without an answer.
    const ANSWER_TIMEOUT = 10000;
    // What is sent instead of the page while the user cannot use the banner's button: nothing but that fact.
    const WITHHELD = 'withheld';
    const T = assistanceTexts(String(document.documentElement.lang || '').toLowerCase().startsWith('en'));
    let sessionId = null;
    let code = null;
    let starting = null;
    // Whether the user still wants the code being asked for: they may stop before it is there. Their last word counts.
    let wanted = false;
    let stopping = false;
    let stopFailures = 0;
    let stopTimer = 0;
    let events = null;
    let streamFailures = 0;
    let reconnectTimer = 0;
    let stateTimer = 0;
    let streaming = false;
    let unheard = 0;
    let refusedSince = 0;
    // How long the server lets the session outlive its user, in milliseconds; 0 when it did not say.
    let absence = 0;
    let timer = 0;
    let sending = null;
    let changedWhileSending = false;
    let sendFailures = 0;
    let lastSent = '';
    let covered = false;
    const problems = new Map();
    const banner = createAssistanceBanner(BANNER_ID, schedule);
    const memory = createAssistanceMemory();
    const patience = createSendPatience();

    // A redirect (to a sign-in page) is never followed, its page would read as a success: the answer has the status 0.
    function post(path, options = {}) {
        const headers = { 'X-Lyra-Remote-Assistance': '1' };
        if (options.body) {
            headers['Content-Type'] = 'application/json';
        }
        return fetch(`${base}${path}`, { method: 'POST', credentials: 'same-origin', redirect: 'manual', headers, ...options });
    }

    // Runs work with a signal that gives up after ANSWER_TIMEOUT, the reading of the answer included.
    async function answered(work) {
        const request = new AbortController();
        const timeout = setTimeout(() => request.abort(new DOMException('No answer in time.', 'TimeoutError')), ANSWER_TIMEOUT);
        try {
            return await work(request.signal);
        } finally {
            clearTimeout(timeout);
        }
    }

    // Takes note of an answer that refuses the user, signed out, and gives what the console says of any.
    function note(response) {
        const redirected = response.type === 'opaqueredirect';
        refusedSince = redirected || response.status === 401 || response.status === 403 ? refusedSince || Date.now() : 0;
        return redirected ? 'redirected, signed out?' : `answer ${response.status}`;
    }

    // Asks the server for what has no answer but its status: 0 without one, and what the console says of it.
    async function ask(action, session, options = {}) {
        try {
            const response = await answered(signal => post(sessionPath(action, session), { signal, ...options }));
            return { status: response.status, cause: note(response) };
        } catch (error) {
            return { status: 0, cause: error.name };
        }
    }

    // The stop goes on when the page is left before its answer.
    const askStop = session => ask('stop', session, { keepalive: true });

    // Whether the user has been signed out for longer than the server lets a session outlive them: it is over, and no
    // answer can say so any more, since the server tells a signed-out user nothing.
    function isLeftBehind() {
        return refusedSince > 0 && absence > 0 && Date.now() - refusedSince > absence + ABSENCE_MARGIN;
    }

    function sessionPath(action, session = sessionId) {
        return `/sessions/${encodeURIComponent(session)}/${action}`;
    }

    // <fields that hide their text>
    // The fields that are or have been password fields, or that hide or have hidden their text by their style: a "show
    // password" button makes an ordinary field of them without erasing it. Watched from the load of this script on.
    const hidingFields = new WeakSet();

    function hidesItsText(field) {
        if (!hidingFields.has(field) && (String(field.type || '').toLowerCase() === 'password'
            || (getComputedStyle(field).getPropertyValue('-webkit-text-security') || 'none') !== 'none')) {
            hidingFields.add(field);
        }
        return hidingFields.has(field);
    }

    // Before the page handles the press, which may be on the button that shows a field.
    for (const name of ['pointerdown', 'click']) {
        window.addEventListener(name, () => document.querySelectorAll('input, textarea').forEach(hidesItsText), true);
    }
    new MutationObserver(records => {
        for (const record of records) {
            if (String(record.oldValue).toLowerCase() === 'password') {
                hidingFields.add(record.target);
            }
        }
    }).observe(document.documentElement, { subtree: true, attributes: true, attributeFilter: ['type'], attributeOldValue: true });
    // </fields that hide their text>

    function tellProblems() {
        banner.tell(Array.from(problems.values(), ({ text }) => text).filter(Boolean).join(' '));
    }

    // Says a failure in the banner, and writes it to the console once: detail names the cause, never the page's content.
    function report(kind, text, detail) {
        const known = problems.get(kind);
        if (!known || known.detail !== detail) {
            console.error(`Remote assistance: ${detail}`);
        }
        problems.set(kind, { text, detail });
        tellProblems();
    }

    function solved(kind) {
        if (problems.delete(kind)) {
            tellProblems();
        }
    }

    function styles() {
        const stylesheets = [];
        const inline = [];
        for (const sheet of Array.from(document.styleSheets)) {
            const owner = sheet.ownerNode;
            if (owner && owner.tagName === 'LINK' && sheet.href) {
                stylesheets.push(sheet.href);
            } else if (owner && owner.tagName === 'STYLE' && !document.body.contains(owner)) {
                inline.push(Array.from(sheet.cssRules, rule => rule.cssText).join('\n'));
            }
        }
        return { stylesheets, styles: inline };
    }

    function snapshot() {
        const root = document.documentElement;
        const sensitive = root.hasAttribute(SENSITIVE_ATTRIBUTE);
        return {
            url: pageAddress(location.href),
            title: sensitive ? MASK : document.title,
            width: window.innerWidth,
            height: window.innerHeight,
            scrollX: Math.round(window.scrollX),
            scrollY: Math.round(window.scrollY),
            htmlAttributes: rootAttributes(root),
            ...styles(),
            nodes: serializeNodes(document.body, document.baseURI, hidesItsText, sensitive),
        };
    }

    // No page is sent while the user cannot press the banner's button: the server is told that instead, once, and the page
    // is sent again as soon as they can. The answer may take a few frames: until then this turn keeps the timer, and it is
    // dropped when the timer was cleared or set again meanwhile.
    function send() {
        const turn = timer;
        banner.confirm(usable => {
            if (turn === timer) {
                timer = 0;
                covered = !usable;
                sendPage();
            }
        });
    }

    // One request at a time: an older page can never arrive after a newer one.
    async function sendPage() {
        if (!streaming || memory.isStopped(sessionId)) {
            return;
        }
        if (covered) {
            report('banner', T.covered, 'the page is not sent, it hides the banner or its button');
        } else {
            solved('banner');
        }
        if (sending && covered && lastSent !== WITHHELD) {
            sending.abort(); // the banner says that the page is not sent: the one on its way is not either
            sending = null;
        }
        if (sending) {
            changedWhileSending = true;
            return;
        }
        const request = new AbortController();
        const wait = patience.watch(request);
        sending = request;
        changedWhileSending = false;
        let status = 0;
        let cause = '';
        try {
            const body = covered ? WITHHELD : JSON.stringify(snapshot());
            if (body === lastSent) {
                sending = null;
                return;
            }
            lastSent = body;
            const response = covered
                ? await post(sessionPath(WITHHELD), { signal: request.signal })
                : await post(sessionPath('snapshot'), { body, signal: request.signal });
            status = response.status;
            cause = note(response);
        } catch (error) {
            cause = error.name;
        } finally {
            wait.over();
        }
        if (sending !== request) {
            return; // stopped, over, covered or replaced meanwhile
        }
        sending = null;
        if (status === 204) {
            sendFailures = 0;
            solved('page');
            if (lastSent !== WITHHELD) {
                wait.arrived();
            }
            if (changedWhileSending) {
                schedule();
            }
        } else if (status === 404 || isLeftBehind()) {
            end(T.ended);
        } else {
            // The page is sent again, except the same one the server refuses for what it is (too large, malformed): that
            // one waits for a change. Nothing else is sent before the delay.
            if (status !== 413 && status !== 400) {
                lastSent = '';
            }
            report('page', status === 413 ? T.pageTooLarge : T.pageNotSent, `the page was not sent (${cause})`);
            clearTimeout(timer);
            timer = setTimeout(send, assistanceRetryDelay(++sendFailures));
        }
    }

    function schedule() {
        if (sessionId && !timer) {
            timer = setTimeout(send, 300);
        }
    }

    function startStreaming() {
        if (streaming) {
            return;
        }
        streaming = true;
        for (const name of ['input', 'change', 'scroll', 'resize']) {
            window.addEventListener(name, schedule, true);
        }
        schedule();
    }

    function stopStreaming() {
        streaming = false;
        for (const name of ['input', 'change', 'scroll', 'resize']) {
            window.removeEventListener(name, schedule, true);
        }
        clearTimeout(timer);
        timer = 0;
        if (sending) {
            sending.abort();
            sending = null;
        }
        lastSent = '';
        sendFailures = 0;
        solved('page');
        solved('banner');
        solved('presence');
    }

    function open(session) {
        sessionId = session;
        banner.watch();
    }

    function closeEvents() {
        clearTimeout(reconnectTimer);
        clearTimeout(stateTimer);
        if (events) {
            events.close();
            events = null;
        }
    }

    // This page lets the session go: nothing more is sent, asked or tried again. What the tab keeps of it stays.
    function release() {
        stopStreaming();
        closeEvents();
        clearTimeout(stopTimer);
        banner.unwatch();
        sessionId = null;
        code = null;
        stopping = false;
        stopFailures = 0;
        streamFailures = 0;
        unheard = 0;
        refusedSince = 0;
        problems.clear();
        tellProblems();
    }

    function end(message) {
        release();
        memory.forget();
        if (message) {
            banner.show(message, T.close, banner.hide);
        } else {
            banner.hide();
        }
    }

    function onStatus(status) {
        if (status.state === 'ended') {
            end(T.ended);
        } else if (stopping) {
            return; // the user stopped it: the page is not sent again, whatever the server still says
        } else if (status.state === 'active') {
            banner.show(formatAssistanceText(T.watched, status.viewerName), T.stop, stop, true);
            startStreaming();
        } else {
            const until = new Date(status.expiresAt).toLocaleTimeString();
            banner.show(code ? formatAssistanceText(T.code, `${code.slice(0, 3)} ${code.slice(3)}`, until) : T.waiting, T.cancel, stop, true);
        }
    }

    // The server gives the state as soon as the stream opens; a stream that stays silent is given up, and told.
    function expectState(source) {
        clearTimeout(stateTimer);
        stateTimer = setTimeout(() => {
            source.close();
            streamFailures++;
            checkSession();
        }, ANSWER_TIMEOUT);
    }

    function listen() {
        closeEvents();
        const source = new EventSource(`${base}${sessionPath('user-events')}`);
        events = source;
        expectState(source);
        source.addEventListener('status', event => {
            if (source === events) {
                clearTimeout(stateTimer);
                streamFailures = 0;
                solved('connection');
                onStatus(JSON.parse(event.data));
            }
        });
        source.addEventListener('ping', () => {
            if (source === events) {
                sayPresent();
            }
        });
        source.onerror = () => {
            if (source !== events) {
                return;
            }
            streamFailures++;
            if (source.readyState === EventSource.CLOSED) {
                clearTimeout(stateTimer);
                checkSession();
                return;
            }
            // The browser is connecting again by itself; a single cut, a proxy's for example, is not told.
            expectState(source);
            if (streamFailures > 1) {
                report('connection', T.disconnected, 'the session state is not received');
            }
        };
    }

    // The user is still there and signed in, which the open stream does not prove: it outlives a sign-out and a lost network.
    // Asked by the server, not by a timer, which the browser slows down in a tab in the background. Not said once the user
    // stopped: the server ends the session by itself when it could not be told. A single failure is not told.
    async function sayPresent() {
        const session = sessionId;
        if (!streaming || memory.isStopped(session)) {
            return;
        }
        const { status, cause } = await ask('present', session);
        if (session !== sessionId || !streaming) {
            return;
        }
        if (status === 204) {
            unheard = 0;
            solved('presence');
        } else if (status === 404 || isLeftBehind()) {
            end(T.ended);
        } else if (++unheard > 1) {
            report('presence', problems.has('connection') ? '' : T.disconnected, `the server does not hear from this page (${cause})`);
        }
    }

    // The browser gave the stream up without saying why: only a 404 means that the session is over.
    async function checkSession() {
        const source = events;
        let cause = '';
        try {
            const response = await answered(signal => fetch(`${base}${sessionPath('user-events')}`,
                { credentials: 'same-origin', redirect: 'manual', cache: 'no-store', signal }));
            cause = note(response);
            if (response.body) {
                await response.body.cancel();
            }
            if (source === events && (response.status === 404 || isLeftBehind())) {
                end(T.ended);
            }
        } catch (error) {
            cause = error.name;
        }
        if (events && source === events) {
            report('connection', T.disconnected, `the session state is not received (${cause})`);
            reconnectTimer = setTimeout(listen, assistanceRetryDelay(streamFailures));
        }
    }

    // The previous session, if any, goes on until the server gave a new code: only then is it over for the server too.
    async function issue() {
        let text = T.failed;
        let cause;
        try {
            const { response, issued } = await answered(async signal => {
                const answer = await post('/codes', { signal });
                return { response: answer, issued: answer.ok ? await answer.json() : null };
            });
            if (issued && !wanted) {
                withdraw(issued.sessionId);
                return null;
            }
            if (issued) {
                end(null);
                open(issued.sessionId);
                code = issued.code;
                absence = (issued.userAbsenceSeconds || 0) * 1000;
                memory.keepSession(sessionId, absence);
                onStatus({ state: 'pending', expiresAt: issued.expiresAt });
                listen();
                return code;
            }
            text = response.status === 429 ? T.tooMany : T.failed;
            cause = note(response);
        } catch (error) {
            cause = error.name;
        }
        if (!sessionId) {
            if (wanted) {
                banner.show(text, T.close, banner.hide);
            }
            console.error(`Remote assistance: no code was generated (${cause})`);
        } else {
            report('start', text, `no code was generated (${cause})`);
            setTimeout(() => solved('start'), 10000);
        }
        return null;
    }

    // The user stopped before their code was there: nobody was given it.
    async function withdraw(session) {
        const { status, cause } = await askStop(session);
        if (status !== 204 && status !== 404) {
            console.error(`Remote assistance: an unused code was not withdrawn, it expires by itself (${cause})`);
        }
    }

    function start() {
        wanted = true;
        starting = starting || issue().finally(() => { starting = null; });
        return starting;
    }

    // The user stops, also what they have just started.
    function stop() {
        wanted = false;
        return stopSession();
    }

    // The page stops being sent at once, before anything that may fail. The session is over once the server says so, and it is
    // asked again until then. Its state is no longer listened to: opening the stream again would be a sign of life of the
    // user, and keep a session whose stop never gets through.
    async function stopSession() {
        const session = sessionId;
        if (!session) {
            end(T.ended);
            return;
        }
        stopping = true;
        stopStreaming();
        closeEvents();
        memory.keepStop(session);
        clearTimeout(stopTimer);
        const { status, cause } = await askStop(session);
        if (session !== sessionId) {
            return;
        }
        if (status === 204 || status === 404 || isLeftBehind()) {
            end(T.ended);
            return;
        }
        banner.show(T.notStopped, T.retry, stop, true);
        report('stop', '', `the session was not stopped (${cause})`);
        clearTimeout(stopTimer);
        stopTimer = setTimeout(stopSession, assistanceRetryDelay(++stopFailures));
    }

    document.addEventListener('click', event => {
        const trigger = event.target instanceof Element ? event.target.closest('[data-lyra-remote-assistance-start]') : null;
        if (trigger) {
            event.preventDefault();
            start();
        }
    });

    // A full page load keeps the session of this tab: the banner and the stream come back with it, or its stop.
    function resume() {
        const saved = memory.session();
        if (!saved || sessionId) {
            return;
        }
        absence = memory.absence();
        open(saved);
        banner.show(T.resuming, T.stop, stop, true);
        if (memory.isStopped(saved)) {
            stopSession();
        } else {
            listen();
        }
    }

    // A frame of the page that has this script too, or the page around this one, stopped the session they share: so does this one.
    window.addEventListener('storage', () => sessionId && !stopping && memory.isStopped(sessionId) && stopSession());

    // The browser may give a page back as it was left, its script and its session included: a page seen since may have stopped
    // that session, or started another. What the tab keeps decides; when it keeps nothing, the session is stopped.
    window.addEventListener('pageshow', event => {
        if (!event.persisted) {
            return;
        }
        const kept = memory.session();
        if (sessionId && !kept) {
            stopSession();
            return;
        }
        const given = kept === sessionId ? code : null;
        release();
        resume();
        code = given;
    });

    if (document.body) {
        resume();
    } else {
        document.addEventListener('DOMContentLoaded', resume, { once: true });
    }

    window.LyraRemoteAssistance = Object.freeze({ start, stop });
})();
