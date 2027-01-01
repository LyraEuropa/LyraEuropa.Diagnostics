// SPDX-License-Identifier: EUPL-1.2
// The browser side of the bug reports: the rings of recent console messages, errors, failed calls and navigations
// (installed once, as soon as the dialog renders), the capture of the current page, the speech dictation, and the
// sending of the report to the application's own server. Nothing here talks to a third party: the screenshot is
// rasterized in the page by modern-screenshot (MIT), loaded on the first capture only; lyra-bug-report-mask.js says what
// it leaves out and blanks, and lyra-bug-report-inert.js builds the copy it draws, in which nothing runs.

import { createInertCopy } from './lyra-bug-report-inert.js';
import { isCopied, mask, unmark, watchSecretFields } from './lyra-bug-report-mask.js';

const MAX_CONSOLE = 50;
const MAX_ERRORS = 30;
const MAX_NETWORK = 30;
const MAX_NAVIGATION = 20;
const SLOW_CALL_MS = 3000;
const MAX_CAPTURE_WIDTH = 2560;
const MAX_CANVAS_PIXELS = 16_000_000;
// What the host's state hooks may add to a report: values past these limits are replaced by '…', so a large store
// never makes the report too large for the server.
const MAX_STATE_DEPTH = 6;
const MAX_STATE_ITEMS = 100;
const MAX_STATE_VALUES = 2000;
const MAX_STATE_CHARACTERS = 200_000;
// The longest wait for the speech recognition's last words once it is asked to stop.
const DICTATION_STOP_MS = 2000;
// How long a call to the component waits for a lost connection to come back, before it is tried all the same: what
// Blazor keeps a disconnected circuit for, by default.
const RECONNECTION_MS = 180_000;
// The classes Blazor sets on the host's #components-reconnect-modal while the connection is lost; it takes them off, and
// sets components-reconnect-hide, once it is back.
const LOST_CONNECTION = ['show', 'retrying', 'failed', 'paused', 'resume-failed', 'rejected'].map(name => `components-reconnect-${name}`);

const state = {
    installed: false,
    console: [],
    errors: [],
    network: [],
    navigation: [],
    hooks: new Map(),
    headers: null,
    shots: new Map(),
    sends: new Map(),
    draftId: null,
    dictation: null,
    reconnection: null,
};

// #region redaction: run as it ships by tests/redaction-cases.mjs, keep it free of browser objects.
// A captured text is cut to MAX_TEXT characters; at most MAX_SCAN characters of it are read, so a huge message (a
// logged image, a serialized store) costs the same as a long one.
const MAX_TEXT = 1000;
const MAX_SCAN = 16 * 1024;
// The free-text redaction rules, in the order the alternation tries them at one place. The same pattern sources,
// character for character, are in BugReportRedactionPatterns.cs on the server (a test compares them): change both
// together. Each rule keeps its group 1 (a name, a delimiter) and has no other capturing group.
const DATA_URL = /(data:[A-Za-z0-9.+/_-]*(?:;[A-Za-z0-9.+=_%-]*)*;base64,)[A-Za-z0-9+/=_-]+/;
const TOKEN = /(?:(?<![A-Za-z0-9_-])|(?<=%[0-9A-F]{2}|\\[A-Z]|\\u[0-9A-F]{4}))(?:eyJ[A-Za-z0-9_-]{4,}\.[A-Za-z0-9_-]{4,}\.[A-Za-z0-9_-]*|CfDJ8[A-Za-z0-9_-]{8,})/;
const PRIVATE_KEY = /-----BEGIN [A-Z0-9 ]{0,40}PRIVATE KEY[A-Z ]{0,40}-----(?:[^-]|-(?!----(?:END|BEGIN) ))*(?:-----END [A-Z0-9 ]{0,40}PRIVATE KEY[A-Z ]{0,40}-----)?/;
const USERINFO = /((?:^|[^A-Za-z0-9+.-])[A-Za-z][A-Za-z0-9+.-]*:\/\/(?:[^\/?#@: \t\r\n\f\v]*:)?)[^\/?# \t\r\n\f\v]+(?=@)/;
const SCHEME = /((?:^|[^A-Za-z0-9_])(?:Bearer|Basic)[ \t\r\n\f\v\u00A0+]+)[A-Za-z0-9._~+/=-]{6,}/;
const HEADER = /((?:^|[^A-Za-z0-9_.-])(?:Set-Cookie|Cookie|Proxy-Authorization|Authorization|X-[A-Za-z0-9-]*(?:Key|Token|Secret|Signature)|[A-Za-z0-9-]*-(?:Key|Token|Secret|Signature))["']?[ \t]*:[ \t]*)(?:(?:"(?:[^"\\\r\n]|\\[^\r\n]|"")*"?|'(?:[^'\\\r\n]|\\[^\r\n]|'')*'?)[^&;,# \t\r\n)}\]]*|\[redacted\](?![^&;,# \t\r\n)}\]\\]|\\[^"'\\/nrtu])|[^\r\n]+)/;
const CONNECTION = /((?:^|[^A-Za-z0-9_.-])(?:Password|Pwd|AccountKey|SharedAccessKey|SharedAccessSignature)[ \t]*=[ \t]*)(?:["']-----BEGIN [A-Z0-9 ]{0,40}-----(?:[^-]|-(?!----(?:END|BEGIN) ))*(?:-----END [A-Z0-9 ]{0,40}-----["']?[^&;,# \t\r\n)}\]]*)?|\[redacted\](?![^&;,# \t\r\n)}\]\\]|\\[^"'\\/nrtu])|(?:"(?:[^"\\\r\n]|\\[^\r\n]|"")*"?|'(?:[^'\\\r\n]|\\[^\r\n]|'')*'?)?(?:[^;\r\n]|;(?![A-Za-z0-9_. \t-]+=))*)/;
const PARAM = /((?:^|[^A-Za-z0-9_.-](?:u0026)?)(?:code|auth|[A-Za-z0-9_.-]*(?:token|secret|key|passw(?:or)?d|passphrase|pwd|signature|sig|credentials?|sas|cookies?|sess(?:ion)?[-_]?id|authori[sz]ation|(?:pass|jwt|sid|otp)(?<=(?:^|[^A-Za-z0-9]|\\[nrtbf]|\\u0026|%(?:25){0,2}[0-9A-F]{2})(?:pass|jwt|sid|otp))))(?:_[0-9]+)?(?:(?:\\{0,3}["'])?[ \t\u00A0]*=|(?:\\{0,3}["']|"")[ \t\u00A0]*:)[ \t\u00A0]*)(?:["']-----BEGIN [A-Z0-9 ]{0,40}-----(?:[^-]|-(?!----(?:END|BEGIN) ))*(?:-----END [A-Z0-9 ]{0,40}-----["']?[^&;,# \t\r\n)}\]]*)?|(?<=""[ \t\u00A0]*:[ \t\u00A0]*)""(?:[^"\r\n]|"(?!"))*(?:"")?|(?:"(?:[^"\\\r\n]|\\[^\r\n]|"")*"?|'(?:[^'\\\r\n]|\\[^\r\n]|'')*'?)[^&;,# \t\r\n)}\]]*|\\"(?:[^"\\\r\n]|\\+[^"\\\r\n]|(?:\\{4})*\\{3}")*(?:(?:\\{4})*\\")?|\\{3}"(?:[^"\\\r\n]|\\+[^"\\\r\n]|(?:\\{8})*\\{7}")*(?:(?:\\{8})*\\{3}")?|\[redacted\](?![^&;,# \t\r\n)}\]\\]|\\[^"'\\/nrtu])|(?<=:[ \t\u00A0]*)[^,}\]\r\n]*|(?:[^&;,# \t\r\n]|[&;,# \t](?![ \t]?["']?[A-Za-z0-9_.-]+["']?(?:[ \t]*=|:[ \t])))*)/;
const NAMED = /((?:^|[^A-Za-z0-9_.-])[A-Za-z0-9_.-]*(?:passw(?:or)?d|pwd|secret|token|api[-_]?key|private[-_]?key|credentials?|(?:pass|jwt|sid|otp)(?<=(?:^|[^A-Za-z0-9]|\\[nrtbf]|\\u0026|%(?:25){0,2}[0-9A-F]{2})(?:pass|jwt|sid|otp)))(?:_[0-9]+)?(?:[ \t\u00A0]*(?::|\|(?<=(?:^|[\r\n])[ \t]*[A-Za-z0-9_.-]+[ \t\u00A0]*\|))[ \t\u00A0]*|[ \t](?<=(?:^|[ \t])--[A-Za-z0-9_.-]+[ \t])[ \t]*))(?:(?:"(?:[^"\\\r\n]|\\[^\r\n]|"")*"?|'(?:[^'\\\r\n]|\\[^\r\n]|'')*'?)[^&;,# \t\r\n)}\]]*|\[redacted\](?![^&;,# \t\r\n)}\]\\]|\\[^"'\\/nrtu])|(?:[^&;,# \t\r\n]|[&;,# \t](?![ \t]?["']?[A-Za-z0-9_.-]+["']?(?:[ \t]*=|:[ \t])))*)/;
const RULES = [DATA_URL, TOKEN, PRIVATE_KEY, USERINFO, SCHEME, HEADER, CONNECTION, PARAM, NAMED];
const REDACT = new RegExp(RULES.map(rule => `(?:${rule.source})`).join('|'), 'gi');
// The second pass (BugReportRedactionPatterns.Word and Decode on the server, the same sources): a word, and the
// encodings decoded in a copy of it.
const WORD = /[^ \t\r\n\f\v]+/;
const DECODE = /%(?:25)*([0-9A-Fa-f]{2})|(?<!\\)\\+(?:u([0-9A-Fa-f]{4})|[\/"])|&#(?:([0-9]{1,7})|[xX]([0-9A-Fa-f]{1,6}));?|&(quot|amp|lt|gt|QUOT|AMP|LT|GT|(?:apos|equals|colon|sol|quest|num|semi|comma|period|lowbar|percnt|plus|Tab|NewLine|nbsp)(?=;));?|'"'"'|'\\''/;
const WORDS = new RegExp(WORD.source, 'g');
const DECODES = new RegExp(DECODE.source, 'g');
const NAMED_CHARACTERS = {
    quot: '"', QUOT: '"', apos: "'", amp: '&', AMP: '&', lt: '<', LT: '<', gt: '>', GT: '>', equals: '=', colon: ':', sol: '/',
    quest: '?', num: '#', semi: ';', comma: ',', period: '.', lowbar: '_', percnt: '%', plus: '+', Tab: '\t', NewLine: '\n', nbsp: '\u00A0',
};
// The letters outside ASCII the case-insensitive rules would not equate with the ASCII letter they stand for, read as
// that letter (Folded() on the server): the long s, the dotless i, the dotted capital I; and the Kelvin sign, which .NET
// matches as a k by itself.
const FOLDED = { '\u212A': 'K', '\u017F': 's', '\u0131': 'i', '\u0130': 'I' };
const FOLDED_LETTERS = /[\u212A\u017F\u0131\u0130]/g;
// A run of the spaces and line breaks an encoding may stand for in a decoded word (BugReportRedactionPatterns.Spaces on
// the server, the same source).
const SPACES = /[ \t\r\n\f\v\u00A0]+/;
const SPACE_RUNS = new RegExp(SPACES.source, 'g');
// The characters whose \uXXXX escape the rules read decoded (BugReportRedactionPatterns.Unescaped on the server, the
// same source): quotes, ASCII letters and digits, + / _ . -; an escaped slash \/ too. Other escapes are read as written.
const UNESCAPED = /[A-Za-z0-9"'+/_.-]/;
const HEX = /^[0-9A-Fa-f]{4}$/;

/** What follows a run of backslashes at the index: an escaped slash or a decoded \uXXXX escape, with its length. */
function escapeAt(text, index) {
    if (text[index] === '/') return { character: '/', size: 1 };
    const hex = text.slice(index + 1, index + 5);
    if (text[index] !== 'u' || !HEX.test(hex)) return null;
    const character = String.fromCharCode(parseInt(hex, 16));
    return UNESCAPED.test(character) ? { character, size: 5 } : null;
}

/**
 * The quote an HTML character reference at the index stands for, with its length (QuoteEntityAt() on the server):
 * &quot; &apos; &#34; &#39; &#x22; &#x27;, leading zeros and either case allowed, and &quot or a numeric one without its
 * semicolon, as a browser reads them; null for anything else.
 */
function quoteEntityAt(text, index) {
    return namedQuoteAt(text, index) ?? numericQuoteAt(text, index);
}

/** The quote a named reference at the index stands for (&quot, &QUOT, &apos;), with its length; null for anything else. */
function namedQuoteAt(text, index) {
    if (text.startsWith('&quot', index) || text.startsWith('&QUOT', index))
        return { character: '"', size: text[index + 5] === ';' ? 6 : 5 };
    return text.startsWith('&apos;', index) ? { character: "'", size: 6 } : null;
}

/** The quote a numeric reference at the index stands for (34 or 39, up to 7 digits), with its length; null otherwise. */
function numericQuoteAt(text, index) {
    if (!text.startsWith('&#', index)) return null;
    const hex = text[index + 2] === 'x' || text[index + 2] === 'X';
    const start = index + (hex ? 3 : 2);
    let end = start;
    while (end < text.length && (hex ? /[0-9A-Fa-f]/ : /[0-9]/).test(text[end])) end++;
    const digits = end - start;
    if (digits === 0 || digits > 7) return null;
    const code = parseInt(text.slice(start, end), hex ? 16 : 10);
    const size = end - index + (text[end] === ';' ? 1 : 0);
    return code === 34 ? { character: '"', size } : code === 39 ? { character: "'", size } : null;
}

/** The text with its FOLDED letters read as ASCII, character for character. */
function folded(text) {
    return text.replace(FOLDED_LETTERS, letter => FOLDED[letter]);
}

/** The backslashes of an escaped quote after a run of them: the run when it is odd, else one level more than half. */
function quoteBackslashes(run) {
    return run % 2 === 1 ? run : 2 * quoteBackslashes(run / 2) + 1;
}

/** How many backslashes a run of them followed by the escape is read with; -1 when the run is read as written. */
function keptBackslashes(escape, run) {
    if (escape === null) return -1;
    if (escape.character === '"' || escape.character === "'") return quoteBackslashes(run);
    return run % 2 === 1 ? run - 1 : -1;
}

/**
 * The text as the rules read it, its FOLDED letters as ASCII; and, when its length changed, where each of its characters
 * starts in the text (the characters an escape is decoded to all start where the escape does). A run of backslashes
 * followed by uXXXX or / is read as JSON reads it, as Readable() does on the server: a quote stays an escaped quote
 * (\u0022 is read \", \\u0022 written by a serializer run twice is read \\\"), so a quote inside a quoted value never
 * closes it; another UNESCAPED character is decoded when the run is odd, its pairs kept; an even run is read as written.
 * The HTML character references of a quote (quoteEntityAt()) are read as an escaped quote too.
 */
function readable(original) {
    const text = folded(original);
    if (!text.includes('\\u') && !text.includes('\\/') && !text.includes('&'))
        return { subject: text, map: null };
    let subject = '';
    const map = [];
    let index = 0;
    while (index < text.length) {
        const entity = text[index] === '&' ? quoteEntityAt(text, index) : null;
        if (entity !== null) {
            subject += '\\' + entity.character;
            map.push(index, index);
            index += entity.size;
            continue;
        }
        if (text[index] !== '\\') {
            subject += text[index];
            map.push(index++);
            continue;
        }
        let end = index;
        while (text[end] === '\\') end++;
        const escape = escapeAt(text, end);
        const kept = keptBackslashes(escape, end - index);
        if (kept < 0) {
            for (; index < end; index++) {
                subject += '\\';
                map.push(index);
            }
            continue;
        }
        subject += '\\'.repeat(kept) + escape.character;
        for (let i = 0; i <= kept; i++) map.push(index);
        index = end + escape.size;
    }
    map.push(text.length);
    return { subject, map };
}
/**
 * The text with its secrets replaced by [redacted], in two passes (as RedactWhole() on the server): the rules, then
 * the words that hide a secret behind an encoding (see redactEncodedWords()).
 */
function redact(text) {
    return redactEncodedWords(applyRules(String(text ?? '')));
}

/**
 * The text with each word that hides a secret behind an encoding replaced whole by [redacted]: a copy of the word is
 * decoded (see decoded()), and when the rules take something out of that copy (a marker they only add, after a name
 * whose value is the next word, takes nothing out), the word goes; so does it when they take something out of the copy
 * read with its decoded spaces as separators (takesFromSpaced()). When the copy ends with a name and its separator, its
 * value is the next word on the same line: that word is replaced whole, unless it already starts with [redacted]. The
 * rules already ran on the text, so
 * the names they anchor on were handled before a word that swallows them is replaced.
 */
function redactEncodedWords(text) {
    let valueNext = false;
    let end = 0;
    return text.replace(WORDS, (word, index) => {
        const follows = valueNext && !/[\r\n]/.test(text.slice(end, index));
        valueNext = false;
        end = index + word.length;
        if (follows) return word.startsWith('[redacted]') ? word : '[redacted]';
        const copy = decoded(word);
        if (copy === word) return word;
        const applied = applyRules(copy);
        if (withoutMarkers(applied) !== withoutMarkers(copy) || takesFromSpaced(copy)) return '[redacted]';
        valueNext = applied.endsWith('[redacted]') && !copy.endsWith('[redacted]');
        return word;
    });
}

/**
 * Whether the rules take something out of a decoded word once each run of the spaces and line breaks its encodings
 * stood for reads as a ': ' separator (TakesFromSpaced() on the server): a word holds no space as written.
 */
function takesFromSpaced(copy) {
    if (!SPACES.test(copy)) return false;
    const spaced = copy.replace(SPACE_RUNS, ': ');
    return withoutMarkers(applyRules(spaced)) !== withoutMarkers(spaced);
}

/** The text without its [redacted] markers. */
function withoutMarkers(text) {
    return text.replaceAll('[redacted]', '');
}

/** The word with its encodings decoded (DECODE), three rounds at most, each linear. */
function decoded(word) {
    for (let round = 0; round < 3; round++) {
        const next = word.replace(DECODES, decodedCharacter);
        if (next === word) break;
        word = next;
    }
    return word;
}

/** The character an encoding stands for, or the encoding as written when it is a character reference past U+FFFF. */
function decodedCharacter(match, byte, escape, decimal, hexadecimal, named) {
    const code = byte !== undefined || escape !== undefined || hexadecimal !== undefined
        ? parseInt(byte ?? escape ?? hexadecimal, 16)
        : decimal !== undefined ? parseInt(decimal, 10) : -1;
    if (code >= 0) return code <= 0xffff ? String.fromCharCode(code) : match;
    if (named !== undefined) return NAMED_CHARACTERS[named];
    return match[0] === '\\' ? match[match.length - 1] : "'";
}

/**
 * The text with its secrets replaced by [redacted], in one pass of the rules over it (every rule is linear in its
 * length). The rules read it with its escapes decoded (see readable()); .NET's case-insensitive matching on the server
 * equates the Kelvin sign with k, the copy the rules read here has it as a K, so both sides match the same texts; the
 * result is built from the original text.
 */
function applyRules(original) {
    const { subject, map } = readable(original);
    const at = index => map === null ? index : map[index];
    let result = '';
    let last = 0;
    REDACT.lastIndex = 0;
    for (let match = REDACT.exec(subject); match !== null; match = REDACT.exec(subject)) {
        if (match[0].length === 0) {
            REDACT.lastIndex++;
            continue;
        }
        const kept = match.findIndex((group, index) => index > 0 && group !== undefined);
        result += original.slice(last, at(match.index + (kept > 0 ? match[kept].length : 0))) + '[redacted]';
        last = at(match.index + match[0].length);
    }
    return result + original.slice(last);
}

// What ends a word for cut(): a space, a quote, a comma, a bracket, a brace, a parenthesis or an angle bracket.
const WORD_ENDS = ' \t\r\n"\',[]{}()<>';

/**
 * The text redacted and cut to MAX_TEXT characters. Past MAX_SCAN characters the rest is dropped before the redaction,
 * and so is the last word of what is kept: a secret cut in two by that limit (a token without its signature, a
 * password before its @) never shows.
 */
function cut(text) {
    let value = String(text ?? '');
    const long = value.length > MAX_SCAN;
    value = redact(long ? value.slice(0, MAX_SCAN) : value);
    if (long) {
        let end = value.length;
        while (end > 0 && !WORD_ENDS.includes(value[end - 1])) end--;
        value = value.slice(0, end) + '…';
    }
    return value.length > MAX_TEXT ? value.slice(0, MAX_TEXT) + '…' : value;
}
// #endregion redaction

function push(ring, entry, max) {
    ring.push(entry);
    if (ring.length > max) ring.splice(0, ring.length - max);
}

function describe(value) {
    if (value instanceof Error) return `${value.name}: ${value.message}\n${value.stack ?? ''}`;
    if (typeof value === 'string') return value;
    try { return JSON.stringify(value); } catch { return String(value); }
}

function now() { return new Date().toISOString(); }

function wrapConsole(level) {
    const original = console[level];
    console[level] = function (...args) {
        push(state.console, { at: now(), level, message: cut(args.map(describe).join(' ')) }, MAX_CONSOLE);
        return original.apply(this, args);
    };
}

function wrapFetch() {
    if (typeof window.fetch !== 'function') return;
    const original = window.fetch;
    window.fetch = async function (input, init) {
        const started = performance.now();
        const method = (init?.method ?? input?.method ?? 'GET').toUpperCase();
        const url = cut(typeof input === 'string' ? input : input?.url ?? String(input));
        try {
            const response = await original.call(this, input, init);
            const ms = Math.round(performance.now() - started);
            if (!response.ok || ms >= SLOW_CALL_MS) {
                push(state.network, {
                    at: now(), method, url, status: response.status, ms,
                    traceparent: response.headers.get('traceparent'),
                    correlationId: response.headers.get('x-correlation-id') ?? response.headers.get('request-id'),
                }, MAX_NETWORK);
            }
            return response;
        } catch (error) {
            push(state.network, { at: now(), method, url, status: 0, ms: Math.round(performance.now() - started), error: cut(describe(error)) }, MAX_NETWORK);
            throw error;
        }
    };
}

function wrapHistoryMethod(name, record) {
    const original = history[name];
    history[name] = function (...args) {
        const result = original.apply(this, args);
        record();
        return result;
    };
}

function wrapHistory() {
    const record = () => push(state.navigation, { at: now(), url: cut(location.href) }, MAX_NAVIGATION);
    wrapHistoryMethod('pushState', record);
    wrapHistoryMethod('replaceState', record);
    window.addEventListener('popstate', record);
    record();
}

/** Installs the rings and the watch on secret fields once; later calls do nothing. */
export function install() {
    if (state.installed) return;
    state.installed = true;
    wrapConsole('error');
    wrapConsole('warn');
    window.addEventListener('error', event => push(state.errors, {
        at: now(), kind: 'error', message: cut(event.message), source: cut(event.filename), line: event.lineno, column: event.colno,
        stack: event.error?.stack ? cut(event.error.stack) : null,
    }, MAX_ERRORS));
    window.addEventListener('unhandledrejection', event => push(state.errors, {
        at: now(), kind: 'unhandledrejection', message: cut(describe(event.reason)),
    }, MAX_ERRORS));
    wrapFetch();
    wrapHistory();
    watchSecretFields();
    // The host registers its own state and, for a token-authenticated API, the headers of the report's request.
    window.LyraBugReport = {
        registerState(name, provider) { state.hooks.set(String(name), provider); },
        unregisterState(name) { state.hooks.delete(String(name)); },
        setRequestHeaders(provider) { state.headers = provider; },
    };
}

export function isSpeechSupported() {
    return typeof (window.SpeechRecognition ?? window.webkitSpeechRecognition) === 'function';
}

function nextFrame() {
    return new Promise(resolve => requestAnimationFrame(() => requestAnimationFrame(resolve)));
}

/** Rasterizes the current page (the visible viewport) to PNG; the dialog is not open yet, so it is not on it. */
export async function capture(draftId, excludeSelector) {
    discardScreenshot(draftId);
    const marked = [];
    const inert = createInertCopy();
    try {
        await nextFrame();
        const { domToBlob } = await import('./lib/modern-screenshot/modern-screenshot.mjs');
        const width = document.documentElement.clientWidth;
        const height = document.documentElement.clientHeight;
        const ratio = Math.min(window.devicePixelRatio || 1, MAX_CAPTURE_WIDTH / width, Math.sqrt(MAX_CANVAS_PIXELS / (width * height)));
        const blob = await domToBlob(document.documentElement, {
            type: 'image/png',
            width, height, scale: ratio,
            style: { transform: `translate(${-window.scrollX}px, ${-window.scrollY}px)` },
            filter: node => inert.draws(node) && isCopied(node, excludeSelector, marked),
            copyNode: inert.copyNode,
            allowImage: inert.allowImage,
            allowFont: inert.allowFont,
            onCloneEachNode: mask,
            onCreateForeignObjectSvg: inert.complete,
        });
        if (!blob || blob.size === 0) throw new Error('empty image');
        const url = URL.createObjectURL(blob);
        state.shots.set(draftId, { blob, url });
        return { ok: true, url, width: Math.round(width * ratio), height: Math.round(height * ratio), bytes: blob.size, error: null };
    } catch (error) {
        return { ok: false, url: null, width: 0, height: 0, bytes: 0, error: cut(describe(error)) };
    } finally {
        unmark(marked);
    }
}

export function discardScreenshot(draftId) {
    const shot = state.shots.get(draftId);
    if (shot) URL.revokeObjectURL(shot.url);
    state.shots.delete(draftId);
}

/**
 * Whether Blazor says that the connection to the server is lost. It says so by a class: on the host's own element when
 * there is one, else inside the shadow root of the display it creates. Never by how the element looks: a host hides its
 * element as it likes.
 */
function isReconnecting() {
    const display = document.getElementById('components-reconnect-modal');
    if (!display) return false;
    return LOST_CONNECTION.some(name => display.classList.contains(name))
        || !!display.shadowRoot?.querySelector('.components-reconnect-visible');
}

/**
 * Null while the server can be reached; else a promise for the connection's return, shared by all that wait so they go on
 * in order. A message sent meanwhile would be lost, as an error in the console that no caller can catch.
 */
function reconnection() {
    if (state.reconnection || !isReconnecting()) return state.reconnection;
    console.warn('Bug report: the connection to the server is lost, the dialog waits for it.');
    const wait = async () => {
        const end = performance.now() + RECONNECTION_MS;
        while (isReconnecting() && performance.now() < end) await new Promise(resolve => setTimeout(resolve, 250));
        state.reconnection = null;
    };
    state.reconnection = wait();
    return state.reconnection;
}

/** Calls the dialog's component, at once unless the connection is lost; the console says when it does not answer. */
async function notify(dotnet, method, ...args) {
    const waiting = reconnection();
    if (waiting) await waiting;
    try {
        await dotnet.invokeMethodAsync(method, ...args);
    } catch (error) {
        console.warn(`Bug report: the application did not answer ${method}.`, error);
    }
}

export function showDialog(dialog, dotnet, draftId) {
    state.draftId = draftId;
    if (!dialog.dataset.lyraBound) {
        dialog.dataset.lyraBound = '1';
        dialog.addEventListener('close', () => {
            // Here first, not only through the component: it may be out of reach for a while.
            cancelSubmit(state.draftId);
            stopDictation();
            discardScreenshot(state.draftId);
            notify(dotnet, 'OnDialogClosed');
        });
    }
    if (!dialog.open) dialog.showModal();
}

export function closeDialog(dialog) {
    if (dialog?.open) dialog.close();
}

/** Starts the dictation of a draft; its words, its failure and its end reach the component with the draft's id. */
export async function startDictation(dotnet, language, draftId) {
    const Recognition = window.SpeechRecognition ?? window.webkitSpeechRecognition;
    if (typeof Recognition !== 'function') return false;
    await stopDictation();
    const recognition = new Recognition();
    const dictation = { recognition };
    dictation.ended = new Promise(resolve => {
        recognition.onend = () => {
            if (state.dictation === dictation) state.dictation = null;
            // One that was given up on and ends late says nothing of the dictation started since.
            if (state.dictation === null) notify(dotnet, 'OnDictationEnded', draftId);
            resolve(true);
        };
    });
    recognition.lang = language;
    recognition.continuous = true;
    recognition.interimResults = true;
    recognition.onresult = event => {
        let final = '';
        let interim = '';
        for (let i = event.resultIndex; i < event.results.length; i++) {
            const text = event.results[i][0].transcript;
            if (event.results[i].isFinal) final += text; else interim += text;
        }
        notify(dotnet, 'OnDictation', draftId, final, interim);
    };
    recognition.onerror = event => notify(dotnet, 'OnDictationError', draftId, String(event.error ?? 'error'));
    recognition.start();
    state.dictation = dictation;
    return true;
}

/**
 * Stops the dictation and waits for its end, which comes after its last words, DICTATION_STOP_MS at most: words later
 * than that are dropped, they would show in a report already sent without them.
 */
export async function stopDictation() {
    const dictation = state.dictation;
    if (!dictation) return;
    const { recognition } = dictation;
    recognition.stop();
    let timer;
    const ended = await Promise.race([dictation.ended, new Promise(resolve => { timer = setTimeout(resolve, DICTATION_STOP_MS, false); })]);
    clearTimeout(timer);
    if (ended) return;
    recognition.onresult = recognition.onerror = null;
    recognition.abort();
    if (state.dictation === dictation) state.dictation = null;
}

/**
 * The name, or the first of 'name (2)', 'name (3)'... that the object does not have yet: two keys that become the same
 * once redacted ('Bearer [redacted]') stay apart, as on the server.
 */
function unique(object, name) {
    let candidate = name;
    for (let count = 2; Object.hasOwn(object, candidate); count++) candidate = `${name} (${count})`;
    return candidate;
}

/**
 * A JSON-ready copy of a host state, its texts and its keys redacted and cut (a cache keyed by address or by token), its
 * size bounded by the budget.
 */
function bound(value, budget, depth) {
    if (budget.values-- <= 0 || budget.characters <= 0) return '…';
    value = jsonForm(value);
    if (typeof value === 'string') return boundText(value, budget);
    if (typeof value === 'number' || typeof value === 'boolean' || value === null || value === undefined) return value ?? null;
    if (typeof value !== 'object') return cut(String(value));
    if (depth >= MAX_STATE_DEPTH) return '…';
    if (Array.isArray(value)) return value.slice(0, MAX_STATE_ITEMS).map(item => bound(item, budget, depth + 1));
    return boundProperties(value, budget, depth);
}

/** What toJSON() gives of an object that has it (a date, say), else the value itself. */
function jsonForm(value) {
    return value !== null && typeof value === 'object' && typeof value.toJSON === 'function' ? value.toJSON() : value;
}

function boundText(value, budget) {
    const text = cut(value);
    budget.characters -= text.length;
    return text;
}

function boundProperties(value, budget, depth) {
    const result = {};
    for (const key of Object.keys(value).slice(0, MAX_STATE_ITEMS)) {
        const name = unique(result, cut(key));
        budget.characters -= name.length;
        // Defined, not assigned: a key '__proto__' stays an ordinary property.
        Object.defineProperty(result, name, { value: bound(value[key], budget, depth + 1), enumerable: true, writable: true, configurable: true });
    }
    return result;
}

async function hookStates() {
    const result = {};
    const budget = { values: MAX_STATE_VALUES, characters: MAX_STATE_CHARACTERS };
    for (const [name, provider] of state.hooks) {
        try {
            result[name] = bound(await provider(), budget, 0);
        } catch (error) {
            result[name] = { error: cut(describe(error)) };
        }
    }
    return result;
}

function blazorState() {
    const ui = document.getElementById('blazor-error-ui');
    return {
        errorUiVisible: ui ? getComputedStyle(ui).display !== 'none' : null,
        reconnectModalVisible: isReconnecting(),
    };
}

/** What the browser knows, as the report's jsState. */
export async function collectState() {
    const memory = performance.memory
        ? { usedJsHeapSize: performance.memory.usedJSHeapSize, totalJsHeapSize: performance.memory.totalJSHeapSize }
        : null;
    return {
        collectedAt: now(),
        url: cut(location.href),
        referrer: cut(document.referrer),
        userAgent: navigator.userAgent,
        language: navigator.language,
        languages: navigator.languages,
        timeZone: Intl.DateTimeFormat().resolvedOptions().timeZone,
        online: navigator.onLine,
        viewport: { width: window.innerWidth, height: window.innerHeight, devicePixelRatio: window.devicePixelRatio, scrollX: window.scrollX, scrollY: window.scrollY },
        screen: { width: screen.width, height: screen.height },
        colorScheme: matchMedia('(prefers-color-scheme: dark)').matches ? 'dark' : 'light',
        visibility: document.visibilityState,
        memory,
        blazor: blazorState(),
        console: [...state.console],
        errors: [...state.errors],
        failedCalls: [...state.network],
        navigation: [...state.navigation],
        app: await hookStates(),
    };
}

/**
 * What the server's answer means. Only a JSON answer carrying the report's id says the report is stored. A redirect is
 * not followed (redirect: 'manual'): a host that sends a signed-out user to its sign-in page would otherwise answer the
 * followed page, 200 in HTML, for a report it never stored; it reads as 401, sign-in required.
 */
async function outcome(response) {
    if (response.type === 'opaqueredirect' || (response.status >= 300 && response.status < 400))
        return { status: 401, id: null, error: `redirected to a sign-in page, HTTP ${response.status}` };
    let id = null;
    if ((response.headers.get('content-type') ?? '').includes('json')) {
        try { id = (await response.json())?.id ?? null; } catch { id = null; }
    }
    if (response.ok && id) return { status: response.status, id: String(id), error: null };
    return { status: response.status, id: null, error: response.ok ? `no report id in the answer, HTTP ${response.status}` : `HTTP ${response.status}` };
}

/** The draft's cancellation, shared by its attempts: a retry never aborts the upload of the attempt before it. */
function sendSignal(draftId) {
    let controller = state.sends.get(draftId);
    if (!controller) {
        controller = new AbortController();
        state.sends.set(draftId, controller);
    }
    return controller.signal;
}

/**
 * Cancels what the draft is sending: nothing more is posted, and a request on its way is aborted. A report the server
 * had already received in full stays stored.
 */
export function cancelSubmit(draftId) {
    state.sends.get(draftId)?.abort();
    state.sends.delete(draftId);
}

/**
 * Posts the report to the application's server: part "report" (JSON), part "screenshot" (PNG) unless removed. A
 * screenshot the server finds too large (413) does not lose the report: it is sent again without the screenshot. The
 * result has an id only when the server stored the report. cancelSubmit() stops it. A result known while the connection
 * is lost waits for it: the component could not receive it.
 */
export async function submit(endpoint, draftId, draft) {
    const result = await send(endpoint, draftId, draft);
    await reconnection();
    return result;
}

async function send(endpoint, draftId, draft) {
    const signal = sendSignal(draftId);
    const report = {
        reportId: draft.reportId,
        description: draft.description ?? '',
        voiceTranscript: draft.voiceTranscript || null,
        page: { url: cut(location.href), title: cut(document.title) },
        jsState: await collectState(),
    };
    const json = JSON.stringify(report);
    const shot = draft.includeScreenshot ? state.shots.get(draftId) : null;
    const headers = { 'X-Lyra-Bug-Report': '1', ...(state.headers ? await state.headers() : {}) };
    const post = async screenshot => {
        const form = new FormData();
        form.append('report', new Blob([json], { type: 'application/json' }), 'report.json');
        if (screenshot) form.append('screenshot', screenshot.blob, 'screenshot.png');
        return fetch(endpoint, { method: 'POST', body: form, headers, credentials: 'same-origin', redirect: 'manual', signal });
    };
    try {
        // Collecting the state and the headers takes a while: a send cancelled meanwhile posts nothing, fetch() refuses
        // an aborted signal.
        let response = await post(shot);
        const screenshotDropped = response.status === 413 && !!shot;
        if (screenshotDropped) response = await post(null);
        const result = await outcome(response);
        if (result.id) discardScreenshot(draftId);
        return { ...result, screenshotDropped: screenshotDropped && !!result.id };
    } catch (error) {
        return { status: 0, id: null, error: cut(describe(error)), screenshotDropped: false };
    }
}
