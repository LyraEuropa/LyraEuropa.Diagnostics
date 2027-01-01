// SPDX-License-Identifier: EUPL-1.2
// A local HTTP server that answers as the remote assistance endpoints do, under a base path, for the tests of the two
// browser scripts. It serves the scripts as they ship, a page for the user and the elements of the assistant's page; a
// test may make any address answer something else, or nothing. No dependency: Node.js 18 or later.

import { readFileSync } from 'node:fs';
import { createServer } from 'node:http';
import { dirname, join } from 'node:path';
import { fileURLToPath } from 'node:url';

const folder = join(dirname(fileURLToPath(import.meta.url)), '../src/LyraEuropa.Diagnostics/RemoteAssistance');
const read = name => readFileSync(join(folder, name), 'utf8');
// Put together as the server does it (RemoteAssistanceScripts.cs, whose test compares the two).
export const clientScript = `{\n${read('texts.js')}${read('banner.js')}${read('memory.js')}${read('patience.js')}${read('client.js')}}\n`;
export const viewerScript = read('viewer.js');
export const BASE = '/office/remote-assistance';
export const BANNER = 'lyra-remote-assistance-banner';
export const VIEWER_TEXTS = {
    textInvalid: 'invalid', textRefused: 'refused', textWatching: 'watching {0}', textEnded: 'ended', textWaiting: 'waiting',
    textOutOfDate: 'out of date', textFailed: 'failed', textDisconnected: 'disconnected', textNotStopped: 'not stopped',
    textNoAccess: 'no access',
};
export const active = { state: 'active', userName: 'Uma', viewerName: 'Ada', expiresAt: '2030-01-01T10:00:00Z' };

export const pause = milliseconds => new Promise(resolve => setTimeout(resolve, milliseconds));
export async function until(condition, milliseconds = 4000) {
    const end = Date.now() + milliseconds;
    while (Date.now() < end) {
        if (await condition()) {
            return true;
        }
        await pause(20);
    }
    return !!await condition();
}

// Counts the checks, prints the failed ones, and gives the summary line and the exit code.
export function createChecks(title) {
    let checks = 0;
    let failed = 0;
    return {
        check(name, passed) {
            checks++;
            if (!passed) {
                failed++;
                console.log(`FAIL ${name}`);
            }
        },
        finish() {
            console.log(`${title}: ${checks} checks, ${checks - failed} passed, ${failed} failed.`);
            process.exit(failed === 0 && checks > 0 ? 0 : 1);
        },
    };
}

const dataAttribute = name => `data-${name.replace(/[A-Z]/g, letter => `-${letter.toLowerCase()}`)}`;
const PAGE = `<!doctype html><html lang="en"><head><title>Page</title><meta name="viewport" content="width=device-width"><link rel="icon" href="data:,">
        <base href="/office/"><script src="remote-assistance/client.js" defer></script></head>
        <body><h1>Page</h1><input id="field"></body></html>`;
const FILES = {
    '/office/page': ['text/html', PAGE],
    // One the browser may give back as it was left.
    '/office/kept': ['text/html', PAGE, 'no-cache'],
    [`${BASE}/view`]: ['text/html', `<!doctype html><html lang="en"><head><title>View</title><link rel="icon" href="data:,">
        <script src="${BASE}/viewer.js" defer></script></head><body data-lyra-remote-assistance="${BASE}"
        ${Object.entries(VIEWER_TEXTS).map(([name, text]) => `${dataAttribute(name)}="${text}"`).join(' ')}>
        <form id="lyra-ra-form"><input id="lyra-ra-code" value="123456"><button>Watch</button></form><p id="lyra-ra-status"></p>
        <section id="lyra-ra-session" hidden><p id="lyra-ra-info"></p><button id="lyra-ra-stop">Stop</button>
        <iframe id="lyra-ra-frame" sandbox=""></iframe></section></body></html>`],
    [`${BASE}/client.js`]: ['text/javascript', clientScript],
    [`${BASE}/viewer.js`]: ['text/javascript', viewerScript],
};

// site.answers: what an action answers instead of its usual status. 'cut' closes the connection without an answer, 'hang'
// never answers, 'stall' starts an answer and never ends it, 'silent' opens a stream of events and sends none. site.slowPage:
// the page of the user, which the assistant's page asks for in parts (viewer-page) over that many milliseconds; none when it is
// null. One that is replaced meanwhile still comes whole, then the newest one, as the server does. Its stuck: how many parts from
// the middle of it on never come, as on a link that died. Its whole: called with the site as the last part leaves. viewer-page
// answers as viewer-events unless it is given an answer of its own. site.slowSend: how long a page of the user takes to be
// received, in milliseconds; site.shown counts those that were. site.absence: how long a running session
// goes on without a request of its user, in milliseconds; their streams are sent a ping four times within it. Counted
// from when it is set: before, nobody was asked for a sign of life. None by default. site.told: the seconds of absence a new
// code comes with, none by default.
export async function createSite() {
    const site = { answers: {}, received: [], streams: new Set(), state: null, issued: 0, slowSend: 0, shown: 0,
        slowPage: { milliseconds: 20, page: { html: '<p>page</p>', title: 'Page', url: 'https://app.example/', width: 800, height: 600, scrollY: 0 } } };
    let newest = { number: 0, text: '' };
    let sending = newest;
    let absence = 0;
    let userSeenAt = 0;
    let pingedAt = 0;
    Object.defineProperty(site, 'absence', {
        get: () => absence,
        set(value) {
            absence = value;
            userSeenAt = Date.now();
        },
    });
    const send = (response, type, data) => response.write(`event: ${type}\ndata: ${JSON.stringify(data)}\n\n`);
    const sendState = response => {
        send(response, 'status', site.state);
        if (site.state.state === 'ended') {
            response.end();
        }
    };
    // What follows the first from bytes of the page number: the rest of it, then the newest one, a twentieth at a time.
    const sendPart = async (response, number, from, size) => {
        const text = site.slowPage ? JSON.stringify(site.slowPage.page) : '';
        if (text !== newest.text) {
            newest = { number: newest.number + 1, text };
        }
        if (sending.number !== number || from >= sending.text.length) {
            sending = newest;
            if (!text || newest.number === number) {
                return response.writeHead(204).end();
            }
        }
        const start = sending.number === number ? from : 0;
        if (start > text.length / 2 && site.slowPage.stuck > 0) {
            site.slowPage.stuck--;
            return undefined;
        }
        const { number: partOf, text: whole } = sending;
        await pause(site.slowPage.milliseconds / 20);
        if (start + Math.ceil(whole.length / 20) >= whole.length) {
            site.slowPage.whole?.(site);
        }
        response.writeHead(200, { 'content-type': 'application/octet-stream', 'x-lyra-remote-assistance-page': `${partOf} ${whole.length}` });
        return response.end(whole.slice(start, start + Math.min(size, Math.ceil(whole.length / 20))));
    };
    site.setState = state => {
        if (state.state === 'active' && site.state?.state !== 'active') {
            userSeenAt = Date.now();
        }
        site.state = state;
        site.streams.forEach(sendState);
    };
    const watchOver = setInterval(() => {
        if (!site.absence || site.state?.state !== 'active') {
            return;
        }
        if (Date.now() - userSeenAt >= site.absence) {
            site.setState({ state: 'ended', reason: 'user-left' });
        } else if (Date.now() - pingedAt >= site.absence / 4) {
            pingedAt = Date.now();
            [...site.streams].filter(({ ofUser }) => ofUser).forEach(stream => send(stream, 'ping', {}));
        }
    }, 50);
    // As the server does every minute: the assistant's streams end, to be opened again.
    site.renew = () => {
        for (const stream of [...site.streams].filter(({ ofUser }) => !ofUser)) {
            send(stream, 'renew', {});
            stream.end();
        }
    };
    site.reset = () => {
        site.answers = {};
        site.received = [];
        site.state = null;
    };
    site.sent = action => site.received.filter(request => request.action === action);
    site.pages = () => site.sent('snapshot');

    const answer = (request, response, body) => {
        const file = request.method === 'GET' && FILES[request.url];
        if (file) {
            response.writeHead(200, { 'content-type': `${file[0]}; charset=utf-8`, 'cache-control': file[2] ?? 'no-store' });
            return response.end(file[1]);
        }
        const [path, query] = request.url.split('?');
        const action = path.split('/').pop();
        const asking = action === 'viewer-page';
        site.received.push({ action, path: request.url, body, method: request.method });
        const forced = site.answers[action] ?? (asking ? site.answers['viewer-events'] : undefined);
        if (forced === 'cut') {
            return request.socket.destroy();
        }
        if (forced === 'hang') {
            return undefined;
        }
        if (forced === 'stall') {
            response.writeHead(200, { 'content-type': 'application/json' });
            return response.write('{');
        }
        if (forced === 'silent') {
            response.writeHead(200, { 'content-type': 'text/event-stream' });
            return response.flushHeaders();
        }
        if (forced) {
            response.writeHead(forced, forced === 302 ? { location: '/signin' } : {});
            return response.end();
        }
        if (request.url === '/signin') {
            response.writeHead(200, { 'content-type': 'text/html' });
            return response.end('<html>Sign in</html>');
        }
        if (!request.url.startsWith(`${BASE}/`)) {
            response.writeHead(404);
            return response.end();
        }
        const over = !site.state || site.state.state === 'ended';
        if (action === 'codes' || action === 'redeem') {
            if (action === 'codes') {
                site.setState({ state: 'ended' });
                site.state = { state: 'pending', userName: 'Uma', expiresAt: '2030-01-01T09:00:00Z' };
            }
            response.writeHead(200, { 'content-type': 'application/json' });
            return response.end(JSON.stringify({ sessionId: `s${++site.issued}`, code: '123456', userName: 'Uma', expiresAt: '2030-01-01T09:00:00Z', userAbsenceSeconds: site.told }));
        }
        if (over) {
            response.writeHead(404);
            return response.end();
        }
        if (['user-events', 'snapshot', 'withheld', 'present'].includes(action)) {
            userSeenAt = Date.now();
        }
        if (asking) {
            const { number, from, size } = Object.fromEntries(Array.from(new URLSearchParams(query), ([name, value]) => [name, Number(value)]));
            return sendPart(response, number, from, size);
        }
        if (action.endsWith('-events')) {
            response.writeHead(200, { 'content-type': 'text/event-stream' });
            response.ofUser = action === 'user-events';
            site.streams.add(response);
            response.on('close', () => site.streams.delete(response));
            return send(response, 'status', site.state);
        }
        if (action === 'stop') {
            site.setState({ state: 'ended' });
        }
        if (action === 'snapshot' && site.slowSend) {
            return setTimeout(() => {
                if (!response.destroyed) {
                    site.shown++;
                    response.writeHead(204).end();
                }
            }, site.slowSend);
        }
        response.writeHead(204);
        return response.end();
    };
    const server = createServer((request, response) => {
        const chunks = [];
        request.on('data', chunk => chunks.push(chunk));
        request.on('end', () => answer(request, response, Buffer.concat(chunks).toString('utf8')));
    });
    await new Promise(resolve => server.listen(0, '127.0.0.1', resolve));
    site.origin = `http://127.0.0.1:${server.address().port}`;
    site.close = () => {
        clearInterval(watchOver);
        server.closeAllConnections?.();
        server.close();
    };
    return site;
}
