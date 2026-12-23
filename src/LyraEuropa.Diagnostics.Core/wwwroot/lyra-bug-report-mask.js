// SPDX-License-Identifier: EUPL-1.2
// What the screenshot of a bug report must not show: the password fields and those hidden by their style, remembered
// once they are shown, the fields that name a secret, and the elements the application marked data-lyra-sensitive.
// lyra-bug-report.js hands isCopied() and mask() to the rasterizer.

// The autocomplete tokens, besides every cc-* one, whose field the screenshot blanks.
const SECRET_AUTOCOMPLETE = new Set(['current-password', 'new-password', 'one-time-code']);
// The elements the rasterizer replaces by another one (a canvas by an image, an iframe by its document) or draws from an
// address: a sensitive one is left out of the screenshot, its copy could not be blanked.
const DRAWN_ELEMENTS = new Set(['img', 'canvas', 'video', 'iframe', 'frame', 'object', 'embed']);
// What a blanked copy keeps: its computed style, and what gives a field or a table cell its shape.
const KEPT_ATTRIBUTES = new Set(['style', 'type', 'colspan', 'rowspan', 'selected']);
// Set on the page's own field during a capture only, so its copy says it must be blanked.
const SECRET_FIELD = 'data-lyra-secret-field';

// The fields that are or have been password fields, or that hide or have hidden what is typed in them by their style.
const secretFields = new WeakSet();
// The Element prototypes whose attachShadow() is watched: the page's, and one per same-origin iframe.
const watchedPrototypes = new WeakSet();

/**
 * Remembers a field that hides what is typed in it, for good: a "show password" button turns a password field into a text
 * one, or takes -webkit-text-security off, without erasing it.
 */
function remember(field) {
    if ((field.localName !== 'input' && field.localName !== 'textarea') || secretFields.has(field)) return;
    const hidden = field.type === 'password'
        || (field.ownerDocument?.defaultView?.getComputedStyle(field).getPropertyValue('-webkit-text-security') || 'none') !== 'none';
    if (hidden) secretFields.add(field);
}

function rememberIn(root) {
    for (const field of root.querySelectorAll('input, textarea')) remember(field);
}

/** Remembers the secret fields of a new part of the page, and watches its open shadow roots and same-origin iframes. */
function scan(node, observer) {
    const elements = node.querySelectorAll?.('*') ?? [];
    for (const element of node.nodeType === 1 ? [node, ...elements] : elements) {
        remember(element);
        watchInside(element, observer);
    }
}

function watchInside(element, observer) {
    if (element.shadowRoot) watch(element.shadowRoot, observer);
    // Null for another origin's document.
    if (element.localName === 'iframe' && element.contentDocument) watch(element.contentDocument, observer);
}

/** Watches a document or a shadow root; again on the same one, it only scans it. */
function watch(root, observer) {
    observer.observe(root, { subtree: true, childList: true, attributes: true, attributeFilter: ['type', 'class', 'style'], attributeOldValue: true });
    // The same listener added twice is added once. All of them run before the page's own.
    root.addEventListener('load', observer.onLoad, true);
    if (root.nodeType === 9) {
        for (const name of ['focusin', 'input']) root.addEventListener(name, onField, true);
        for (const name of ['pointerdown', 'click']) root.addEventListener(name, onPress, true);
        if (root.defaultView) watchAttachShadow(root.defaultView.Element.prototype, observer);
    }
    scan(root, observer);
}

/** A field in use: its style may have changed, by a class of one of its parents for example, since it was seen. */
function onField(event) {
    const field = event.composedPath()[0];
    if (field?.nodeType === 1) remember(field);
}

/** A press, before the page handles it: it may be on the button that shows a field, in the same document or shadow root. */
function onPress(event) {
    for (const node of event.composedPath())
        if (node.nodeType === 9 || node.nodeType === 11) rememberIn(node);
}

function watchAttachShadow(prototype, observer) {
    if (watchedPrototypes.has(prototype)) return;
    watchedPrototypes.add(prototype);
    const attachShadow = prototype.attachShadow;
    prototype.attachShadow = function (options) {
        const root = attachShadow.call(this, options);
        if (options.mode === 'open') watch(root, observer);
        return root;
    };
}

/** Remembers every field that hides or has hidden what is typed in it, from now on (see isSensitive()). */
export function watchSecretFields() {
    const observer = new MutationObserver(records => {
        for (const record of records) {
            if (record.type === 'attributes') {
                if (record.attributeName === 'type' && String(record.oldValue).toLowerCase() === 'password') secretFields.add(record.target);
                remember(record.target);
            }
            for (const node of record.addedNodes) scan(node, observer);
        }
    });
    observer.onLoad = event => {
        // A style sheet that arrives may hide fields already there; the document of an iframe is replaced when it loads.
        if (event.target.localName === 'link' || event.target.localName === 'style') rememberIn(event.currentTarget);
        else watchInside(event.target, observer);
    };
    watch(document, observer);
}

/**
 * Whether the screenshot blanks an element: a password field, an autocomplete (a list of tokens, 'billing cc-number')
 * that names a password, a one-time code or a card, a field isSecretField() found, or an element the application marked
 * data-lyra-sensitive.
 */
function isSensitive(element) {
    if (element.hasAttribute('data-lyra-sensitive') || element.hasAttribute(SECRET_FIELD)
        || String(element.type ?? '').toLowerCase() === 'password') return true;
    return String(element.getAttribute('autocomplete') ?? '').toLowerCase().split(/\s+/)
        .some(token => token.startsWith('cc-') || SECRET_AUTOCOMPLETE.has(token));
}

/** Whether a field of the page hides what is typed in it, or has. */
function isSecretField(node) {
    remember(node);
    return secretFields.has(node);
}

/** Whether a node of the page sits directly in a sensitive element, through its slot or its shadow root as well. */
function isInSensitive(node) {
    const parent = node.assignedSlot ?? node.parentNode;
    const element = parent?.nodeType === 11 ? parent.host : parent;
    return element?.nodeType === 1 && isSensitive(element);
}

/** Whether an SVG <use> draws a sensitive element, or a part of one, from elsewhere in the page. */
function drawsSensitive(use) {
    const id = (use.getAttribute('href') ?? use.getAttribute('xlink:href') ?? '').split('#')[1];
    if (!id) return false;
    return [use.getRootNode(), use.ownerDocument, document].some(root => {
        const target = root.getElementById?.(id);
        return !!target && (!!target.closest('[data-lyra-sensitive]') || !!target.querySelector('[data-lyra-sensitive]'));
    });
}

/** Whether a sensitive element of the page is one whose copy cannot be blanked: an image, a drawing, a frame. */
function isSensitiveDrawing(element) {
    const name = element.localName;
    if (name === 'use' && drawsSensitive(element)) return true;
    if (DRAWN_ELEMENTS.has(name)) {
        // An image or a video drawn from a marked <source>.
        const sources = name === 'img' && element.parentNode?.localName === 'picture' ? element.parentNode.children : element.children;
        return isSensitive(element) || [...sources].some(source => source.localName === 'source' && isSensitive(source));
    }
    const drawn = element.namespaceURI !== 'http://www.w3.org/1999/xhtml' || (name === 'input' && element.type === 'image');
    return drawn && isSensitive(element);
}

/**
 * Whether the rasterizer copies a node of the page: nothing inside a sensitive element, nor a sensitive drawing. A
 * secret field it copies is marked for mask(), and added to marked. nodeType, not instanceof Element: the nodes of a
 * same-origin iframe belong to the iframe's own Element.
 */
export function isCopied(node, excludeSelector, marked) {
    if (isInSensitive(node)) return false;
    if (node.nodeType !== 1) return true;
    if ((excludeSelector && node.matches(excludeSelector)) || isSensitiveDrawing(node)) return false;
    if (isSecretField(node)) {
        node.setAttribute(SECRET_FIELD, '');
        marked.push(node);
    }
    return true;
}

/**
 * Blanks the copy of a sensitive element. The attributes go (a placeholder, a label, and the class that carries the copy
 * of its ::before and ::after), and so does each style that draws an image or a text (a border image, a list marker).
 */
export function mask(node) {
    if (node.nodeType !== 1 || !isSensitive(node)) return;
    for (const name of node.getAttributeNames())
        if (!KEPT_ATTRIBUTES.has(name)) node.removeAttribute(name);
    if ('value' in node) node.value = '';
    node.setAttribute('value', '');
    if ('checked' in node) node.checked = false;
    node.replaceChildren();
    if (node.style) {
        for (const name of [...node.style])
            if (name !== 'font-family' && /url\(|["']/.test(node.style.getPropertyValue(name))) node.style.removeProperty(name);
        node.style.listStyle = 'none';
        node.style.background = '#9e9e9e';
        node.style.color = 'transparent';
    }
}

/** Takes the marks isCopied() left off the page's fields. */
export function unmark(marked) {
    for (const field of marked) field.removeAttribute(SECRET_FIELD);
}
