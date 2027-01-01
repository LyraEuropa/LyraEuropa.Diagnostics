// SPDX-License-Identifier: EUPL-1.2
// Builds the copy of the page that the screenshot is drawn from, so that nothing in it runs. Nothing of the page is
// cloned nor inserted as HTML:
// - each element of the copy is a new one, of a name listed here, and receives only the attributes listed here (for SVG
//   and MathML: the plain ones, without the event handlers; an address only when it is an image or an id of the page);
// - it belongs to a document of its own that no window shows: there, no handler runs, no custom element starts, no
//   animation plays and nothing loads. Only the finished picture leaves that document, as text, into an <img>;
// - a canvas and a video become the picture they show; what shows another document or a plug-in stays an empty box, except
//   a same-origin iframe, whose elements are copied the same way;
// - an SVG <use> draws a copy of the shapes it names, from the page or from an SVG file of the application's own origin,
//   which is parsed apart. An address of any other kind (data:, blob:, another origin) is not loaded: browsers do not draw
//   it either;
// - an image or a font is fetched for the picture only once the document it comes from has loaded that very address under
//   its own Content-Security-Policy: what that policy blocks is not requested by the capture instead.

const HTML = 'http://www.w3.org/1999/xhtml';
const SVG = 'http://www.w3.org/2000/svg';
const MATHML = 'http://www.w3.org/1998/Math/MathML';
const names = text => new Set(text.trim().split(/\s+/));

const LOAD_TIMEOUT_MS = 5000;
// For the image an <img> already shows, whose address needs no check.
const SHOWN_TIMEOUT_MS = 30_000;
// What all the icons of one screenshot may draw together, each element counted every time it is drawn: a few lines of
// icons that use one another draw millions of shapes, and would freeze the page.
const MAX_ICON_ELEMENTS = 50_000;
// The HTML elements browsers style or draw in a way of their own. Any other (a custom element, a <script>, a <title>) is
// copied as a <span>, which looks the same once the rasterizer has given it the styles of the page; a <video> without a
// picture as an empty <canvas>, a box that draws nothing of its own.
const HTML_ELEMENTS = names(`html body address article aside blockquote center dd details dialog dir div dl dt fieldset figcaption
    figure footer form h1 h2 h3 h4 h5 h6 header hgroup hr legend li listing main menu nav ol optgroup option p plaintext pre
    search section summary ul xmp a abbr acronym audio b bdi bdo big br button canvas cite code data datalist del dfn em embed
    font i iframe img input ins kbd label map area mark marquee meter nobr object output picture progress q rp rt ruby s samp
    select slot small source span strike strong sub sup textarea time track tt u var wbr
    table caption colgroup col thead tbody tfoot tr th td`);
// The attributes that change what these elements show, and those lyra-bug-report-mask.js reads. All the others only
// matter through the styles, which are copied, or not at all.
const HTML_ATTRIBUTES = names(`type value checked disabled readonly placeholder min max step low high optimum label selected multiple
    size rows cols wrap open start reversed span colspan rowspan alt width height controls switch dir lang autocomplete
    data-lyra-sensitive data-lyra-secret-field`);
// The SVG elements an icon keeps: neither <script>, nor <foreignObject> (which holds HTML), nor the animations (which
// change an attribute after it was checked), nor <style>, which would apply to the whole screenshot.
const ICON_ELEMENTS = names(`svg g defs symbol use switch title desc path rect circle ellipse line polyline polygon text tspan textPath
    image linearGradient radialGradient stop pattern clipPath mask marker filter feBlend feColorMatrix feComponentTransfer
    feComposite feConvolveMatrix feDiffuseLighting feDisplacementMap feDistantLight feDropShadow feFlood feFuncA feFuncB
    feFuncG feFuncR feGaussianBlur feMerge feMergeNode feMorphology feOffset fePointLight feSpecularLighting feSpotLight
    feTile feTurbulence`);
// Those of the page itself: its HTML content is copied like the rest.
const SVG_ELEMENTS = new Set([...ICON_ELEMENTS, 'foreignObject', 'a', 'feImage']);
const MATHML_ELEMENTS = names(`math maction annotation annotation-xml menclose merror mfrac mi mmultiscripts mn mo mover mpadded mphantom
    mprescripts mroot mrow ms mspace msqrt mstyle msub msubsup msup mtable mtd mtext mtr munder munderover none semantics`);
// HTML elements that are never shown themselves.
const UNDRAWN = names('script style link meta base template');
// Shown in place of an image the page does not show.
const NO_IMAGE = 'data:image/gif;base64,R0lGODlhAQABAIAAAAAAAP///yH5BAEAAAAALAAAAAABAAEAAAIBRAA7';
const IMAGE_DATA = /^data:image\//i;
// The attributes that are plain names but that no SVG nor MathML copy receives; an address is looked at apart.
const LEFT_OUT = /^(on|data-(?!lyra-sensitive$)|class$|href$|src$)/i;

// The prototype's methods: a form's fields may be named like those of the form.
const attributeOf = (element, name) => Element.prototype.getAttribute.call(element, name);
const attributeNamesOf = element => Element.prototype.getAttributeNames.call(element);
const addressOf = element => (attributeOf(element, 'href') ?? attributeOf(element, 'xlink:href') ?? '').trim();
const withoutFragment = address => address.split('#')[0];

/** Gives a copy the inline style of its original: as a property, which a Content-Security-Policy does not forbid. */
function copyStyle(copy, style) {
    if (style) copy.style.cssText = style;
}

/** Copies the attributes of an SVG or MathML element, each value through change(). */
function copyAttributes(element, copy, change = value => value) {
    for (const name of attributeNamesOf(element)) {
        if (!/^[a-z][\w-]*$/i.test(name) || LEFT_OUT.test(name)) continue;
        const value = change(attributeOf(element, name));
        if (name === 'style') copyStyle(copy, value);
        else copy.setAttribute(name, value);
    }
}

/**
 * Gives each url(#id) of an attribute the id of its copy; one without a copy stays as it is. Each "url(" opens a piece
 * that is read once, so a long attribute that repeats it takes no longer than another.
 */
function renameReferences(value, define) {
    const [start, ...pieces] = value.split('url(');
    return start + pieces.map(piece => {
        const reference = /^\s*(["']?)#([^"'()\s]+)\1\s*\)/.exec(piece);
        const id = reference && define(reference[2]);
        return id ? `url(#${id})${piece.slice(reference[0].length)}` : `url(${piece}`;
    }).join('');
}

function decoded(id) {
    try {
        return decodeURIComponent(id);
    } catch (error) {
        if (error instanceof URIError) return id;
        throw error;
    }
}

const findIn = (root, id) => root?.getElementById?.(id) ?? root?.getElementById?.(decoded(id)) ?? null;

/** Whether an element is, or sits in, one the application marked data-lyra-sensitive, through shadow roots as well. */
function isMarked(element) {
    for (let at = element; at; at = at.getRootNode().host)
        if (at.closest('[data-lyra-sensitive]')) return true;
    return false;
}

/** The SVG file and the id a <use> of the page draws; the file is null for the page itself. Null: nothing to draw. */
function readAddress(use) {
    const address = addressOf(use);
    if (address.startsWith('#')) return { file: null, id: address.slice(1) };
    if (!address || !URL.canParse(address, use.baseURI)) return null;
    const url = new URL(address, use.baseURI);
    const id = url.hash.slice(1);
    if (!id) return null;
    const file = withoutFragment(url.href);
    if (file === withoutFragment(use.ownerDocument.URL)) return { file: null, id };
    return /^https?:$/.test(url.protocol) && url.origin === window.location.origin ? { file, id } : null;
}

/** An SVG file of the application, parsed in a document of its own: nothing in it runs or loads. */
async function loadFile(file) {
    // same-origin: a redirect to another origin is an error.
    const response = await fetch(file, { mode: 'same-origin', cache: 'force-cache', signal: AbortSignal.timeout(LOAD_TIMEOUT_MS) });
    if (!response.ok) throw new Error(`HTTP ${response.status}`);
    return new DOMParser().parseFromString(await response.text(), 'image/svg+xml');
}

/** Whether a document, under its own policy, loads an image: from its cache when it shows it already. */
function loadsImage(owner, address) {
    return new Promise(resolve => {
        const image = owner.createElementNS(HTML, 'img');
        const timer = setTimeout(() => resolve(false), LOAD_TIMEOUT_MS);
        for (const [event, loaded] of [['load', true], ['error', false]])
            image.addEventListener(event, () => {
                clearTimeout(timer);
                resolve(loaded);
            }, { once: true });
        image.src = address;
    });
}

/** Whether the page, under its own policy, loads a font from one source alone: from its cache when it shows it already. */
function loadsFont(source) {
    return new Promise(resolve => {
        const timer = setTimeout(() => resolve(false), LOAD_TIMEOUT_MS);
        const answer = loaded => {
            clearTimeout(timer);
            resolve(loaded);
        };
        // Not added to the fonts of the page: nothing is drawn with it.
        new FontFace('lyra-bug-report', source).load().then(() => answer(true), () => answer(false));
    });
}

/** The time left for the request, in milliseconds, once the page has loaded the same address; 0 when it does not load it. */
async function timeLeftAfter(check) {
    const start = performance.now();
    return await check ? Math.max(1, LOAD_TIMEOUT_MS - (performance.now() - start)) : 0;
}

/** The answers of loadsImage(), asked once per document and address. */
function createImageGate() {
    const answers = new WeakMap();
    return (owner, address) => {
        if (!answers.has(owner)) answers.set(owner, new Map());
        const known = answers.get(owner);
        if (!known.has(address)) known.set(address, loadsImage(owner, address));
        return known.get(address);
    };
}

/** The icons of one screenshot: each drawing is copied once, under an id of its own, with what it refers to. */
function createIcons(inert, mayLoad) {
    const definitions = inert.createElementNS(SVG, 'defs');
    // Each element copied, with the id of its copy (null: left out) and the number of elements it draws.
    const copies = new Map();
    const files = new Map();
    let drawn = 0;

    function count(elements) {
        drawn += elements;
        if (drawn > MAX_ICON_ELEMENTS) throw new Error('the icons of the page draw too many elements');
    }

    // The id of the copy of an element, or null when it is left out. An element that refers to itself, directly or
    // not, is left out there: its entry has no id until its copy is complete.
    function define(element) {
        if (!element || isMarked(element)) return null;
        const known = copies.get(element);
        if (known) {
            count(known.elements);
            return known.id;
        }
        const entry = { id: null, elements: 0 };
        copies.set(element, entry);
        const before = drawn;
        const copy = rebuild(element);
        if (copy) {
            entry.elements = drawn - before;
            entry.id = `lyra-icon-${definitions.childNodes.length + 1}`;
            copy.setAttribute('id', entry.id);
            definitions.append(copy);
        }
        return entry.id;
    }

    function rebuild(node) {
        if (node.nodeType === 3) return inert.createTextNode(node.data);
        if (node.nodeType !== 1 || node.namespaceURI !== SVG || !ICON_ELEMENTS.has(node.localName) || node.hasAttribute('data-lyra-sensitive')) return null;
        count(1);
        const root = node.getRootNode();
        const copy = inert.createElementNS(SVG, node.localName);
        copyAttributes(node, copy, value => renameReferences(value, id => define(findIn(root, id))));
        copy.removeAttribute('id');
        const address = addressOf(node);
        if (node.localName === 'image') {
            if (IMAGE_DATA.test(address)) copy.setAttribute('href', address);
        } else if (address.startsWith('#')) {
            const defined = define(findIn(root, address.slice(1)));
            if (defined) copy.setAttribute('href', `#${defined}`);
        }
        for (const child of node.childNodes) {
            const childCopy = rebuild(child);
            if (childCopy) copy.append(childCopy);
        }
        return copy;
    }

    async function open(owner, file) {
        if (!await mayLoad(owner, file)) throw new Error(`the page does not load ${file}`);
        if (!files.has(file)) files.set(file, loadFile(file));
        return files.get(file);
    }

    return {
        definitions,
        // The id of the copy of what a <use> of the page draws, or null. An icon of the page is copied before this returns.
        async draw(use) {
            try {
                const address = readAddress(use);
                if (!address) return null;
                if (address.file) return define(findIn(await open(use.ownerDocument, address.file), address.id));
                return define(findIn(use.getRootNode(), address.id) ?? findIn(use.ownerDocument, address.id));
            } catch (error) {
                console.warn('Bug report: an icon is left out of the screenshot.', error);
                return null;
            }
        },
    };
}

/** What a canvas shows, as a data: address; null when it is empty, or holds an image the page may not read. */
function pictureOf(canvas) {
    try {
        const address = canvas.toDataURL();
        return address === 'data:,' ? null : address;
    } catch (error) {
        // Another realm's error, for the canvas of an iframe: not an instance of the page's DOMException.
        if (error.name === 'SecurityError' || error.name === 'InvalidStateError') return null;
        throw error;
    }
}

/** The frame a video shows, read from the page's own video: loading it again could hang, or show another frame. */
function frameOf(video) {
    if (video.readyState < 2) return null;
    const shown = Math.max(video.offsetWidth / video.videoWidth, video.offsetHeight / video.videoHeight) || 0;
    const scale = Math.min(1, shown * (window.devicePixelRatio || 1));
    const canvas = document.createElement('canvas');
    canvas.width = Math.round(video.videoWidth * scale);
    canvas.height = Math.round(video.videoHeight * scale);
    if (!canvas.width || !canvas.height) return null;
    canvas.getContext('2d').drawImage(video, 0, 0, canvas.width, canvas.height);
    return pictureOf(canvas);
}

// An empty address reads, as a property, as the address of the page itself.
const isNamed = (element, attribute) => !!attributeOf(element, attribute)?.trim();

const showsPoster = video => isNamed(video, 'poster') && (video.readyState < 2 || (video.paused && video.currentTime === 0 && video.played.length === 0));

/** What the capture hands to the rasterizer to build its copy of the page, for one screenshot. */
export function createInertCopy() {
    const inert = document.implementation.createHTMLDocument('');
    const mayLoad = createImageGate();
    const icons = createIcons(inert, mayLoad);
    // The document each copy comes from, and the address of the image the page shows in it: its style may name others.
    const origins = new WeakMap();
    const loaded = new WeakMap();
    const fonts = new Map();
    const uses = [];

    function createImage(address) {
        const copy = inert.createElementNS(HTML, 'img');
        copy.setAttribute('src', address);
        return copy;
    }

    // An <img>, a canvas or a video as an image; null when there is none to show.
    function buildImage(element) {
        if (element.localName === 'canvas' || element.localName === 'video') {
            const picture = element.localName === 'canvas' ? pictureOf(element) : showsPoster(element) ? element.poster : frameOf(element);
            return picture ? createImage(picture) : null;
        }
        const address = element.currentSrc || (isNamed(element, 'src') ? element.src : '');
        if (!address) return null;
        const copy = createImage(IMAGE_DATA.test(address) || element.complete ? address : NO_IMAGE);
        if (element.complete && element.naturalWidth > 0) loaded.set(copy, address);
        return copy;
    }

    function buildHtml(element) {
        const image = ['img', 'canvas', 'video'].includes(element.localName) ? buildImage(element) : null;
        const name = element.localName === 'video' ? 'canvas' : element.localName;
        const copy = image ?? inert.createElementNS(HTML, HTML_ELEMENTS.has(name) ? name : 'span');
        for (const attribute of HTML_ATTRIBUTES) {
            const value = attributeOf(element, attribute);
            if (value !== null) copy.setAttribute(attribute, value);
        }
        copyStyle(copy, attributeOf(element, 'style'));
        if (element.localName === 'input') {
            const address = attributeOf(element, 'src')?.trim();
            if (address && IMAGE_DATA.test(address)) copy.setAttribute('src', address);
        }
        return copy;
    }

    function buildSvg(element) {
        const copy = inert.createElementNS(SVG, SVG_ELEMENTS.has(element.localName) ? element.localName : 'g');
        copyAttributes(element, copy);
        const address = addressOf(element);
        if (element.localName === 'use') uses.push({ copy, icon: icons.draw(element) });
        else if (element.localName === 'image' || element.localName === 'feImage') {
            if (IMAGE_DATA.test(address)) copy.setAttribute('href', address);
            else if (element.localName === 'image' && address && URL.canParse(address, element.baseURI)) copy.setAttribute('href', new URL(address, element.baseURI).href);
        } else if (element.localName !== 'a' && address.startsWith('#')) copy.setAttribute('href', address);
        return copy;
    }

    function buildMathml(element) {
        const copy = inert.createElementNS(MATHML, MATHML_ELEMENTS.has(element.localName) ? element.localName : 'mrow');
        copyAttributes(element, copy);
        return copy;
    }

    return {
        /** Whether a node of the page is copied at all: neither what is never shown, nor an animation, nor an unknown shape. */
        draws(node) {
            if (node.namespaceURI === SVG) return SVG_ELEMENTS.has(node.localName);
            return !UNDRAWN.has(node.localName);
        },
        /** The copy of a node of the page, alone: the rasterizer adds its styles and its children. */
        copyNode(node) {
            if (node.nodeType === 3 || node.nodeType === 4) return inert.createTextNode(node.data);
            // Not a number: a form whose field is named nodeType.
            if (typeof node.nodeType === 'number' && node.nodeType !== 1) return inert.createTextNode('');
            const copy = node.namespaceURI === SVG ? buildSvg(node) : node.namespaceURI === MATHML ? buildMathml(node) : buildHtml(node);
            origins.set(copy, node.ownerDocument);
            return copy;
        },
        /**
         * The time, in milliseconds, to request an image that a copy names: 0 unless the page shows it in that element, or the
         * document of the copy loads it.
         */
        async allowImage(address, copy) {
            if (loaded.get(copy) === address) return SHOWN_TIMEOUT_MS;
            return origins.has(copy) ? timeLeftAfter(mayLoad(origins.get(copy), address)) : 0;
        },
        /** The same for a font: 0 unless the page loads it from this source, a single url() or local() with its format. */
        allowFont(source) {
            if (!fonts.has(source)) fonts.set(source, timeLeftAfter(loadsFont(source)));
            return fonts.get(source);
        },
        /** The finished drawing, once the rasterizer has read all the addresses it loads. */
        async complete(svg) {
            for (const { copy, icon } of uses) {
                const id = await icon;
                if (id) copy.setAttribute('href', `#${id}`);
            }
            svg.prepend(icons.definitions);
        },
    };
}
