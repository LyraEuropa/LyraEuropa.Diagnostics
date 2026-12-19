// SPDX-License-Identifier: EUPL-1.2
// The user's side of remote assistance. LyraRemoteAssistance.start() (or a click on an element marked
// data-lyra-remote-assistance-start) asks the server for a six-digit code and shows it in a banner: giving it to an
// assistant is the user's consent. Once the assistant entered it, the banner says who is watching, and the page is
// sent, read-only, at every change until the user (banner button), the assistant or the expiry stops it. The banner
// never leaves the screen while the page is sent. Sensitive values never leave the browser: password, one-time-code
// and card fields, hidden fields, card choices (a select and its options, an option, a radio button or a checkbox whose
// autocomplete names a card or another secret: no state, no option text), and everything inside an element marked
// data-lyra-sensitive (texts, values, labels, addresses, data attributes, checked and selected states, inline style
// declarations that may carry an address) are masked or left out here, and the server does it again. The page's
// address is sent without its query, fragment or credentials.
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
    // server renders from. Scripts, frames and the banner are left out; sensitive texts and values are masked.
    function serializeNodes(root, baseUri) {
        const nodes = [];
        const stack = [[root, -1, false]];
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
                    attributes.value = sensitive || (value && isSecretField(node)) ? MASK : value;
                }
            }
            if (tag === 'OPTION' && node.selected && !sensitive) {
                attributes.selected = '';
            }
            const index = nodes.length;
            nodes.push({ p: parent, t: tag.toLowerCase(), a: attributes });
            if (tag === 'TEXTAREA') {
                const value = String(node.value || '');
                nodes.push({ p: index, x: sensitive || (value && isSecretField(node)) ? MASK : value });
                continue;
            }
            for (let child = node.childNodes.length - 1; child >= 0; child--) {
                stack.push([node.childNodes[child], index, sensitive]);
            }
        }
        return nodes;
    }
    // </serializer>

    const script = document.currentScript;
    const base = (script && script.src ? script.src : '').replace(/\/client\.js([?#].*)?$/, '');
    const STORAGE = 'lyra-remote-assistance-session';
    const english = String(document.documentElement.lang || '').toLowerCase().startsWith('en');
    const T = english ? {
        code: 'Your assistance code: {0} (valid until {1}). Give it only to the person assisting you.',
        waiting: 'An assistance code is waiting to be entered.',
        watched: '{0} sees this page, read-only.',
        cancel: 'Cancel',
        stop: 'Stop the assistance',
        close: 'Close',
        ended: 'The assistance is over.',
        tooMany: 'Too many codes generated: try again later.',
        failed: 'No assistance code could be generated.',
    } : {
        code: "Votre code d'assistance : {0} (valable jusqu'à {1}). Ne le donnez qu'à la personne qui vous assiste.",
        waiting: "Un code d'assistance attend d'être saisi.",
        watched: '{0} voit cette page, en lecture seule.',
        cancel: 'Annuler',
        stop: "Arrêter l'assistance",
        close: 'Fermer',
        ended: "L'assistance est terminée.",
        tooMany: 'Trop de codes générés : réessayez plus tard.',
        failed: "Aucun code d'assistance n'a pu être généré.",
    };
    let sessionId = null;
    let events = null;
    let observer = null;
    let timer = 0;
    let lastSent = '';
    let shown = null;

    function format(text, ...values) {
        return values.reduce((result, value, index) => result.replace(`{${index}}`, value), text);
    }

    function post(path, body) {
        const headers = { 'X-Lyra-Remote-Assistance': '1' };
        if (body) {
            headers['Content-Type'] = 'application/json';
        }
        return fetch(`${base}${path}`, { method: 'POST', credentials: 'same-origin', headers, body });
    }

    function removeBanner() {
        shown = null;
        const banner = document.getElementById(BANNER_ID);
        if (banner) {
            banner.remove();
        }
    }

    // A full frame and a solid background, set through the style object so a host's content security policy cannot
    // hide it; the host may restyle it with #lyra-remote-assistance-banner.
    function showBanner(message, action, onAction) {
        removeBanner();
        shown = { message, action, onAction };
        const banner = document.createElement('div');
        banner.id = BANNER_ID;
        banner.setAttribute('role', 'status');
        banner.setAttribute('aria-live', 'polite');
        banner.style.cssText = 'position:fixed;top:0;left:0;right:0;z-index:2147483647;display:flex;flex-wrap:wrap;'
            + 'gap:1rem;align-items:center;justify-content:center;padding:.5rem 1rem;box-sizing:border-box;'
            + 'background:#fff4ce;color:#1f1f1f;border:2px solid #8a6d00;font:inherit;';
        const text = document.createElement('span');
        text.textContent = message;
        const button = document.createElement('button');
        button.type = 'button';
        button.textContent = action;
        button.addEventListener('click', onAction);
        banner.append(text, button);
        document.body.append(banner);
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
        const htmlAttributes = {};
        for (const attribute of Array.from(document.documentElement.attributes)) {
            htmlAttributes[attribute.name] = attribute.value;
        }
        return {
            url: pageAddress(location.href),
            title: document.title,
            width: window.innerWidth,
            height: window.innerHeight,
            scrollX: Math.round(window.scrollX),
            scrollY: Math.round(window.scrollY),
            htmlAttributes,
            ...styles(),
            nodes: serializeNodes(document.body, document.baseURI),
        };
    }

    async function send() {
        timer = 0;
        if (!observer || !sessionId) {
            return;
        }
        // A page that rebuilds its body (an enhanced navigation, a framework re-render) may drop the banner: it comes
        // back before anything is sent, so the page is never sent while the banner is off screen.
        if (shown && !document.getElementById(BANNER_ID)) {
            const { message, action, onAction } = shown;
            showBanner(message, action, onAction);
        }
        const body = JSON.stringify(snapshot());
        if (body === lastSent) {
            return;
        }
        lastSent = body;
        const response = await post(`/sessions/${encodeURIComponent(sessionId)}/snapshot`, body);
        if (response.status === 404) {
            end(T.ended);
        } else if (response.status === 429) {
            // Too many pages within the minute: this one was not shown, so it is sent again a little later.
            lastSent = '';
            setTimeout(schedule, 1000);
        }
    }

    function schedule() {
        if (!timer) {
            timer = setTimeout(send, 300);
        }
    }

    function startStreaming() {
        if (observer) {
            return;
        }
        observer = new MutationObserver(schedule);
        observer.observe(document.documentElement, { subtree: true, childList: true, attributes: true, characterData: true });
        for (const name of ['input', 'change', 'scroll', 'resize']) {
            window.addEventListener(name, schedule, true);
        }
        schedule();
    }

    function stopStreaming() {
        if (observer) {
            observer.disconnect();
            observer = null;
        }
        for (const name of ['input', 'change', 'scroll', 'resize']) {
            window.removeEventListener(name, schedule, true);
        }
        clearTimeout(timer);
        timer = 0;
        lastSent = '';
    }

    function end(message) {
        stopStreaming();
        if (events) {
            events.close();
            events = null;
        }
        sessionId = null;
        sessionStorage.removeItem(STORAGE);
        if (message) {
            showBanner(message, T.close, removeBanner);
        } else {
            removeBanner();
        }
    }

    function onStatus(status, code) {
        if (status.state === 'active') {
            showBanner(format(T.watched, status.viewerName), T.stop, stop);
            startStreaming();
        } else if (status.state === 'pending') {
            const until = new Date(status.expiresAt).toLocaleTimeString();
            showBanner(code ? format(T.code, `${code.slice(0, 3)} ${code.slice(3)}`, until) : T.waiting, T.cancel, stop);
        } else {
            end(T.ended);
        }
    }

    function listen(code) {
        events = new EventSource(`${base}/sessions/${encodeURIComponent(sessionId)}/user-events`);
        events.addEventListener('status', event => onStatus(JSON.parse(event.data), code));
        events.onerror = () => {
            if (events && events.readyState === EventSource.CLOSED) {
                end(sessionId ? T.ended : null);
            }
        };
    }

    async function start() {
        if (sessionId) {
            end(null);
        }
        const response = await post('/codes');
        if (!response.ok) {
            showBanner(response.status === 429 ? T.tooMany : T.failed, T.close, removeBanner);
            return null;
        }
        const issued = await response.json();
        sessionId = issued.sessionId;
        sessionStorage.setItem(STORAGE, sessionId);
        listen(issued.code);
        return issued.code;
    }

    async function stop() {
        const stopping = sessionId;
        if (stopping) {
            await post(`/sessions/${encodeURIComponent(stopping)}/stop`);
        }
        end(T.ended);
    }

    document.addEventListener('click', event => {
        const trigger = event.target instanceof Element ? event.target.closest('[data-lyra-remote-assistance-start]') : null;
        if (trigger) {
            event.preventDefault();
            start();
        }
    });

    // A full page load keeps the session of this tab: the banner and the stream come back with it.
    const saved = sessionStorage.getItem(STORAGE);
    if (saved) {
        sessionId = saved;
        listen(null);
    }

    window.LyraRemoteAssistance = Object.freeze({ start, stop });
})();
